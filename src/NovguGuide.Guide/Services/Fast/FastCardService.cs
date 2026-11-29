using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Providers.Real;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>Настройки быстрой карточки (секция <c>Guide:Fast</c>). Ключ Tavily — только из конфигурации/окружения.</summary>
public sealed class FastCardOptions
{
    public string TavilyApiKey { get; set; } = "";
    /// <summary>Каталог дискового кэша выдачи Tavily (null — только память).</summary>
    public string? TavilyCacheDir { get; set; }
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "gpt-oss:20b";
    /// <summary>«low»/«medium»/«high» для gpt-oss (выключить нельзя); «false» — для моделей, где раздумье отключается (qwen3).</summary>
    public string Think { get; set; } = "low";
    public int NumCtx { get; set; } = 8192;
    /// <summary>Лимит токенов ответа вместе с раздумьем (у gpt-oss раздумье иногда длинное — нужен запас).</summary>
    public int NumPredict { get; set; } = 2600;
    public double Temperature { get; set; } = 0.3;
    public int LlmTimeoutSeconds { get; set; } = 240;
    public int MaxFragments { get; set; } = 6;
    public int FragmentChars { get; set; } = 1500;
    /// <summary>Сколько страниц забирать через Tavily extract (1 кредит на 5 адресов).</summary>
    public int ExtractPages { get; set; } = 5;
    /// <summary>
    /// Материал для облачной модели: у неё большой контекст, и лимиты локальной модели (8k) не нужны. Объём карточки упирается
    /// в объём фрагментов: модель не может написать 650 слов без повторов из 700 слов источников. Масштабируется длиной (кратко 0,6, подробно 1,5).
    /// </summary>
    public int CloudFragmentChars { get; set; } = 4500;
    public int CloudMaxFragments { get; set; } = 7;
    public int CloudExtractPages { get; set; } = 7;
    /// <summary>Вырезать предложения с цепочкой из 8+ слов источника подряд.</summary>
    public bool StrictVerbatim { get; set; } = true;
    public double CacheHours { get; set; } = 24;
    public string City { get; set; } = "Великий Новгород";
    /// <summary>«ollama» (локальная модель, по умолчанию) или «cloud» — OpenAI-совместимый сервис (Gemini и др.).</summary>
    public string Provider { get; set; } = "ollama";
    /// <summary>Адрес облачного API, например https://generativelanguage.googleapis.com/v1beta/openai.</summary>
    public string CloudBaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/openai";
    /// <summary>Ключ облачного API — только из конфигурации или окружения (GEMINI_API_KEY), не логируется.</summary>
    public string CloudApiKey { get; set; } = "";
    public string CloudModel { get; set; } = "gemini-3.5-flash-lite";
    /// <summary>Раздумье облачной модели: none/minimal/low/medium/high (пусто — по умолчанию сервиса).</summary>
    public string CloudReasoning { get; set; } = "low";
    /// <summary>Запас max_tokens под рассуждения облачной модели (они считаются в том же лимите).</summary>
    public int CloudReasoningBudget { get; set; } = 6000;
    /// <summary>Облако отвечает JSON по схеме (structured output) вместо разметки меток. Эксперимент: текст показывается после ответа, не по ходу.</summary>
    public bool CloudStructured { get; set; }
    /// <summary>Сколько раз повторить облачный вызов при 503 или оборванном ответе (только в режиме JSON: там ответ разбирается целиком).</summary>
    public int CloudRetries { get; set; } = 2;
    /// <summary>Отладка: сохранить сырой ответ модели в результат (поле raw). В ответе нет данных пользователя — только текст о достопримечательности.</summary>
    public bool DebugRaw { get; set; }
    /// <summary>Запросы в поиск пишет облачная модель под объект и фокус (второй вызов модели, +1–3 с); иначе — шаблон кода.</summary>
    public bool LlmQueries { get; set; }
    /// <summary>Эксперимент «рассказ» (NarrativeCard): single / paragraphs / anchors; пусто — план блоков (BlockPlanner). Только при CloudStructured.</summary>
    public string CloudNarrative { get; set; } = "";
    /// <summary>Эксперимент: взять фрагменты и сводку из сохранённого ответа API (поле fast) вместо поиска — одинаковый материал для сравнения промптов.</summary>
    public string? ReplayFile { get; set; }
    /// <summary>Модель, которой фактически пишется карточка (для ключа кэша и замеров).</summary>
    public string ActiveModel => Provider == "cloud" ? CloudModel + (CloudStructured ? "+json" : "") + (LlmQueries ? "+q" : "") + (CloudNarrative.Length > 0 ? "+" + CloudNarrative : "") : Model;
}

/// <summary>Итог быстрой карточки: блоки, источники, что вырезала проверка, замеры.</summary>
public sealed class FastCardResult
{
    public ObjectRef Object { get; set; } = new();
    public string Summary { get; set; } = "";
    public string Dating { get; set; } = "";
    public List<FastBlock> Blocks { get; set; } = [];
    public List<FastFragment> Fragments { get; set; } = [];
    public List<string> Queries { get; set; } = [];
    public List<FastRemoved> Removed { get; set; } = [];
    public List<FastRedirect> Redirects { get; set; } = [];
    public List<FastRejected> Rejected { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public Dictionary<string, double> Timings { get; set; } = [];
    public int LlmCalls { get; set; }
    /// <summary>Какая модель писала карточку.</summary>
    public string Model { get; set; } = "";
    /// <summary>Сырой ответ модели (только при Guide:Fast:DebugRaw).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Raw { get; set; }
    public int TavilyCredits { get; set; }
    public LlmStreamStats? Llm { get; set; }
    public bool FromCache { get; set; }
    /// <summary>Акцент карточки (темы по важности); пусто — сбалансированная.</summary>
    public List<string> Focus { get; set; } = [];
    /// <summary>Покрытие тем отобранными фрагментами: high / medium / low (у преданий ещё none).</summary>
    public Dictionary<string, string> Coverage { get; set; } = [];
    /// <summary>Режим «рассказ»: роль абзаца (ключ блока → focus/main/topic), вычисленная по тегам тем после проверки.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Roles { get; set; }
    /// <summary>Режим «рассказ»: главная тема абзаца (ключ блока → тема).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? ParaTopics { get; set; }

    /// <summary>Та же карточка в формате ObjectCard (типизированные блоки, источники, хронология).</summary>
    public ObjectCard ToObjectCard()
    {
        static string Sid(int n) => $"s{n}";
        var card = new ObjectCard { Object = Object, Title = Object.Name, Summary = Summary, Warnings = [.. Warnings] };
        if (Focus.Count > 0 || Coverage.Count > 0) card.Focus = new CardFocus { Topics = [.. Focus], Coverage = new(Coverage) };
        // фокус-блок «items-тема» встраивается в раздел своей темы элементами (CardItem); без раздела — отдельным блоком
        static string TopicOf(string key) => key.StartsWith("section-") ? key["section-".Length..] : key.StartsWith("items-") ? key["items-".Length..] : key;
        var hosts = Blocks.Where(b => b.Kind is FastBlockKind.Text or FastBlockKind.Legend && b.Key != "story").Select(b => b.Key == "legends" ? "legends" : TopicOf(b.Key)).ToHashSet();
        card.Sources = Fragments.Select(f => new Source
        {
            Id = Sid(f.N), Url = f.Url, Title = f.Title, Publisher = f.Host, RetrievedAt = DateTimeOffset.UtcNow,
            Tier = f.Url.Contains("wikipedia.org") ? 2 : FragmentSelector.TierBonus(f.Url) > 0 ? 1 : 3,
        }).ToList();
        foreach (var b in Blocks)
        {
            if (b.Kind == FastBlockKind.Timeline)
            {
                card.Timeline = new Timeline
                {
                    Events = b.Items.Select((x, i) => new TimelineEvent
                    {
                        Id = $"t{i + 1}", DateLabel = x.Date ?? "", Title = x.Text, SourceIds = x.Cites.Select(Sid).ToList(),
                        YearFrom = Regex.Match(x.Date ?? "", @"\d{3,4}") is { Success: true } m ? int.Parse(m.Value) : null,
                    }).ToList(),
                };
                continue;
            }
            if (b.Kind is FastBlockKind.Summary or FastBlockKind.Dating) continue;
            var topic = ParaTopics?.GetValueOrDefault(b.Key) ?? (b.Kind == FastBlockKind.Legend ? "legends" : TopicOf(b.Key));
            var items = b.Kind == FastBlockKind.Items
                ? b.Items.Select(x => new CardItem { Title = x.Title ?? "", Where = x.Where, Date = x.Date, Text = x.Text, SourceIds = x.Cites.Select(Sid).ToList() }).ToList()
                : null;
            var cites = b.Paragraphs.SelectMany(p => p).Concat(b.Items).SelectMany(x => x.Cites).ToList();
            if (b.Kind == FastBlockKind.Items && hosts.Contains(topic)
                && card.Blocks.FirstOrDefault(x => x.Id == (topic == "legends" ? "legends" : "section-" + topic)) is { } host)
            {
                host.Items = items;
                host.SourceIds = host.SourceIds.Concat(cites.Select(Sid)).Distinct().OrderBy(x => int.Parse(x[1..])).ToList();
                continue;
            }
            var type = topic switch
            {
                "story" => BlockType.History,
                "history" => BlockType.History, "architecture" => BlockType.Architecture, "icons" => BlockType.Culture, "people" => BlockType.People,
                "legends" => BlockType.Legends, "views" => BlockType.Other,
                _ => b.Kind switch { FastBlockKind.Facts => BlockType.Facts, _ => BlockType.Other },
            };
            var role = Roles?.GetValueOrDefault(b.Key) ?? b.Key switch
            {
                "hook" => Focus.Count > 0 ? "focus" : "main",
                "story" => "main",
                _ when Focus.Contains(topic) && (b.Key.StartsWith("section-") || b.Key.StartsWith("items-") || b.Key == "legends") => "focus",
                _ when b.Key.StartsWith("section-") || b.Key == "legends" => "topic",
                _ => "support",
            };
            var paragraphs = b.Kind == FastBlockKind.Items ? []
                : b.Items.Count > 0 ? b.Items.Select(x => x.Text).ToList()
                : b.Paragraphs.Select(p => string.Join(" ", p.Select(x => x.Text))).ToList();
            card.Blocks.Add(new CardBlock
            {
                Id = b.Key, Type = type, Heading = b.Heading, Paragraphs = paragraphs, Role = role, Items = items,
                SourceIds = cites.Distinct().Order().Select(Sid).ToList(),
            });
        }
        card.Quality = new CardQuality { Issues = Removed.Select(r => $"{r.Block}: {r.Reason}").Distinct().ToList() };
        return card;
    }
}

/// <summary>
/// Быстрая карточка на реальном поиске (схема «план кодом + один потоковый вызов»):
/// Википедия и Tavily search параллельно → Tavily extract лучших страниц → отбор фрагментов кодом →
/// один вызов локальной модели с метками блоков → проверка каждого предложения кодом по мере генерации.
/// Сводка и датировка из Википедии показываются сразу, до модели. Результат кэшируется.
/// </summary>
public sealed class FastCardService(HttpClient http, GuideOptions guide, FastCardOptions options, IMemoryCache cache, ILogger<FastCardService> log)
{
    readonly TavilySource tavily = new(http, options.TavilyApiKey, options.TavilyCacheDir);
    readonly OllamaStream ollama = new(http, options.OllamaUrl);
    readonly OpenAiStream cloud = new(http, options.CloudBaseUrl, options.CloudApiKey);
    readonly WikipediaSource wikipedia = new(http, guide);

    public bool IsConfigured => tavily.IsConfigured;

    /// <param name="focus">Поле focus запроса: темы акцента по важности; null — из preferences.interests, пусто — сбалансированная карточка.</param>
    public async Task<FastCardResult> BuildAsync(ObjectRef obj, Preferences? preferences, Action<FastCardEvent>? onEvent, CancellationToken ct,
        IReadOnlyList<string>? focus = null)
    {
        var profile = FastProfile.From(preferences ?? new Preferences(), focus);
        var cacheKey = $"fast-card:{options.ActiveModel}:{obj.Id}:{obj.Name}:{profile.Key()}";
        if (options.CacheHours > 0 && cache.TryGetValue(cacheKey, out FastCardResult? cached) && cached is not null)
            return Clone(cached);

        var sw = Stopwatch.StartNew();
        double Now() => Math.Round(sw.Elapsed.TotalSeconds, 2);
        var r = new FastCardResult { Object = obj };
        var shortName = obj.Name;
        var ours = FragmentSelector.OursPattern(obj.Name, obj.Aliases);

        List<FastFragment> picked; List<FastRejected> rejected;
        var needLegends = profile.Legends != "none";
        if (options.ReplayFile is { Length: > 0 } replayFile)
        {
            // эксперимент: тот же материал, что в сохранённом ответе, — сравнение промптов без влияния поиска
            (r.Summary, r.Dating, picked) = LoadReplay(replayFile);
            rejected = [];
            r.Fragments = picked; r.Queries = ["(replay)"];
        }
        else
        {
            // 1. параллельно: Википедия и поиск (обзор + темы фокуса); запросы — шаблон кода или облачная модель под фокус
            var wikiTask = wikipedia.FindAsync(obj, preferences?.Language ?? "ru", ct);
            var queries = BlockPlanner.Queries(shortName, options.City, profile);
            if (options.LlmQueries && options.Provider == "cloud" && cloud.IsConfigured)
            {
                var llmQueries = await WriteQueries(shortName, profile, ours, r, ct);
                if (llmQueries is not null) queries = llmQueries;
                else r.Warnings.Add("Модель не составила запросы в поиск — взяты стандартные.");
                r.Timings["queries"] = Now();
            }
            r.Queries = queries;
            var searchTasks = queries.Select(q => SafeSearch(q, ct)).ToList();

            // 2. мгновенный экран: сводка и датировка из Википедии
            SourceDocument? wiki = null;
            try { wiki = (await wikiTask).FirstOrDefault(); }
            catch (ProviderException ex) { r.Warnings.Add("Википедия недоступна."); log.LogWarning("fast-card: wikipedia {Kind}", ex.Code); }
            if (wiki is not null)
            {
                (r.Summary, r.Dating) = BlockPlanner.FromWikipedia(wiki.Text);
                r.Timings["instant"] = Now();
                onEvent?.Invoke(new("instant", "summary", FastBlockKind.Summary, Entry: new FastEntry { Text = r.Summary, Date = r.Dating, At = Now() }));
            }

            var searches = await Task.WhenAll(searchTasks);
            r.Timings["search"] = Now();
            r.TavilyCredits += searches.Count(s => s is { Cached: false });

            // 3. текст лучших страниц: по одной из каждого запроса, затем по рангу
            var hits = searches.Where(s => s is not null).SelectMany(s => s!.Value).ToList();
            var cloudMaterial = options.Provider == "cloud";
            var top = PickForExtract(hits, queries, ours, profile.ExtractPages(cloudMaterial ? options.CloudExtractPages : options.ExtractPages));
            var pages = new List<FastPage>();
            if (wiki is not null)
            {
                var windows = FragmentSelector.Windows(wiki.Text);
                if (windows.Count > 0)
                    pages.Add(new FastPage(wiki.Source.Url, wiki.Source.Title + " — Википедия", "wikipedia", 0.8,
                        [windows[0], .. windows.Skip(1).OrderByDescending(w => FragmentSelector.InterestScore(w, profile.Interests)).Take(cloudMaterial ? (int)Math.Round(8 * profile.MaterialScale) : profile.Length == "detailed" ? 6 : 4)], IsWikipedia: true, AllWindows: windows));
            }
            try
            {
                var ex = await tavily.ExtractAsync(top.Select(t => t.Url).ToList(), ct);
                if (!ex.Cached) r.TavilyCredits += (top.Count + 4) / 5;
                foreach (var t in top)
                {
                    var raw = ex.Value.FirstOrDefault(p => FragmentSelector.NormalizeUrl(p.Url) == FragmentSelector.NormalizeUrl(t.Url))?.RawContent ?? "";
                    var windows = FragmentSelector.Windows(raw).Where(w => ours.IsMatch(w) || FragmentSelector.InterestScore(w, profile.Interests) > 0.3).ToList();
                    if (windows.Count > 0) pages.Add(new FastPage(t.Url, t.Title, t.Query, t.Score, windows));
                }
            }
            catch (ProviderException ex)
            {
                r.Warnings.Add("Тексты страниц недоступны — карточка только по Википедии.");
                log.LogWarning("fast-card: extract {Kind}", ex.Code);
            }
            r.Timings["extract"] = Now();

            // 4. отбор фрагментов кодом
            (picked, rejected) = FragmentSelector.Select(pages, ours, profile.Interests, needLegends, profile.Fragments(cloudMaterial ? options.CloudMaxFragments : options.MaxFragments),
                cloudMaterial ? (int)Math.Round(options.CloudFragmentChars * profile.MaterialScale) : profile.FragmentChars(options.FragmentChars),
                cover: ["history", "architecture", "icons"]);
            r.Fragments = picked; r.Rejected = rejected;
            r.Timings["select"] = Now();
        }
        if (picked.Count == 0)
        {
            r.Warnings.Add("Не нашлось источников об объекте — карточка не составлена.");
            return r;
        }
        var hasLegends = picked.Any(p => SentenceChecker.Legend().IsMatch(p.Text));
        if (needLegends && !hasLegends) r.Warnings.Add("Преданий в найденных источниках нет — блок не показан.");

        // 5. план кодом и один потоковый вызов модели
        r.Focus = [.. profile.Focus];
        r.Coverage = FragmentSelector.Coverage(picked, FastProfile.AllTopics.Where(t => t != "views"));
        if (profile.Focus.Contains("legends")) r.Coverage["legends"] = hasLegends ? r.Coverage["legends"] : "none";
        foreach (var t in profile.Focus)
        {
            var name = BlockPlanner.TopicHeadings[t];
            if (t == "views") r.Warnings.Add("Фокус «Что посмотреть»: исторических и современных фото в быстрой карточке пока нет — точки съёмки только по описаниям источников.");
            else if (r.Coverage.GetValueOrDefault(t) is "low" or "none") r.Warnings.Add($"Фокус «{name}»: в источниках об этом почти нет сведений — акцент ослаблен.");
        }
        var plan = BlockPlanner.Plan(profile, hasLegends, summaryReady: r.Summary.Length > 0, r.Coverage);
        var fragmentTexts = picked.ToDictionary(p => p.N, p => p.Text);
        var checker = new SentenceChecker(fragmentTexts, obj.Name, options.City, options.StrictVerbatim, profile.Style);
        // режим «рассказ»: скелет постоянный, плана блоков у парсера нет (ключи абзацев n1, n2… задаёт разметка)
        var narrative = options.CloudStructured && NarrativeCard.Variants.Contains(options.CloudNarrative) ? options.CloudNarrative : null;
        (string Markup, List<NarrativeCard.Para> Paras, List<NarrativeCard.NavItem> Items)? narrated = null;
        var parser = new BlockStreamParser(checker, narrative is null ? plan : [], Now, onEvent);
        object think = options.Think is "false" or "" ? false : options.Think;
        r.LlmCalls++;
        var maxOut = profile.Length == "detailed" ? options.NumPredict + 2200 : options.NumPredict + 400;
        r.Model = options.ActiveModel;
        if (options.Provider == "cloud")
        {
            if (!cloud.IsConfigured) throw ProviderException.NotConfigured(OpenAiStream.Name, "Облачная модель не настроена (Guide:Fast:CloudApiKey или GEMINI_API_KEY).");
            // У Gemini рассуждения расходуют тот же max_tokens, что и ответ: даём запас, иначе карточка обрывается на ~500 токенах.
            if (options.CloudStructured)
            {
                // structured output: JSON по схеме из плана; разбор и проверка — после ответа (через ту же разметку меток)
                // Ответ разбирается только целиком, поэтому оборванный ответ или 503 (перегрузка бесплатного Gemini) можно просто повторить.
                var json = new System.Text.StringBuilder();
                for (var attempt = 0; ; attempt++)
                {
                    json.Clear();
                    try
                    {
                        r.Llm = await cloud.ChatAsync(options.CloudModel, options.CloudReasoning,
                            narrative is null ? BlockPlanner.SystemPrompt(profile, json: true) : NarrativeCard.SystemPrompt(profile, narrative),
                            narrative is null ? CardJson.UserPrompt(obj.Name, options.City, plan, profile, picked) : NarrativeCard.UserPrompt(obj.Name, options.City, profile, picked),
                            maxOut + options.CloudReasoningBudget, options.Temperature,
                            piece => json.Append(piece), Now, options.LlmTimeoutSeconds, ct, narrative is null ? CardJson.ResponseFormat(plan) : NarrativeCard.ResponseFormat(narrative));
                    }
                    catch (ProviderException ex) when (ex.Code == "provider_unavailable" && attempt < options.CloudRetries)
                    {
                        log.LogWarning("fast-card: cloud {Kind}, повтор", ex.Code); r.LlmCalls++; await Task.Delay(2000 * (attempt + 1) * (attempt + 1), ct); continue;
                    }
                    if (r.Llm.DoneReason != "aborted" || attempt >= options.CloudRetries) break;
                    log.LogWarning("fast-card: облако оборвало ответ ({Error}), повтор", r.Llm.StreamError ?? "?"); r.LlmCalls++; await Task.Delay(2000 * (attempt + 1) * (attempt + 1), ct);
                }
                if (options.DebugRaw) r.Raw = json.ToString();
                try
                {
                    if (r.Llm.DoneReason == "stop" && narrative is null) parser.Feed(CardJson.ToMarkup(json.ToString(), plan));
                    else if (r.Llm.DoneReason == "stop") { narrated = NarrativeCard.ToMarkup(json.ToString(), narrative!, profile); parser.Feed(narrated.Value.Markup); }
                }
                catch (System.Text.Json.JsonException ex) { r.Warnings.Add("Модель вернула неразборчивый JSON — карточка не составлена."); log.LogWarning("fast-card: json {Error}", ex.Message); }
            }
            else r.Llm = await cloud.ChatAsync(options.CloudModel, options.CloudReasoning, BlockPlanner.SystemPrompt(profile),
                BlockPlanner.UserPrompt(obj.Name, options.City, plan, profile, picked), maxOut + options.CloudReasoningBudget, options.Temperature,
                parser.Feed, Now, options.LlmTimeoutSeconds, ct);
        }
        else r.Llm = await ollama.ChatAsync(options.Model, think, BlockPlanner.SystemPrompt(profile),
            BlockPlanner.UserPrompt(obj.Name, options.City, plan, profile, picked),
            // подробная карточка: больше фрагментов и текста — шире контекст и лимит ответа
            // Контекст один для всех профилей: смена num_ctx заставляет Ollama перезагрузить модель (~30 с на 6 ГБ),
            // а 16k ещё и вдвое замедляет вывод. «Подробно» укладывается в 8k за счёт объёма фрагментов (BlockPlanner.FragmentChars).
            options.NumCtx,
            maxOut, options.Temperature,
            parser.Feed, Now, options.LlmTimeoutSeconds, ct);
        parser.Complete();
        if (r.Llm.DoneReason == "length") r.Warnings.Add("Модель упёрлась в лимит длины — последние блоки могут отсутствовать.");
        if (r.Llm.DoneReason == "aborted") r.Warnings.Add(r.Llm.StreamError == "503" ? "Облачная модель перегружена (503) — карточка не составлена, повторите запрос позже." : "Облачная модель оборвала ответ — карточка неполная, повторите запрос.");
        r.Blocks = parser.Blocks; r.Removed = parser.Removed; r.Redirects = parser.Redirects;
        if (narrated is { } nar)
        {
            // роль и тема абзаца — по тегам модели после проверки; указатель — навигация без текста, проверяется по фрагменту
            r.Roles = nar.Paras.ToDictionary(x => x.Key, x => NarrativeCard.RoleOf(x, profile.Focus));
            r.ParaTopics = nar.Paras.ToDictionary(x => x.Key, x => x.Kind == "legend" ? "legends" : x.Topics.FirstOrDefault(profile.Focus.Contains) ?? x.Topics.FirstOrDefault() ?? "general");
            var nav = NarrativeCard.CheckItems(nar.Items, fragmentTexts);
            if (nav.Count > 0) r.Blocks.Add(new FastBlock { Key = "items", Kind = FastBlockKind.Items, Heading = "Где найти", Items = nav, Paragraphs = [] });
        }
        if (r.Summary.Length == 0)
        {
            r.Summary = string.Join(" ", parser.Blocks.Where(b => b.Kind == FastBlockKind.Summary).SelectMany(b => b.Paragraphs.SelectMany(p => p)).Select(e => e.Text));
            r.Dating = parser.Blocks.FirstOrDefault(b => b.Kind == FastBlockKind.Dating)?.Items.FirstOrDefault()?.Text ?? "";
        }
        if (parser.FirstShown is double fs) r.Timings["firstShown"] = fs;
        if (r.Llm.FirstTokenAt is double ft) r.Timings["firstToken"] = ft;
        r.Timings["done"] = Now();
        log.LogInformation("fast-card: {Blocks} блоков, вырезано {Removed}, {Seconds} с, Tavily {Credits} кр.", r.Blocks.Count, r.Removed.Count, r.Timings["done"], r.TavilyCredits);
        if (options.CacheHours > 0 && r.Blocks.Count > 0 && r.Llm.DoneReason != "aborted") cache.Set(cacheKey, r, TimeSpan.FromHours(options.CacheHours));
        return r;
    }

    /// <summary>Запросы в поиск от облачной модели; любая ошибка — null (сервис возьмёт запросы кода).</summary>
    async Task<List<string>?> WriteQueries(string shortName, FastProfile profile, Regex ours, FastCardResult r, CancellationToken ct)
    {
        var json = new System.Text.StringBuilder();
        try
        {
            var stats = await cloud.ChatAsync(options.CloudModel, options.CloudReasoning, SearchQueries.System, SearchQueries.User(shortName, options.City, profile),
                600, 0.2, piece => json.Append(piece), () => 0, 30, ct, SearchQueries.ResponseFormat());
            r.LlmCalls++;
            return stats.DoneReason == "stop" ? SearchQueries.Parse(json.ToString(), shortName, options.City, ours) : null;
        }
        catch (ProviderException ex) { log.LogWarning("fast-card: queries {Kind}", ex.Code); return null; }
    }

    /// <summary>Сводка, датировка и фрагменты из сохранённого ответа API (поле fast или корень).</summary>
    static (string Summary, string Dating, List<FastFragment> Fragments) LoadReplay(string path)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidOperationException("пустой файл replay");
        var fast = root["fast"] ?? root;
        var frags = System.Text.Json.JsonSerializer.Deserialize<List<FastFragment>>(fast["fragments"], new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) ?? [];
        return ((string?)fast["summary"] ?? "", (string?)fast["dating"] ?? "", frags);
    }

    async Task<TavilyResult<List<TavilyHit>>?> SafeSearch(string q, CancellationToken ct)
    {
        try { return await tavily.SearchAsync(q, 6, ct); }
        catch (ProviderException ex) { log.LogWarning("fast-card: search {Kind}", ex.Code); return null; }
    }

    /// <summary>Адреса для extract: лучший из каждого запроса (обзор, интересы), затем по рангу; один блог максимум, без зеркал Википедии.</summary>
    public static List<TavilyHit> PickForExtract(IReadOnlyList<TavilyHit> hits, IReadOnlyList<string> queries, Regex ours, int max)
    {
        var seen = new HashSet<string>();
        var ranked = new List<(double Rank, TavilyHit Hit)>();
        foreach (var h in hits)
        {
            var u = FragmentSelector.NormalizeUrl(h.Url);
            if (!seen.Add(u) || u.Contains("wikipedia.org") || FragmentSelector.Mirrors.Any(u.Contains)) continue;
            var rel = ours.IsMatch((h.Title + " " + h.Content).ToLowerInvariant()) ? 0.3 : -0.6;
            ranked.Add((h.Score + FragmentSelector.TierBonus(h.Url) + rel, h));
        }
        ranked = ranked.OrderByDescending(x => x.Rank).ToList();
        var top = new List<TavilyHit>();
        bool Fits(TavilyHit h) => top.All(t => FragmentSelector.Host(t.Url) != FragmentSelector.Host(h.Url))
                                  && !(FragmentSelector.TierBonus(h.Url) < 0 && top.Any(t => FragmentSelector.TierBonus(t.Url) < 0));
        foreach (var q in queries)
        {
            var best = ranked.FirstOrDefault(x => x.Hit.Query == q && x.Rank > 0.3 && Fits(x.Hit));
            if (best.Hit is not null && top.Count < max) top.Add(best.Hit);
        }
        foreach (var (_, h) in ranked)
        {
            if (top.Count >= max) break;
            if (!top.Contains(h) && Fits(h)) top.Add(h);
        }
        return top;
    }

    static FastCardResult Clone(FastCardResult c) => new()
    {
        Object = c.Object, Summary = c.Summary, Dating = c.Dating, Blocks = c.Blocks, Fragments = c.Fragments, Queries = c.Queries,
        Removed = c.Removed, Redirects = c.Redirects, Rejected = c.Rejected, Warnings = [.. c.Warnings], Timings = new(c.Timings),
        LlmCalls = 0, TavilyCredits = 0, Llm = c.Llm, FromCache = true, Focus = c.Focus, Coverage = c.Coverage, Model = c.Model,
    };
}
