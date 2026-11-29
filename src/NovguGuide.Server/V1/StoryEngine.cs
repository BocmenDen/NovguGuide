using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services.Story;

namespace NovguGuide.Server.V1;

/// <summary>
/// Настройки рассказа (раздел Guide:Story). Ключи — из переменных окружения (на сервере — /etc/orbit/&lt;сервис&gt;.env)
/// или, для запуска на ПК, из secrets.json по пути <see cref="SecretsFile"/>. Значения ключей нигде не печатаются.
/// </summary>
public sealed class StoryServerOptions
{
    /// <summary>OpenAI-совместимый адрес модели рассказа (по умолчанию — облако Ollama).</summary>
    public string BaseUrl { get; set; } = "https://ollama.com/v1";
    public string Model { get; set; } = "gemma4:31b";
    public string FastModel { get; set; } = "gemma4:31b";
    /// <summary>reasoning_effort; у Ollama — пусто.</summary>
    public string Reasoning { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string TavilyApiKey { get; set; } = "";
    /// <summary>JSON с ключами ollama_api_key и tavily_api_key (только для запуска на ПК; файл не копируется).</summary>
    public string? SecretsFile { get; set; }
    public string CacheDir { get; set; } = "cache/story";
    /// <summary>Пауза между запусками вызовов модели в процессе (Ollama — 0.5 с; бесплатный Gemini — 6.5 с).</summary>
    public double MinIntervalSeconds { get; set; } = 0.5;
    /// <summary>Город по умолчанию: источники и проверки режима работы ищутся в нём.</summary>
    public string City { get; set; } = "Великий Новгород";
    /// <summary>Одновременных рассказов на процесс (остальные ждут).</summary>
    public int MaxConcurrent { get; set; } = 2;
    /// <summary>Потолок времени запроса /story, с (дольше общего RequestTimeoutSeconds: рассказ — несколько вызовов модели).</summary>
    public int TimeoutSeconds { get; set; } = 600;
    /// <summary>Шаг пульса progress, пока модель пишет рассказ, с.</summary>
    public double PulseSeconds { get; set; } = 6;
    /// <summary>Сколько ждать сути и обложки из Википедии перед событием object, с.</summary>
    public double QuickSeconds { get; set; } = 4;
    /// <summary>Пауза между запросами к Wikimedia на этапе фото, с.</summary>
    public double WikimediaIntervalSeconds { get; set; } = 0.5;
    /// <summary>Лимиты этапа фото: поиск и проверка, с.</summary>
    public double PhotoSearchSeconds { get; set; } = 25;
    public double PhotoVerifySeconds { get; set; } = 20;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(BaseUrl);

    /// <summary>Подхватить ключи из файла, если в конфигурации их нет.</summary>
    public StoryServerOptions LoadSecrets(string contentRoot)
    {
        if (string.IsNullOrWhiteSpace(SecretsFile)) return this;
        var path = Path.IsPathRooted(SecretsFile) ? SecretsFile : Path.GetFullPath(Path.Combine(contentRoot, SecretsFile));
        if (!File.Exists(path)) return this;
        var s = JsonNode.Parse(File.ReadAllText(path));
        if (string.IsNullOrWhiteSpace(ApiKey)) ApiKey = (string?)s?["ollama_api_key"] ?? "";
        if (string.IsNullOrWhiteSpace(TavilyApiKey)) TavilyApiKey = (string?)s?["tavily_api_key"] ?? "";
        return this;
    }
}

/// <summary>
/// Строка потока NDJSON: <c>{ "type": type, ...fields }</c>. Порядок: progress… → object → (progress | block)… → map → done.
/// Вызовы могут идти из разных задач — запись в ответ сериализует вызывающий.
/// </summary>
public delegate Task StoryEmit(string type, IReadOnlyDictionary<string, object?> fields);

/// <summary>Один запуск конвейера рассказа (шов для тестов: подменяет StoryService без сети).</summary>
public sealed record StoryBuildCall(StoryObject Object, StoryProfile Profile, Func<string, Task>? OnStage, Func<StoryResult, Task>? OnChecked, Func<StoryResult, Task>? OnBlocks, CancellationToken Ct);

/// <summary>Этапы генерации для события progress: доля и подпись на языке профиля.</summary>
public static class StoryProgress
{
    public static readonly string[] Stages = ["search", "read", "write", "check", "photos", "map"];

    /// <summary>Доля к началу этапа; write растёт сам (пульс) до <see cref="WriteMax"/>.</summary>
    public static int Percent(string stage) => stage switch
    {
        "search" => 5, "read" => 20, "write" => 30, "check" => 65, "photos" => 75, "map" => 88, _ => 0,
    };

    public const int WriteMax = 60;

    /// <summary>
    /// До какой доли этап растёт сам (пульс), пока идёт: поиск и чтение источников, модель, проверка и фото бывают долгими —
    /// экран не должен стоять на одной цифре. Следующий этап всегда начинается выше потолка предыдущего.
    /// </summary>
    public static int Cap(string stage) => stage switch
    {
        "search" => 17, "read" => 28, "write" => WriteMax, "check" => 73, "photos" => 86, _ => 0,
    };

    /// <summary>Шаг пульса: у модели — 3 пункта, у остальных этапов — 1 (они короче).</summary>
    public static int Step(string stage) => stage == "write" ? 3 : 1;

    public static string Text(string stage, string language) => (stage, language == "en") switch
    {
        ("search", false) => "Ищу источники", ("search", true) => "Searching for sources",
        ("read", false) => "Читаю источники", ("read", true) => "Reading the sources",
        ("write", false) => "Пишу рассказ", ("write", true) => "Writing the story",
        ("check", false) => "Проверяю факты", ("check", true) => "Checking the facts",
        ("photos", false) => "Подбираю фото", ("photos", true) => "Picking photos",
        ("map", false) => "Ищу, куда пойти дальше", ("map", true) => "Finding where to go next",
        _ => stage,
    };
}

/// <summary>
/// POST /story: объект по ID из каталога (OSM) или Wikidata → готовый пайплайн рассказа по блокам (StoryService, вариант blocks,
/// с картой «Куда дальше») → схема v1. Для language=en — тот же рассказ, переведённый моделью в конце (проверки идут по русскому тексту).
/// </summary>
public sealed class StoryEngine
{
    readonly StoryServerOptions o;
    readonly IObjectCatalog catalog;
    readonly HttpClient http;
    readonly GuideOptions guide;
    readonly ILogger<StoryEngine> log;
    readonly SemaphoreSlim gate;
    readonly Lazy<StoryService> service;
    readonly StoryOptions storyOptions;
    readonly Func<StoryBuildCall, Task<StoryResult>>? builder;
    readonly PlaceDescriber? describer;
    readonly PlacePhotos? photos;

    public StoryEngine(StoryServerOptions options, GuideOptions storyGuide, IObjectCatalog catalog, ILogger<StoryEngine> log,
        Func<StoryBuildCall, Task<StoryResult>>? builder = null, PlaceDescriber? describer = null, PlacePhotos? photos = null)
    {
        this.builder = builder; this.describer = describer; this.photos = photos;
        o = options; this.catalog = catalog; this.log = log; guide = storyGuide;
        gate = new SemaphoreSlim(Math.Max(1, o.MaxConcurrent));
        // источники и фото (Tavily, Wikimedia, PastVu) — через прокси, если он задан; модель — напрямую (её хост в список не входит)
        http = NovguGuide.Guide.Providers.OutboundProxy.Client(guide.Proxy, TimeSpan.FromSeconds(180));
        http.DefaultRequestHeaders.UserAgent.ParseAdd(guide.UserAgent);
        storyOptions = new StoryOptions
        {
            GeminiApiKey = o.ApiKey, TavilyApiKey = o.TavilyApiKey, BaseUrl = o.BaseUrl, Model = o.Model, FastModel = o.FastModel,
            NarratorReasoning = o.Reasoning, QueryReasoning = o.Reasoning, KnowledgeReasoning = o.Reasoning,
            CacheDir = o.CacheDir, Routes = true,
        };
        StoryLlm.MinIntervalSeconds = o.MinIntervalSeconds;
        StoryEnrichment.WikimediaIntervalSeconds = o.WikimediaIntervalSeconds;
        StoryEnrichment.PhotoSearchSeconds = o.PhotoSearchSeconds;
        StoryEnrichment.PhotoVerifySeconds = o.PhotoVerifySeconds;
        service = new(() => new StoryService(http, guide, storyOptions));
    }

    public bool IsConfigured => o.IsConfigured;
    public bool SearchConfigured => !string.IsNullOrWhiteSpace(o.TavilyApiKey);

    public async Task<StoryV1> BuildAsync(StoryRequestV1 req, StoryEmit? emit, CancellationToken ct)
    {
        var profile = Profile.From(req.Profile);
        var id = req.ObjectId?.Trim() ?? "";
        if (id.Length == 0) throw new GuideValidationException("Нужен objectId.", new Dictionary<string, string[]> { ["objectId"] = ["Обязательное поле."] });
        if (!o.IsConfigured) throw ProviderException.NotConfigured("story-llm", "Модель рассказа не настроена (Guide:Story:ApiKey).");
        // ход генерации: доля только растёт; пока этап идёт — пульс до его потолка (StoryProgress.Cap)
        var lastPercent = -1;
        string? stageNow = null;
        CancellationTokenSource? pulse = null;
        using var progressGate = new SemaphoreSlim(1, 1);   // пульс и этапы пишут из разных потоков: доля строго растёт
        async Task Progress(string stage, int percent)
        {
            if (emit is null) return;
            await progressGate.WaitAsync(CancellationToken.None);
            try
            {
                if (percent <= lastPercent) return;
                lastPercent = percent;
                await emit("progress", new Dictionary<string, object?> { ["stage"] = stage, ["percent"] = percent, ["text"] = StoryProgress.Text(stage, profile.Language) });
            }
            finally { progressGate.Release(); }
        }
        async Task Stage(string stage)
        {
            stageNow = stage;
            pulse?.Cancel();
            await Progress(stage, StoryProgress.Percent(stage));
            var cap = StoryProgress.Cap(stage);
            if (cap <= StoryProgress.Percent(stage) || emit is null) return;
            pulse = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = pulse.Token;
            var step = StoryProgress.Step(stage);
            // модель — раз в PulseSeconds по 3 пункта, короткие этапы — вдвое чаще по 1
            var every = TimeSpan.FromSeconds(stage == "write" ? o.PulseSeconds : o.PulseSeconds / 2);
            _ = Task.Run(async () =>
            {
                try
                {
                    for (var p = StoryProgress.Percent(stage) + step; p <= cap && !token.IsCancellationRequested; p += step)
                    {
                        await Task.Delay(every, token);
                        if (stageNow == stage) await Progress(stage, p);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
            }, CancellationToken.None);
        }

        await Progress("search", 2);
        var obj = await ResolveAsync(id, ct);
        var translator = profile.Language == "en" ? new StoryTranslator(new StoryLlm(http, storyOptions), o.FastModel, o.Reasoning) : null;
        // суть и обложка без модели (Википедия/Wikidata, ≤ QuickSeconds) — экран показывает их почти сразу
        var qid = obj.Id.StartsWith("wd:") ? obj.Id[3..] : null;
        var quick = describer is null ? (Essence: (string?)null, Cover: (PhotoV1?)null)
            : await describer.QuickAsync(qid, obj.WikipediaTitle, profile.Language, o.QuickSeconds, ct);
        if (emit is not null)
        {
            // что за объект — сразу после первого progress (шапка уточнится в done)
            var head = new StoryObjectV1 { Id = id, Name = obj.Name, Type = StoryPrompts.TypeName(obj.Type), Address = obj.Hint, Lat = obj.Location?.Latitude, Lon = obj.Location?.Longitude };
            if (translator is not null) await translator.ObjectAsync(head, ct);
            await emit("object", new Dictionary<string, object?> { ["object"] = head, ["essence"] = quick.Essence, ["cover"] = quick.Cover });
        }
        var seenObjects = (req.Seen?.ObjectIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(InputLimits.MaxViewedObjects).ToHashSet();
        // блоки уходят дважды: текст после проверки (без фото) и тот же id с фото — если что-то добавилось
        var sent = new Dictionary<string, string>();
        async Task SendBlocks(StoryResult partial, CancellationToken token)
        {
            var blocks = partial.Steps.Select(s => V1Map.Block(s, profile)).ToList();
            if (translator is not null) await translator.BlocksAsync(blocks, token);
            foreach (var b in blocks)
            {
                var json = System.Text.Json.JsonSerializer.Serialize(b, GuideJson.Options);
                if (sent.TryGetValue(b.Id, out var was) && was == json) continue;
                sent[b.Id] = json;
                await emit!("block", new Dictionary<string, object?> { ["block"] = b });
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, o.TimeoutSeconds)));
        await gate.WaitAsync(timeout.Token);
        try
        {
            var sw = Stopwatch.StartNew();
            Func<StoryResult, Task>? onBlocks = emit is null ? null : partial => SendBlocks(partial, timeout.Token);
            Func<string, Task>? onStage = emit is null ? null : Stage;
            StoryResult r;
            var storyProfile = profile.ToStory(req.Seen?.FactIds);
            try
            {
                r = builder is not null
                    ? await builder(new StoryBuildCall(obj, storyProfile, onStage, onBlocks, onBlocks, timeout.Token))
                    : await service.Value.BuildAsync(obj, storyProfile, "blocks", "api", timeout.Token, onBlocks: onBlocks, onStage: onStage, onChecked: onBlocks);
            }
            finally { pulse?.Cancel(); stageNow = null; }
            // в лог — только служебное и без координат/фото: время, число блоков, служебные предупреждения
            log.LogInformation("Story {ObjectId}: {Blocks} blocks, {Seconds:F1} s, llm calls {Calls}", id, r.Steps.Count, sw.Elapsed.TotalSeconds, r.LlmCalls);
            foreach (var w in r.Warnings.Where(V1Map.IsInternal)) log.LogInformation("Story {ObjectId} note: {Warning}", id, Regex.Replace(w, @"-?\d{1,3}\.\d{3,}", "…"));
            if (r.Steps.Count == 0 && r.Warnings.Any(w => w.StartsWith("Рассказчик недоступен")))
                throw ProviderException.Unavailable("story-llm", "Модель рассказа сейчас недоступна. Повторите позже.");
            // источников нет вовсе — не пустой ответ, а минимальная справка из известного наверняка («известно немного») и карта рядом
            if (r.Steps.Count == 0 && r.Warnings.Any(w => w.StartsWith("Не нашлось источников", StringComparison.Ordinal)))
            {
                var little = await SparseStory.BuildAsync(catalog, photos, id, obj, profile.Language, quick.Essence, quick.Cover, seenObjects, timeout.Token);
                if (emit is not null)
                {
                    await emit("block", new Dictionary<string, object?> { ["block"] = little.Blocks[0] });
                    if (little.Map is not null) await emit("map", new Dictionary<string, object?> { ["map"] = little.Map });
                    await emit("done", new Dictionary<string, object?> { ["story"] = little });
                }
                return little;
            }
            var story = V1Map.Story(r, obj, id, profile.Language, profile, seenObjects);
            // модель не дала сути / обложки не нашлось — то, что уже показали в object
            if (story.Essence is null && quick.Essence is not null) story.Essence = quick.Essence;
            if (story.Cover is null && quick.Cover is not null) story.Cover = quick.Cover;
            // фото точкам «Куда дальше» — тем же путём, что в ленте «рядом» (не дольше нескольких секунд)
            if (photos is not null && story.Map is { } m)
                await photos.FillPlacesAsync(m.Points.Select(p => p.Place), catalog, V1Endpoints.PhotoWaitSeconds, timeout.Token);
            if (translator is not null) await translator.StoryAsync(story, timeout.Token);
            if (emit is not null)
            {
                if (story.Map is not null) await emit("map", new Dictionary<string, object?> { ["map"] = story.Map });
                await emit("done", new Dictionary<string, object?> { ["story"] = story });
            }
            return story;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GuideException(504, "timeout", $"Рассказ не уложился в {o.TimeoutSeconds} с.");
        }
        finally { gate.Release(); }
    }

    /// <summary>ID → объект рассказа. osm:… — из каталога (с тегами wikidata/wikipedia), wd:Q… — из Wikidata. Неизвестный — 404.</summary>
    public async Task<StoryObject> ResolveAsync(string id, CancellationToken ct)
    {
        // demo:… — записи каталога режима mock (в реальном каталоге их нет → 404)
        if (Regex.IsMatch(id, @"^(osm:(node|way|relation)/\d{1,15}|demo:[a-z0-9-]{1,40})$"))
        {
            var item = await catalog.FindAsync(id, ct) ?? throw NotFound();
            var x = item.Object;
            var wd = x.SourceRefs.FirstOrDefault(r => Regex.IsMatch(r, @"^wikidata:Q\d+$"))?["wikidata:".Length..];
            var wp = x.SourceRefs.FirstOrDefault(r => r.StartsWith("wikipedia:ru:"))?["wikipedia:ru:".Length..];
            return new StoryObject
            {
                // элемент Wikidata даёт шапку (дата, охрана), обложку и категорию Commons; наружу уходит запрошенный ID
                Id = wd is not null ? "wd:" + wd : id, Name = x.Name, Aliases = [.. x.Aliases], Type = TypeOf(x.Categories, x.Name),
                City = o.City, WikipediaTitle = wp, Location = x.Location, Hint = x.Address,
            };
        }
        var m = Regex.Match(id, @"^wd:(Q\d{1,12})$");
        if (!m.Success) throw NotFound();
        var qid = m.Groups[1].Value;
        JsonNode? root;
        using (var wt = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wt.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, guide.Sources.TimeoutSeconds)));
            try
            {
                using var resp = await http.GetAsync($"https://www.wikidata.org/w/api.php?action=wbgetentities&ids={qid}&props=labels|aliases|descriptions|sitelinks|claims&sitefilter=ruwiki&languages=ru&format=json", wt.Token);
                if (!resp.IsSuccessStatusCode) throw ProviderException.Unavailable("wikidata", $"Wikidata ответила {(int)resp.StatusCode}.");
                root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(wt.Token));
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw ProviderException.Unavailable("wikidata", "Wikidata недоступна.", ex);
            }
        }
        var e = root?["entities"]?[qid];
        var name = e?["labels"]?["ru"]?["value"]?.GetValue<string>();
        if (e is null || e["missing"] is not null || string.IsNullOrWhiteSpace(name)) throw NotFound();
        var desc = e["descriptions"]?["ru"]?["value"]?.GetValue<string>() ?? "";
        var coord = e["claims"]?["P625"]?[0]?["mainsnak"]?["datavalue"]?["value"];
        return new StoryObject
        {
            Id = id, Name = name,
            Aliases = (e["aliases"]?["ru"] as JsonArray ?? []).Select(a => a?["value"]?.GetValue<string>()).OfType<string>().Take(5).ToList(),
            Type = TypeOf([], name + " " + desc), City = o.City,
            WikipediaTitle = e["sitelinks"]?["ruwiki"]?["title"]?.GetValue<string>(),
            Location = coord is null ? null : new GeoPoint(coord["latitude"]!.GetValue<double>(), coord["longitude"]!.GetValue<double>()),
        };
    }

    static GuideException NotFound() => new(404, "object_not_found", "Объект не найден.");

    /// <summary>Тип объекта для базового минимума: по общим словам названия/описания, затем по категории каталога.</summary>
    public static StoryObjectType TypeOf(IReadOnlyList<ObjectCategory> categories, string text)
    {
        var t = text.ToLowerInvariant();
        if (Regex.IsMatch(t, "монастыр|лавра|пустынь")) return StoryObjectType.Monastery;
        if (Regex.IsMatch(t, "кремл|крепост|детинец|острог")) return StoryObjectType.Fortress;
        if (Regex.IsMatch(t, "собор|церк|храм|часовн|колокольн")) return StoryObjectType.Church;
        if (Regex.IsMatch(t, "музей|галере")) return StoryObjectType.Museum;
        if (Regex.IsMatch(t, "памятник|монумент|обелиск|бюст|стела|мемориал")) return StoryObjectType.Monument;
        if (Regex.IsMatch(t, "городищ|раскоп|курган|археолог")) return StoryObjectType.Archaeology;
        return categories.FirstOrDefault(c => c != ObjectCategory.Other) switch
        {
            ObjectCategory.Temple => StoryObjectType.Church,
            ObjectCategory.Museum => StoryObjectType.Museum,
            ObjectCategory.Monument => StoryObjectType.Monument,
            ObjectCategory.Archaeology => StoryObjectType.Archaeology,
            ObjectCategory.HistoricBuilding or ObjectCategory.Architecture => StoryObjectType.Civil,
            _ => StoryObjectType.Minor,
        };
    }
}
