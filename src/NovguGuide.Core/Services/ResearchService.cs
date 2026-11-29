using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NovguGuide.Core.Models;
using NovguGuide.Core.Tools;

namespace NovguGuide.Core.Services;

/// <summary>Текст одного источника.</summary>
public sealed record SourceDoc(int Id, string Title, string Url, string Text);

public sealed class ExtractedFact
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("year")] public string? Year { get; set; }
    [JsonPropertyName("is_legend")] public bool IsLegend { get; set; }
}

/// <summary>Факты, извлечённые из одного источника.</summary>
public sealed record SourceFacts(SourceDoc Source, List<ExtractedFact> Facts);

/// <summary>
/// Многоэтапная подготовка рассказа (map → reduce):
///   1. Сбор: код сам находит статью Википедии и несколько страниц через веб-поиск Яндекса.
///   2. Map: по каждому источнику — отдельный запрос к LLM «выпиши факты только из этого текста».
///   3. Reduce: отдельный запрос собирает факты всех источников в один связный рассказ.
/// Так модель читает больше источников, а каждое утверждение карточки привязано к источнику.
/// </summary>
public sealed class ResearchService(OpenSourceTools tools, LlmService llm)
{
    public int MaxWebSources { get; set; } = 4;
    public int MaxCharsPerSource { get; set; } = 5000; // короче — быстрее ответ бесплатной модели (меньше 502 по таймауту)
    public int Parallelism { get; set; } = 1; // бесплатный маршрут: параллельные запросы получают 503

    /// <summary>false (по умолчанию) — только бесплатные источники: Википедия + КиберЛенинка.</summary>
    public bool UsePaidWebSearch { get; set; }

    public event Action<string>? Log;

    // Сайты, где текста об объекте обычно нет или его не достать простым запросом.
    private static readonly string[] SkipHosts =
        ["wikipedia.org", "youtube.", "vk.com", "vk.ru", "vkvideo", "dzen.ru", "rutube", "pinterest", "instagram",
         "tripadvisor", "tripster", "ok.ru", "t.me", "yandex.ru/maps", "2gis"];

    // ---------- 1. Сбор источников ----------
    public async Task<List<SourceDoc>> CollectAsync(string objectName, CancellationToken ct)
    {
        var docs = new List<SourceDoc>();

        try
        {
            var wiki = await tools.WikiArticleAsync(objectName + " Великий Новгород", MaxCharsPerSource * 3 / 2, ct);
            if (wiki is { } w) docs.Add(new SourceDoc(1, w.Title + " — Википедия", w.Url, w.Text));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("Википедия: " + ex.Message); }

        // Запросы пишет LLM (как исследователь), шаблоны — только запасной вариант.
        var queries = await PlanQueriesAsync(objectName, ct);
        Log?.Invoke("Поисковые запросы: " + string.Join(" | ", queries));
        var candidates = new List<OpenSourceTools.SearchItem>();
        // Источники по порядку предпочтения:
        //   Tavily (если есть ключ; бесплатный тариф) — веб с уже очищенным текстом страниц, без турсайтов;
        //   КиберЛенинка (бесплатно, без ключа) — научные статьи;
        //   платный веб-поиск Яндекса — только если явно включён UsePaidWebSearch.
        for (int i = 0; i < queries.Length; i++)
        {
            var q = queries[i];
            try
            {
                if (UsePaidWebSearch)
                {
                    if (candidates.Count > 0) await Task.Delay(1100, ct); // квота Яндекса — 1 запрос в секунду
                    candidates.AddRange(await tools.WebSearchItemsAsync(q, ct));
                }
                else if (tools.HasTavily && i < 2) // 2 запроса = 2 кредита из 1000 бесплатных в месяц
                    candidates.AddRange(await tools.TavilySearchAsync(q, 6, TavilyExclude, ct));
                if (!UsePaidWebSearch)
                    candidates.AddRange(await tools.CyberLeninkaSearchAsync(q, 10, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("Поиск: " + ex.Message); }
        }

        // Статья должна быть именно про этот объект в Новгороде (а не про вологодскую Софию и т. п.).
        var key = objectName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Select(w => w.Trim('«', '»', '(', ')').ToLowerInvariant())
                            .Where(w => w.Length > 4)
                            .Select(w => w[..^2])   // грубая основа слова: «софийский» → «софийск»
                            .FirstOrDefault() ?? "";
        bool Relevant(OpenSourceTools.SearchItem c)
        {
            var title = c.Title.ToLowerInvariant();
            // Одноимённые объекты других городов (Софийские соборы есть в Вологде, Киеве, Полоцке…).
            if (OtherCities.Any(title.Contains)) return false;
            var t = (c.Title + " " + c.Passage + " " + (c.Text?.Length > 3000 ? c.Text[..3000] : c.Text)).ToLowerInvariant();
            return t.Contains("новгород") && (key.Length == 0 || t.Contains(key));
        }

        var picked = candidates
            .Where(c => Uri.TryCreate(c.Url, UriKind.Absolute, out _))
            .Where(c => !SkipHosts.Any(h => c.Url.Contains(h, StringComparison.OrdinalIgnoreCase)))
            .Where(c => SourceScore(c.Url) > -5)    // турагрегаторы и путёвки — не источник по истории
            .Where(c => UsePaidWebSearch || Relevant(c))
            .DistinctBy(c => c.Url.Contains("cyberleninka.ru") ? c.Url : new Uri(c.Url).Host) // в вебе — разные сайты
            .OrderByDescending(c => SourceScore(c.Url)) // музеи, наука, краеведение — первыми (сортировка устойчивая)
            .ToList();
        // Поровну: веб (Tavily) и научные статьи (КиберЛенинка), иначе одни вытесняют других.
        bool IsScience(OpenSourceTools.SearchItem c) => c.Url.Contains("cyberleninka.ru");
        var web = picked.Where(c => !IsScience(c)).ToList();
        var science = picked.Where(IsScience).ToList();
        picked = web.Take(MaxWebSources).Zip(science.Take(MaxWebSources), (a, b) => new[] { a, b }).SelectMany(x => x)
            .Concat(web.Skip(science.Count)).Concat(science.Skip(web.Count))
            .Take(MaxWebSources * 2)                 // с запасом: часть страниц не загрузится
            .ToList();

        var loaded = await Task.WhenAll(picked.Select(async c =>
        {
            try
            {
                // Tavily уже вернул текст страницы — повторно не скачиваем.
                var text = c.Text is { Length: > 0 } t
                    ? (t.Length > MaxCharsPerSource ? t[..MaxCharsPerSource] : t)
                    : await PageWithTimeoutAsync(c.Url, ct);
                return text.Length < 800 ? null : (c.Title, c.Url, Text: text); // пустые/служебные страницы
            }
            catch (Exception) { return ((string, string, string)?)null; }
        }));

        foreach (var l in loaded.Where(x => x is not null).Take(MaxWebSources))
            docs.Add(new SourceDoc(docs.Count + 1, l!.Value.Item1, l.Value.Item2, l.Value.Item3));

        Log?.Invoke($"Источников собрано: {docs.Count} ({string.Join(", ", docs.Select(d => new Uri(d.Url).Host))})");
        return docs;
    }

    // Исторические и научные источники — выше, туристические — ниже или вовсе отсекаем.
    private static readonly string[] GoodHosts =
        ["novgorodmuseum", "museum", "cyberleninka", "elibrary", "novsu.ru", ".edu", "rodina-history", "foma.ru",
         "pravoslavie.ru", "eparhia", "novgorod-eparhia", "arheologia", "archaeolog", "drevnerus", "hrono.ru",
         "rusarch", "sobory.ru", "temples.ru", "culture.ru", "histrf.ru", "ria.ru", "kommersant", "nlr.ru", "rsl.ru"];
    private static readonly string[] TravelHosts =
        ["putevka", "tour", "travel", "tury", "turist", "otdyh", "otdih", "hotel", "booking", "ostrovok", "sutochno",
         "afisha", "kudago", "trip", "excursion", "ekskurs", "gid", "guide", "puteshestv", "vsyamoskva"];

    private static readonly string[] OtherCities =
        ["вологод", "киев", "полоцк", "тобольск", "казан", "софии болгар", "константинопол", "стамбул", "пскова", "москв",
         "нижний новгород", "нижнего новгорода", "нижнем новгороде", "нижегород"];

    // Что не нужно из Tavily: соцсети, видео, турагрегаторы, бронирование.
    private static readonly string[] TavilyExclude =
        ["youtube.com", "vk.com", "dzen.ru", "rutube.ru", "pinterest.com", "instagram.com", "tripadvisor.ru", "tripadvisor.com",
         "tripster.ru", "putevka.com", "sutochno.ru", "ostrovok.ru", "booking.com", "101hotels.com", "tutu.ru", "kudago.com",
         "afisha.ru", "ok.ru", "t.me"];

    private static int SourceScore(string url)
    {
        var host = new Uri(url).Host.ToLowerInvariant();
        if (GoodHosts.Any(host.Contains)) return 10;
        if (TravelHosts.Any(host.Contains)) return -10;
        return 0;
    }

    /// <summary>LLM сама формулирует поисковые запросы под исторические источники (дешёвый короткий вызов).</summary>
    private async Task<string[]> PlanQueriesAsync(string objectName, CancellationToken ct)
    {
        string[] fallback =
        [
            $"{objectName} Великий Новгород история строительства",
            $"{objectName} Великий Новгород реставрация археология исследования",
            $"{objectName} Великий Новгород летопись легенда",
        ];
        try
        {
            var json = await llm.CallToolAsync(QueriesPrompt, $"Объект: {objectName}, Великий Новгород.", SubmitQueriesTool(), ct, temperature: 0.3);
            var list = json["queries"]?.AsArray().Select(x => x?.ToString().Trim() ?? "")
                           .Where(q => q.Length > 5).Distinct().Take(3).ToArray() ?? [];
            // Модель иногда забывает город — без него поиск уходит в другие «Софийские соборы».
            list = list.Select(q => q.Contains("Новгород", StringComparison.OrdinalIgnoreCase) ? q : q + " Великий Новгород").ToArray();
            return list.Length >= 2 ? list : fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke("Запросы по шаблону: " + ex.Message);
            return fallback;
        }
    }

    private const string QueriesPrompt = """
        Ты — историк-исследователь. Составь 3 поисковых запроса (для веб-поиска и поиска научных статей), чтобы найти
        ИСТОРИЧЕСКИЕ материалы об объекте: музейные описания, научные и краеведческие статьи,
        данные археологии и реставрации, летописные свидетельства, судьбу объекта в XX веке.
        Не нужны туристические сайты, экскурсии, отели, «что посмотреть».
        Каждый запрос — 3–6 слов, на русском, с названием объекта и словом «Новгород».
        Запросы должны искать РАЗНОЕ (например: строительство и заказчики; фрески/детали/находки; война и восстановление).
        Вызови submit_queries.
        """;

    private static JsonObject SubmitQueriesTool() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "submit_queries",
            ["description"] = "Вернуть поисковые запросы.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["queries"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                },
                ["required"] = new JsonArray("queries"),
            },
        },
    };

    /// <summary>Сколько ждём одну страницу: один «подвисший» сайт не должен держать весь сбор (раньше ждали до 120 с).</summary>
    public TimeSpan PageTimeout { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>Сколько ждём переписывания рассказа по замечаниям проверки.</summary>
    public TimeSpan RewriteBudget { get; set; } = TimeSpan.FromSeconds(60);

    private async Task<string> PageWithTimeoutAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PageTimeout);
        return await tools.PageTextAsync(url, MaxCharsPerSource, cts.Token);
    }

    /// <summary>Последняя ошибка LLM на этапе фактов (для понятного сообщения, если фактов нет совсем).</summary>
    public Exception? LastExtractError { get; private set; }

    // ---------- 2. Map: факты по каждому источнику ----------
    public async Task<List<SourceFacts>> ExtractAsync(string objectName, IReadOnlyList<SourceDoc> docs, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(Parallelism);
        var tasks = docs.Select(async d =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var user = $"Объект: {objectName}\nИсточник [S{d.Id}]: {d.Title}\n\nТЕКСТ ИСТОЧНИКА:\n{d.Text}";
                var json = await llm.CallToolAsync(LlmService.ExtractPrompt, user, SubmitFactsTool(), ct, temperature: 0);
                var facts = json["facts"]?.Deserialize<List<ExtractedFact>>() ?? [];
                facts = facts.Where(f => !string.IsNullOrWhiteSpace(f.Text)).ToList();
                Log?.Invoke($"[S{d.Id}] {new Uri(d.Url).Host}: фактов {facts.Count}");
                return new SourceFacts(d, facts);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastExtractError = ex;
                Log?.Invoke($"[S{d.Id}] пропущен: {ex.Message}");
                return new SourceFacts(d, []);
            }
            finally { gate.Release(); }
        });
        LastExtractError = null;
        return (await Task.WhenAll(tasks)).ToList();
    }

    // ---------- 3. Reduce: один рассказ ----------
    public async Task<MonumentCard> ComposeAsync(string objectName, GeoPoint? location, IReadOnlyList<SourceFacts> all,
        IReadOnlyList<HistoricalPhoto> photos, StoryOptions story, CancellationToken ct, PreviousStop? previous = null)
    {
        var withFacts = all.Where(s => s.Facts.Count > 0).ToList();
        var user = new StringBuilder();
        user.AppendLine($"Объект: {objectName}.");
        user.AppendLine(location is null ? "" : $"Координаты пользователя: {location}.");
        user.AppendLine();
        user.AppendLine("ФАКТЫ ИЗ ИСТОЧНИКОВ:");
        foreach (var s in withFacts)
        {
            user.AppendLine($"[S{s.Source.Id}] {s.Source.Title}");
            foreach (var f in s.Facts)
                user.AppendLine($"  - {(f.IsLegend ? "(легенда) " : "")}{f.Text}{(string.IsNullOrWhiteSpace(f.Year) ? "" : $" [{f.Year}]")}");
        }
        user.AppendLine();
        if (photos.Count == 0) user.AppendLine("Исторических фото PastVu нет — eras оставь пустым.");
        else
        {
            user.AppendLine("Исторические фото PastVu (photo_id | год | название | расстояние):");
            foreach (var p in photos) user.AppendLine($"{p.Cid} | {p.YearText} | {p.Title} | {(p.DistanceKm ?? 0) * 1000:F0} м");
        }
        user.AppendLine();
        user.AppendLine($"Стиль рассказа: «{story.Style.Title}». {story.Style.Prompt}");
        user.AppendLine($"Длина story: около {story.Detail.Words} слов (≈ {story.Detail.Title} чтения). Врезок sections: {story.Detail.Sections}.");
        if (previous is not null)
        {
            user.AppendLine($"Это продолжение прогулки: пользователь только что был у объекта «{previous.Name}» " +
                            $"(кратко: {previous.Summary}) и прошёл {previous.Steps} шагов {previous.Direction}.");
            user.AppendLine("Начни hook с короткой связки с предыдущей остановкой (одна фраза, без повторения её рассказа).");
        }
        user.AppendLine("Источники в карточку не пиши — их подставит программа (sources оставь пустым).");

        var json = await llm.CallToolAsync(LlmService.ComposePrompt, user.ToString(), LlmService.SubmitCardTool(), ct, temperature: 0.3); // ниже — меньше «склеивания» фактов
        var card = json.Deserialize<MonumentCard>() ?? throw new InvalidOperationException("Пустая карточка");

        // Проверка качества кодом. Переписываем только из-за серьёзных проблем основного текста
        // (короткий, «летопись», штампы); пустые врезки просто убираем ниже — ради них не ждём.
        var problems = QualityIssues(card, story).Where(p => !p.StartsWith("врезки")).ToList();
        if (problems.Count > 0)
        {
            Log?.Invoke("Проверка текста: " + string.Join("; ", problems) + " — переписываю.");
            var fix = new StringBuilder(user.ToString())
                .AppendLine().AppendLine("ТВОЙ ПРЕДЫДУЩИЙ ВАРИАНТ:").AppendLine(json.ToJsonString())
                .AppendLine().AppendLine("ИСПРАВЬ ЭТИ ПРОБЛЕМЫ и верни карточку целиком:");
            foreach (var p in problems) fix.AppendLine("- " + p);
            // Переписывание — улучшение, а не обязательный шаг: не дольше RewriteBudget, иначе оставляем первый вариант.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(RewriteBudget);
            try
            {
                var json2 = await llm.CallToolAsync(LlmService.ComposePrompt, fix.ToString(), LlmService.SubmitCardTool(), budget.Token, temperature: 0.3);
                var card2 = json2.Deserialize<MonumentCard>();
                if (card2 is not null && QualityIssues(card2, story).Count < QualityIssues(card, story).Count) card = card2;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Log?.Invoke("Переписать не успели — оставляю первый вариант."); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("Переписать не удалось: " + ex.Message); }
        }
        await FactCheckAsync(card, withFacts, ct);

        // Что осталось пустым — не показываем: лучше меньше разделов, чем «просто факт».
        card.Sections = card.Sections.Where(IsSubstantial).ToList();

        // Источники — только реально прочитанные и давшие факты (а не придуманные моделью).
        card.Sources = withFacts.Select(s => new SourceLink { Title = s.Source.Title, Url = s.Source.Url }).ToList();
        if (card.Confidence <= 0) card.Confidence = 1;
        return card;
    }

    // Пустые общие фразы, за которыми нет конкретики.
    private static readonly string[] Cliches =
        ["одним из наиболее значимых", "одним из самых значимых", "имеет большое значение", "уникальный памятник",
         "по сей день", "сильно пострадал.", "является символом", "богатую историю", "богатой истории", "символом",
         "важным этапом", "уникальный пример", "уникальным примером", "ценным элементом", "играет важную роль", "стало важным"];

    private static int Words(string? s) => string.IsNullOrWhiteSpace(s) ? 0 : s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static bool HasCliche(string? s) => s is not null && Cliches.Any(c => s.Contains(c, StringComparison.OrdinalIgnoreCase));

    /// <summary>Врезка «по делу»: не короче 18 слов и без пустых фраз.</summary>
    private static bool IsSubstantial(CardSection s) => Words(s.Text) >= 18 && !HasCliche(s.Text);

    public static List<string> QualityIssues(MonumentCard card, StoryOptions story)
    {
        var issues = new List<string>();
        int words = Words(card.Story);
        if (words < story.Detail.Words * 0.6)
            issues.Add($"story слишком короткий: {words} слов, нужно около {story.Detail.Words}");
        var weak = card.Sections.Where(s => !IsSubstantial(s)).Select(s => $"«{s.Title}»").ToList();
        if (weak.Count > 0)
            issues.Add($"врезки {string.Join(", ", weak)} пустые (одна общая фраза) — дополни конкретикой из фактов или удали");
        if (HasCliche(card.Story) || HasCliche(card.Hook))
            issues.Add("в тексте есть пустые общие фразы («один из наиболее значимых», «по сей день» и т. п.) — замени конкретикой");
        // «Летопись»: больше трети предложений начинаются с «В 1xxx году».
        var sentences = (card.Story ?? "").Split(['.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int yearStarts = sentences.Count(x => System.Text.RegularExpressions.Regex.IsMatch(x, @"^(В|С|К)\s+\d{3,4}"));
        if (sentences.Length >= 6 && yearStarts * 3 > sentences.Length)
            issues.Add("story читается как летопись — слишком много предложений начинаются с года; построй связный рассказ с переходами");
        return issues;
    }

    /// <summary>
    /// Сверка готового текста с фактами: модель правит только ошибочные места (даты, имена, хронология,
    /// склеенные события). Это улучшение, не обязательный шаг — не дольше RewriteBudget.
    /// </summary>
    private async Task FactCheckAsync(MonumentCard card, IReadOnlyList<SourceFacts> facts, CancellationToken ct)
    {
        var sb = new StringBuilder("ФАКТЫ:").AppendLine();
        foreach (var f in facts.SelectMany(x => x.Facts))
            sb.AppendLine($"- {(f.IsLegend ? "(легенда) " : "")}{f.Text}{(string.IsNullOrWhiteSpace(f.Year) ? "" : $" [{f.Year}]")}");
        sb.AppendLine().AppendLine("HOOK:").AppendLine(card.Hook).AppendLine().AppendLine("STORY:").AppendLine(card.Story);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(RewriteBudget);
        try
        {
            Log?.Invoke("Сверяю рассказ с фактами…");
            var json = await llm.CallToolAsync(FactCheckPrompt, sb.ToString(), SubmitCheckedTool(), budget.Token, temperature: 0);
            var story = json["story"]?.ToString();
            var hook = json["hook"]?.ToString();
            int fixes = json["fixes"]?.AsArray().Count ?? 0;
            // Защита: исправленный текст не должен «схлопнуться».
            if (!string.IsNullOrWhiteSpace(story) && Words(story) >= Words(card.Story) * 0.7)
            {
                card.Story = story;
                if (!string.IsNullOrWhiteSpace(hook)) card.Hook = hook;
                Log?.Invoke(fixes == 0 ? "Сверка: ошибок не найдено."
                    : $"Сверка: исправлено мест — {fixes}: " + string.Join(" | ", json["fixes"]!.AsArray().Select(x => x?.ToString())));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Log?.Invoke("Сверить не успели — оставляю текст как есть."); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("Сверка не удалась: " + ex.Message); }
    }

    private const string FactCheckPrompt = """
        Ты — редактор-фактчекер. Сверь HOOK и STORY со списком ФАКТОВ.
        Найди и исправь ТОЛЬКО ошибки:
        - дата, имя или событие не совпадает с фактами или взято из другого факта;
        - нарушена хронология или эпоха (например, событие XIX века названо «послевоенным»);
        - утверждение, которого нет в фактах (выдуманные подробности, причины, связи) — убери его;
        - легенда подана как факт.
        Всё остальное (стиль, порядок, абзацы через пустую строку) оставь как есть. Ничего не добавляй.
        Вызови submit_checked: исправленные hook и story целиком и список исправлений fixes (пустой, если ошибок нет).
        """;

    private static JsonObject SubmitCheckedTool() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "submit_checked",
            ["description"] = "Вернуть проверенный текст.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["hook"] = new JsonObject { ["type"] = "string" },
                    ["story"] = new JsonObject { ["type"] = "string" },
                    ["fixes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Что исправлено" },
                },
                ["required"] = new JsonArray("hook", "story", "fixes"),
            },
        },
    };

    private static JsonObject SubmitFactsTool() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "submit_facts",
            ["description"] = "Вернуть факты об объекте из этого источника.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["facts"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Факт одним предложением" },
                                ["year"] = new JsonObject { ["type"] = "string", ["description"] = "Год или период, если есть" },
                                ["is_legend"] = new JsonObject { ["type"] = "boolean", ["description"] = "Это предание/легенда" },
                            },
                            ["required"] = new JsonArray("text", "is_legend"),
                        },
                    },
                },
                ["required"] = new JsonArray("facts"),
            },
        },
    };
}
