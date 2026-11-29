using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Sdk.Llm;

namespace NovguGuide.Sdk.Example;

/// <summary>Стиль и длина рассказа.</summary>
public sealed record StoryOptions(string StyleTitle, string StylePrompt, int Words, int Sections)
{
    public static readonly StoryOptions Guide = new("Экскурсовод",
        "Живая речь экскурсовода у объекта: обращайся к слушателю, указывай, куда посмотреть.", 350, 3);
}

/// <summary>
/// Конвейер получения контента карточки (map → reduce):
/// запросы → источники → факты по каждому источнику → карточка → проверка качества → сверка с фактами.
/// Все вызовы LLM — через <see cref="LlmClient.GetStructuredAsync"/> (принудительная функция + проверка схемы).
/// </summary>
public sealed class ContentPipeline(LlmClient llm, OpenSources sources)
{
    public int MaxSourcesPerKind { get; set; } = 2;      // 2 веб + 2 научные + Википедия
    public int MaxCharsPerSource { get; set; } = 5000;
    public TimeSpan PageTimeout { get; set; } = TimeSpan.FromSeconds(12);
    public TimeSpan OptionalStepBudget { get; set; } = TimeSpan.FromSeconds(60); // переписывание и сверка

    public event Action<string>? Log;

    private static readonly string[] TravelAndSocial =
        ["youtube.com", "vk.com", "dzen.ru", "rutube.ru", "pinterest.com", "instagram.com", "tripadvisor.ru", "tripadvisor.com",
         "tripster.ru", "putevka.com", "sutochno.ru", "ostrovok.ru", "booking.com", "101hotels.com", "tutu.ru", "kudago.com", "afisha.ru", "ok.ru", "t.me"];

    private static readonly string[] OtherCities =
        ["вологод", "киев", "полоцк", "тобольск", "казан", "константинопол", "стамбул", "пскова", "москв", "нижний новгород", "нижнего новгорода", "нижегород"];

    private static readonly string[] Cliches =
        ["одним из наиболее значимых", "одним из самых значимых", "имеет большое значение", "уникальный памятник", "по сей день",
         "является символом", "богатой истории", "важным этапом", "уникальный пример", "играет важную роль"];

    public async Task<MonumentCard> RunAsync(string objectName, IReadOnlyList<HistoricalPhoto> photos, StoryOptions story, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        void Step(string s) => Log?.Invoke($"[{sw.Elapsed.TotalSeconds,5:F0} с] {s}");

        // 1. LLM: поисковые запросы → string[]
        string[] queries;
        try
        {
            var q = await llm.GetStructuredAsync(Prompts.Queries, $"Объект: {objectName}, Великий Новгород.",
                "submit_queries", "Вернуть поисковые запросы.", Schemas.Queries(), temperature: 0.3, ct: ct);
            queries = q.Json["queries"]!.AsArray().Select(x => x!.GetValue<string>().Trim())
                .Select(x => x.Contains("Новгород", StringComparison.OrdinalIgnoreCase) ? x : x + " Великий Новгород").ToArray();
        }
        catch (LlmException ex)
        {
            Step("Запросы по шаблону: " + ex.Message);
            queries = [$"{objectName} Новгород история строительства", $"{objectName} Новгород реставрация археология"];
        }
        Step("Запросы: " + string.Join(" | ", queries));

        // 2. Код: источники (без LLM)
        var docs = await CollectAsync(objectName, queries, ct);
        Step($"Источников: {docs.Count} ({string.Join(", ", docs.Select(d => new Uri(d.Url).Host))})");

        // 3. LLM ×N: факты по каждому источнику (map)
        var facts = new List<(SourceDoc Doc, List<ExtractedFact> Facts)>();
        foreach (var d in docs)
        {
            try
            {
                var r = await llm.GetStructuredAsync<FactsDto>(Prompts.Extract,
                    $"Объект: {objectName}\nИсточник [S{d.Id}]: {d.Title}\n\nТЕКСТ ИСТОЧНИКА:\n{d.Text}",
                    "submit_facts", "Вернуть факты об объекте из этого источника.", Schemas.Facts(), temperature: 0, ct: ct);
                facts.Add((d, r.Value.Facts.Where(f => !string.IsNullOrWhiteSpace(f.Text)).ToList()));
                Step($"[S{d.Id}] {new Uri(d.Url).Host}: фактов {facts[^1].Facts.Count} ({r.Model})");
            }
            catch (LlmException ex) { Step($"[S{d.Id}] пропущен: {ex.Message}"); }
        }
        var withFacts = facts.Where(f => f.Facts.Count > 0).ToList();
        int total = withFacts.Sum(f => f.Facts.Count);
        if (total == 0) throw new InvalidOperationException("Не удалось выписать ни одного факта (LLM недоступна или источников нет).");

        // Длина под объём материала: мало фактов — короче текст, иначе модель «добивает» объём водой.
        var effective = story with
        {
            Words = Math.Min(story.Words, Math.Max(120, total * 20)),
            Sections = Math.Min(story.Sections, Math.Max(1, total / 8)),
        };

        // 4. LLM: карточка (reduce)
        var user = BuildComposeInput(objectName, withFacts, photos, effective);
        var cardResult = await llm.GetStructuredAsync<MonumentCard>(Prompts.Compose, user,
            "submit_card", "Вернуть карточку объекта.", Schemas.Card(), temperature: 0.3, ct: ct);
        var card = cardResult.Value;
        Step($"Карточка: {Words(card.Story)} слов, разделов {card.Sections.Count} ({cardResult.Model})");

        // 5. Код → (возможно) LLM: переписать при серьёзных проблемах, не дольше OptionalStepBudget
        var problems = QualityIssues(card, effective);
        if (problems.Count > 0)
        {
            Step("Проверка: " + string.Join("; ", problems) + " — переписываю");
            var fixedCard = await WithBudget(t => llm.GetStructuredAsync<MonumentCard>(Prompts.Compose,
                user + "\n\nТВОЙ ПРЕДЫДУЩИЙ ВАРИАНТ:\n" + cardResult.Json.ToJsonString() +
                "\n\nИСПРАВЬ ЭТИ ПРОБЛЕМЫ и верни карточку целиком:\n- " + string.Join("\n- ", problems),
                "submit_card", "Вернуть карточку объекта.", Schemas.Card(), temperature: 0.3, ct: t), ct);
            if (fixedCard is not null && QualityIssues(fixedCard.Value, effective).Count < problems.Count) card = fixedCard.Value;
        }

        // 6. LLM: сверка с фактами, не дольше OptionalStepBudget
        var check = new StringBuilder("ФАКТЫ:\n");
        foreach (var f in withFacts.SelectMany(x => x.Facts)) check.AppendLine("- " + f);
        check.AppendLine().AppendLine("HOOK:").AppendLine(card.Hook).AppendLine().AppendLine("STORY:").AppendLine(card.Story);
        var checkedResult = await WithBudget(t => llm.GetStructuredAsync(Prompts.FactCheck, check.ToString(),
            "submit_checked", "Вернуть проверенный текст.", Schemas.Checked(), temperature: 0, ct: t), ct);
        if (checkedResult is not null && Words(checkedResult.Json["story"]!.GetValue<string>()) >= Words(card.Story) * 0.7)
        {
            card.Story = checkedResult.Json["story"]!.GetValue<string>();
            card.Hook = checkedResult.Json["hook"]!.GetValue<string>();
            var fixes = checkedResult.Json["fixes"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            Step(fixes.Count == 0 ? "Сверка: ошибок не найдено" : "Сверка исправила: " + string.Join(" | ", fixes));
        }
        else Step("Сверка не выполнена — текст оставлен как есть");

        // 7. Код: финальная сборка — модели не доверяем ссылки, фото и «пустые» разделы
        card.Sections = card.Sections.Where(s => Words(s.Text) >= 18 && !HasCliche(s.Text)).ToList();
        card.Sources = withFacts.Select(f => new SourceLink { Title = f.Doc.Title, Url = f.Doc.Url }).ToList();
        var byId = photos.ToDictionary(p => p.Cid);
        card.Eras = card.Eras.Where(e => byId.ContainsKey(e.PhotoId)).DistinctBy(e => e.PhotoId).Select(e =>
        {
            var p = byId[e.PhotoId];
            e.Year = p.YearText; e.ImageUrl = p.ImageUrl; e.PageUrl = p.PageUrl;
            return e;
        }).OrderBy(e => byId[e.PhotoId].Year).ToList();
        Step("Готово");
        return card;
    }

    private async Task<List<SourceDoc>> CollectAsync(string name, string[] queries, CancellationToken ct)
    {
        var docs = new List<SourceDoc>();
        try
        {
            if (await sources.WikipediaAsync(name + " Великий Новгород", MaxCharsPerSource * 3 / 2, ct) is { } w)
                docs.Add(w with { Id = 1 });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("Википедия: " + ex.Message); }

        var candidates = new List<SearchItem>();
        for (int i = 0; i < queries.Length; i++)
        {
            try
            {
                if (sources.HasTavily && i < 2) candidates.AddRange(await sources.TavilyAsync(queries[i], 6, TravelAndSocial, ct));
                candidates.AddRange(await sources.CyberLeninkaAsync(queries[i], 10, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("Поиск: " + ex.Message); }
        }

        // Отбор кодом: про этот объект в Новгороде, без других городов и соцсетей/турсайтов.
        var key = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('«', '»').ToLowerInvariant())
            .Where(w => w.Length > 4).Select(w => w[..^2]).FirstOrDefault() ?? "";
        bool Relevant(SearchItem c)
        {
            if (OtherCities.Any(c.Title.ToLowerInvariant().Contains)) return false;
            if (TravelAndSocial.Any(h => c.Url.Contains(h, StringComparison.OrdinalIgnoreCase)) || c.Url.Contains("wikipedia.org")) return false;
            var t = (c.Title + " " + c.Passage + " " + OpenSources.Cut(c.Text ?? "", 3000)).ToLowerInvariant();
            return t.Contains("новгород") && t.Contains(key);
        }
        var picked = candidates.Where(c => Uri.TryCreate(c.Url, UriKind.Absolute, out _)).Where(Relevant)
            .DistinctBy(c => c.Url.Contains("cyberleninka.ru") ? c.Url : new Uri(c.Url).Host).ToList();
        var web = picked.Where(c => !c.Url.Contains("cyberleninka.ru")).Take(MaxSourcesPerKind + 1);
        var science = picked.Where(c => c.Url.Contains("cyberleninka.ru")).Take(MaxSourcesPerKind + 1);

        var loaded = await Task.WhenAll(web.Concat(science).Select(async c =>
        {
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(PageTimeout); // одна «подвисшая» страница не держит весь сбор
                var text = c.Text is { Length: > 0 } raw ? OpenSources.Cut(raw, MaxCharsPerSource) : await sources.PageTextAsync(c.Url, MaxCharsPerSource, t.Token);
                return text.Length < 800 ? null : (c, text);
            }
            catch (Exception) { return ((SearchItem, string)?)null; }
        }));
        var ok = loaded.Where(x => x is not null).Select(x => x!.Value).ToList();
        foreach (var (c, text) in ok.Where(x => !x.Item1.Url.Contains("cyberleninka")).Take(MaxSourcesPerKind)
                     .Concat(ok.Where(x => x.Item1.Url.Contains("cyberleninka")).Take(MaxSourcesPerKind)))
            docs.Add(new SourceDoc(docs.Count + 1, c.Title, c.Url, text));
        return docs;
    }

    private static string BuildComposeInput(string name, List<(SourceDoc Doc, List<ExtractedFact> Facts)> facts,
        IReadOnlyList<HistoricalPhoto> photos, StoryOptions story)
    {
        var sb = new StringBuilder($"Объект: {name}.\n\nФАКТЫ ИЗ ИСТОЧНИКОВ:\n");
        foreach (var (doc, list) in facts)
        {
            sb.AppendLine($"[S{doc.Id}] {doc.Title}");
            foreach (var f in list) sb.AppendLine("  - " + f);
        }
        sb.AppendLine();
        if (photos.Count == 0) sb.AppendLine("Исторических фото PastVu нет — eras оставь пустым.");
        else
        {
            sb.AppendLine("Исторические фото PastVu (photo_id | год | название):");
            foreach (var p in photos) sb.AppendLine($"{p.Cid} | {p.YearText} | {p.Title}");
        }
        sb.AppendLine().AppendLine($"Стиль: «{story.StyleTitle}». {story.StylePrompt}");
        sb.AppendLine($"Длина story: около {story.Words} слов. Врезок sections: до {story.Sections}.");
        return sb.ToString();
    }

    private async Task<T?> WithBudget<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) where T : class
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(OptionalStepBudget);
        try { return await action(budget.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Log?.Invoke("Необязательный шаг не уложился в бюджет времени — пропущен"); return null; }
        catch (LlmException ex) { Log?.Invoke("Необязательный шаг не удался: " + ex.Message); return null; }
    }

    public static List<string> QualityIssues(MonumentCard card, StoryOptions story)
    {
        var issues = new List<string>();
        if (Words(card.Story) < story.Words * 0.6) issues.Add($"story слишком короткий: {Words(card.Story)} слов, нужно около {story.Words}");
        if (HasCliche(card.Story) || HasCliche(card.Hook)) issues.Add("есть пустые общие фразы — замени конкретикой из фактов");
        var sentences = card.Story.Split(['.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (sentences.Length >= 6 && sentences.Count(s => Regex.IsMatch(s, @"^(В|С|К)\s+\d{3,4}")) * 3 > sentences.Length)
            issues.Add("story читается как летопись по годам — построй связный рассказ с переходами");
        return issues;
    }

    private static int Words(string? s) => string.IsNullOrWhiteSpace(s) ? 0 : s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    private static bool HasCliche(string? s) => s is not null && Cliches.Any(c => s.Contains(c, StringComparison.OrdinalIgnoreCase));

    private sealed class FactsDto
    {
        [System.Text.Json.Serialization.JsonPropertyName("facts")] public List<ExtractedFact> Facts { get; set; } = [];
    }
}
