using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Services.Fast;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services.Story;

/// <summary>
/// Эндпоинт «рассказ» (10-PIPELINE §2): источники (кэш по ID) → рассказчик (+ извлечение знаний параллельно, если знаний нет — схема А;
/// последовательно — схема Б-замер) → проверки кодом → обогащение. Возвращает результат целиком; поток — после приёмки.
/// </summary>
public sealed class StoryService(HttpClient http, GuideOptions guide, StoryOptions options)
{
    readonly StoryLlm llm = new(http, options);
    public StorySources Sources { get; } = new(http, guide, options, new StoryLlm(http, options));
    readonly StoryEnrichment enrichment = new(http, guide, options.CacheDir);
    readonly StoryRoutes routes = new(http, guide, options.CacheDir);

    /// <param name="variant">steps — план сюжетных шагов; paragraphs — абзацы без плана (контроль).</param>
    /// <param name="parallelKnowledge">Схема А: извлечение знаний параллельно с рассказчиком (только если знаний ещё нет).</param>
    public async Task<StoryResult> BuildAsync(StoryObject obj, StoryProfile p, string variant, string profileName, CancellationToken ct,
        bool parallelKnowledge = true, bool enrich = true, IReadOnlyList<StoryFragment>? fixedFragments = null,
        Func<StoryResult, Task>? onBlocks = null, Func<string, Task>? onStage = null, Func<StoryResult, Task>? onChecked = null)
    {
        // onStage: search · read · write · check · photos · map — для событий progress потока сервера
        var sw = Stopwatch.StartNew();
        double Now() => Math.Round(sw.Elapsed.TotalSeconds, 2);
        p.Style = StoryPrompts.NormStyle(p.Style);
        var r = new StoryResult { ObjectId = obj.Id, ObjectName = obj.Name, Variant = variant, ProfileName = profileName, Profile = p, Model = options.Model };

        // 1. источники
        if (onStage is not null) await onStage("search");
        List<StoryFragment> fragments;
        ObjectSourceCache? cache = null;
        if (fixedFragments is not null) { fragments = [.. fixedFragments]; r.SourcesFromCache = true; }
        else
        {
            cache = await Sources.EnsureAsync(obj, p, Now, r, ct);
            fragments = StorySources.SelectFragments(obj, cache, p, options);
        }
        r.Fragments = fragments;
        r.Timings["sources"] = Now();
        if (onStage is not null && fragments.Count > 0) await onStage("read");
        if (fragments.Count == 0) { r.Warnings.Add("Не нашлось источников об объекте — рассказ не составлен."); return r; }

        // 2. знания: из кэша, если покрывают фрагменты рассказа; иначе — извлечь (параллельно или до рассказа)
        var knowledge = Sources.LoadKnowledge(obj.Id);
        var stale = knowledge is null || fragments.Any(f => !knowledge.SourceUrls.Contains(f.Url));
        r.KnowledgeFromCache = !stale;
        Task<ObjectKnowledge?> kTask = Task.FromResult(knowledge);
        if (stale)
        {
            var kFragments = cache is null ? fragments
                : StorySources.SelectFragments(obj, cache, new StoryProfile { Depth = "detailed", Interests = cache.CoveredInterests.Where(i => i != "").Take(4).ToList() }, options);
            // фрагменты рассказа обязательно входят в материал знаний (иначе проверка не найдёт их предметы)
            foreach (var f in fragments.Where(f => kFragments.All(x => x.Url != f.Url))) kFragments.Add(f with { N = kFragments.Count + 1 });
            kTask = Extract(obj, kFragments, Now, r, ct);
            if (!parallelKnowledge) { await kTask; r.Timings["knowledge"] = Now(); }
        }
        var warmKnowledge = parallelKnowledge && stale ? null : await kTask;

        // 3. рассказчик (knownWarnings — только если знания уже есть)
        var warnings = Warnings(warmKnowledge, fragments);
        var seen = warmKnowledge?.Facts.Where(f => p.SeenFactIds.Contains(f.Id)).Select(f => f.Text).ToList() ?? [];
        var user = StoryPrompts.NarratorUser(obj, p, fragments, warnings, seen, Known(warmKnowledge, fragments, p));
        var listKey = variant == "steps" || StoryPrompts.IsFlow(variant) ? "steps" : "paragraphs";
        if (variant == "flowx") user = StoryPrompts.ExtrasText(p) + "\n\n" + user;
        if (variant == "blocks")
        {
            // код выбирает блоки по профилю и материалу; о пустом интересе сообщает заметка в конце, а не модель
            r.BlockPlan = StoryBlocks.Build(p, fragments, warmKnowledge ?? Sources.LoadKnowledge(obj.Id), obj.Type);
            user = user.Replace("Если по интересу во фрагментах почти ничего нет, честно скажи об этом одной фразой в первом шаге и проведи сбалансированный рассказ, ничего не выдумывая.",
                "Если по интересу во фрагментах почти ничего нет, проведи сбалансированный рассказ, ничего не выдумывая.");
            user = StoryPrompts.ExtrasText(p) + "\n" + StoryBlocks.PromptText(r.BlockPlan, p) + "\n" + user;
        }
        var firstText = new Regex($"\"{listKey}\"\\s*:\\s*\\[\\s*\\{{[^{{}}]*?\"text\"\\s*:\\s*\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.Singleline);
        var narratorStarted = Now();
        if (onStage is not null) await onStage("write");
        LlmCall call;
        try
        {
            call = await llm.JsonAsync(options.Model, options.NarratorReasoning, StoryPrompts.NarratorSystem(variant), user, StoryPrompts.NarratorSchema(variant), "story",
                p.Depth == "detailed" ? 12000 : 9000, options.Temperature, Now, ct, mark: s => firstText.IsMatch(s));
        }
        catch (ProviderException ex)
        {
            r.Warnings.Add($"Рассказчик недоступен: {ex.Code}.");
            r.Timings["done"] = Now();
            return r;
        }
        r.LlmCalls += call.Attempts;
        r.Raw = call.Text;
        r.Timings["narratorStart"] = narratorStarted;
        if (call.Stats.FirstTokenAt is double ft) r.Timings["firstToken"] = ft;
        if (call.MarkAt is double fs) r.Timings["firstStep"] = fs;
        r.Timings["text"] = Now();
        r.Timings["narratorSeconds"] = call.Seconds;
        if (call.Stats.DoneReason != "stop") r.Warnings.Add($"Рассказчик завершился: {call.Stats.DoneReason}.");
        try { r.Steps = Parse(call.Text, variant); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { r.Warnings.Add($"Рассказчик вернул JSON не по схеме: {ex.Message}"); }
        if (variant is "flowx" or "blocks") StoryExtras.Validate(r.Steps, fragments, p.Style, r.Warnings);
        if (variant == "blocks")
        {
            ApplyBlocks(r, fragments);
            try { r.Essence = Tolerant(CardJson.StripFence(call.Text))?["essence"] is JsonValue ev && ev.TryGetValue<string>(out var es) && es.Trim().Length > 0 ? es.Trim() : null; }
            catch (JsonException) { }
        }
        r.Words = Words(r.Steps);
        if (onStage is not null) await onStage("check");

        // 4. знания для проверки (схема А: ждём параллельный вызов)
        knowledge = await kTask;
        r.Timings["knowledgeReady"] = Now();

        // 5. проверки кодом
        r.Issues = StoryChecks.Run(r.Steps, fragments, knowledge is null ? null : Renumber(knowledge, fragments), obj, p.Style);
        r.Timings["checked"] = Now();

        // 5а. редактор: минимальная правка отмеченных предложений одним вызовом, затем повторная проверка
        if (await Repair(r, fragments, Now, ct) > 0)
        {
            var fixedIssues = r.Issues.Where(i => i.FixedTo is not null).ToList();
            r.Issues = StoryChecks.Run(r.Steps, fragments, knowledge is null ? null : Renumber(knowledge, fragments), obj, p.Style);
            r.Repairs = fixedIssues.Select(i => new StoryRepair { StepId = i.StepId, Kind = i.Kind, Before = i.Original, After = i.FixedTo ?? "" }).ToList();
            r.Words = Words(r.Steps);
            r.Timings["repaired"] = Now();
        }

        // текст блоков окончательный (проверен и поправлен) — поток сервера отдаёт его, не дожидаясь фото
        if (onChecked is not null && r.Steps.Count > 0) await onChecked(r);

        // 6. обогащение
        if (enrich)
        {
            if (onStage is not null) await onStage("photos");
            var routesTask = options.Routes ? routes.BuildAsync(obj, p, ct) : Task.FromResult(new List<StoryRoute>());
            // шапка (тип, дата, статус охраны, адрес) — из Wikidata и знаний, параллельно с обогащением
            var headerTask = variant == "blocks" ? routes.HeaderAsync(obj, knowledge, ct) : Task.FromResult<StoryHeader>(null!);
            await enrichment.RunAsync(obj, r, knowledge, p.SeenFactIds, ct);
            if (variant is "flowx" or "blocks") StoryExtras.ThenNow(r);
            r.Timings["enriched"] = Now();
            // поток сервера: блоки готовы (проверены, с фото) — отдать, пока строится карта «Куда дальше»
            if (onBlocks is not null) await onBlocks(r);
            if (options.Routes)
            {
                if (onStage is not null) await onStage("map");
                try { r.Routes = await routesTask; await Task.WhenAll(VoiceRoutes(r, p, Now, ct), WebHours(r, obj, ct)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { r.Warnings.Add("Маршруты не построены: " + ex.Message); }
                r.Timings["routes"] = Now();
            }
            if (variant == "blocks")
            {
                try { r.Header = await headerTask; } catch (Exception ex) when (ex is not OperationCanceledException) { r.Warnings.Add("Шапка: " + ex.Message); }
                r.Header ??= new StoryHeader { Title = obj.Name, Type = StoryPrompts.TypeName(obj.Type) };
                r.Nearby = StoryRoutes.Nearby(r.Routes, r.Header.Lat, r.Header.Lon);
            }
        }
        r.Timings["done"] = Now();
        return r;
    }

    static int Words(IEnumerable<StoryStep> steps) => steps.Sum(s => FastText.WordCount(StoryChecks.StripCites(s.Text))
        + (s.Items ?? []).Sum(i => FastText.WordCount(StoryChecks.StripCites($"{i.Title} {i.Text} {i.Value} {i.Answer}"))));

    /// <summary>Блоки после разбора: метки и формы из плана кода, проверка элементов, «Найди сам» — последним, заметка о пустых интересах.</summary>
    static void ApplyBlocks(StoryResult r, IReadOnlyList<StoryFragment> fragments)
    {
        var plan = r.BlockPlan!;
        foreach (var st in r.Steps)
        {
            var spec = plan.Blocks.FirstOrDefault(b => b.Id == st.Block)
                       ?? plan.Blocks.FirstOrDefault(b => st.Title is { Length: > 0 } t && string.Equals(t.Trim(), b.Title, StringComparison.OrdinalIgnoreCase));
            if (spec is null) { st.Block = null; st.Items = null; continue; }
            st.Block = spec.Id; st.Form = spec.Form; st.ForWhom = spec.ForWhom;
            if (spec.Form == "text") st.Items = null;
        }
        // повтор блока — оставить первый
        foreach (var dup in r.Steps.Where(s => s.Block is not null).GroupBy(s => s.Block).SelectMany(g => g.Skip(1)).ToList()) { dup.Block = null; dup.Form = null; dup.ForWhom = null; dup.Items = null; }
        StoryBlocks.Validate(r.Steps, fragments, r.Warnings);
        // блок-список без элементов и почти без текста — убрать
        // обязательный блок без элементов, но с текстом, остаётся текстовым блоком (макет: История и Архитектура есть всегда, если есть материал)
        foreach (var s in r.Steps.Where(s => s.Block is not null && s.Form != "text" && (s.Items?.Count ?? 0) == 0
                     && plan.Blocks.Any(b => b.Id == s.Block && b.Mandatory) && FastText.WordCount(StoryChecks.StripCites(s.Text)) >= 12))
            s.Form = "text";
        r.Steps.RemoveAll(s => s.Block is not null && s.Form != "text" && (s.Items?.Count ?? 0) == 0 && FastText.WordCount(StoryChecks.StripCites(s.Text)) < 25);
        foreach (var last in plan.Blocks.Where(b => b.Last))
            if (r.Steps.FirstOrDefault(s => s.Block == last.Id) is { } ls && r.Steps[^1] != ls) { r.Steps.Remove(ls); r.Steps.Add(ls); }
        for (var i = 0; i < r.Steps.Count; i++) r.Steps[i].Id = $"s{i + 1}";
        var missing = plan.Blocks.Where(b => r.Steps.All(s => s.Block != b.Id)).Select(b => b.Title).ToList();
        if (missing.Count > 0) r.Warnings.Add("Блоки из плана не появились в рассказе: " + string.Join(", ", missing) + ".");
        r.Note = StoryBlocks.MissingNote(plan, r.Profile.Style);
    }

    static readonly HashSet<string> Repairable = ["relation", "invented_location", "legend_as_fact", "lost_as_existing", "bad_ref", "wrong_ref", "cliche", "moves_visitor"];

    /// <summary>Правит отмеченные предложения (выдуманное место, предание как факт, утраченное как существующее, ссылки). Возвращает число правок.</summary>
    async Task<int> Repair(StoryResult r, IReadOnlyList<StoryFragment> fragments, Func<double> clock, CancellationToken ct)
    {
        // неподтверждённое тоже правим (выдуманные сравнения, числа, века), кроме «в источнике это не предание» — там проверка часто ошибается
        bool Fixable(StoryIssue i) => Repairable.Contains(i.Kind) || (i.Kind == "unsupported" && !i.Detail.Contains("не предание"));
        var groups = r.Issues.Where(i => Fixable(i) && i.Original.Length > 0).GroupBy(i => (i.StepId, i.Original)).ToList();
        if (groups.Count == 0) return 0;
        var items = groups.Select((g, n) => ($"e{n + 1}", g.Key.Original, string.Join("; ", g.Select(i => i.Detail).Distinct()))).ToList();
        var cited = groups.SelectMany(g => StoryChecks.Cites(g.Key.Original)).ToHashSet();
        var src = fragments.Where(f => cited.Contains(f.N)).ToList();
        if (src.Count == 0) src = [.. fragments];
        try
        {
            var call = await llm.JsonWholeAsync(options.FastModel, options.QueryReasoning, StoryPrompts.EditorSystem, StoryPrompts.EditorUser(items, src),
                StoryPrompts.EditorSchema(), "edit", 3000, 0.1, clock, ct);
            r.LlmCalls += call.Attempts;
            Directory.CreateDirectory(options.CacheDir);
            File.WriteAllText(Path.Combine(options.CacheDir, "last-editor-raw.txt"), string.Join("\n", items.Select(x => $"{x.Item1}: {x.Item2}")) + "\n---\n" + call.Text);
            var root = JsonNode.Parse(CardJson.StripFence(call.Text));
            // по схеме — {"fixes":[{id,text}]}; модели без схемы отвечают словарём {"e1": "..."}
            var fixes = (root is JsonArray ra ? ra : root?["fixes"]) is JsonArray arr
                ? arr.OfType<JsonObject>().GroupBy(o => o["id"]?.ToString() ?? "").ToDictionary(g => g.Key, g => g.First()["text"]?.ToString()?.Trim() ?? "")
                : (root as JsonObject ?? []).Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => kv.Value!.ToString().Trim());
            var count = 0;
            for (var n = 0; n < groups.Count; n++)
            {
                if (!fixes.TryGetValue(items[n].Item1, out var to)) continue;
                var (stepId, original) = groups[n].Key;
                var step = r.Steps.FirstOrDefault(s => s.Id == stepId);
                if (step is null || !step.Text.Contains(original)) continue;
                step.Text = Regex.Replace(step.Text.Replace(original, to), @"[ \t]{2,}", " ").Trim();
                foreach (var i in groups[n]) i.FixedTo = to;
                count++;
            }
            r.Steps.RemoveAll(s => s.Text.Trim().Length == 0);
            return count;
        }
        catch (Exception ex) when (ex is ProviderException or JsonException or InvalidOperationException)
        {
            r.Warnings.Add($"Редактор не сработал: {(ex as ProviderException)?.Code ?? ex.GetType().Name}.");
            return 0;
        }
    }

    /// <summary>Знания объекта заранее (вне горячего пути): по всем фрагментам из кэша под заданные профили.</summary>
    public async Task<(ObjectKnowledge? Knowledge, StoryResult Log)> PrepareKnowledgeAsync(StoryObject obj, IEnumerable<StoryProfile> profiles, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var r = new StoryResult { ObjectId = obj.Id };
        var cache = Sources.LoadCache(obj.Id);
        if (cache is null) { r.Warnings.Add("нет кэша источников"); return (null, r); }
        var all = new List<StoryFragment>();
        foreach (var p in profiles.Prepend(new StoryProfile { Depth = "detailed", Interests = cache.CoveredInterests.Where(i => i != "").Take(4).ToList() }))
            foreach (var f in StorySources.SelectFragments(obj, cache, p, options))
                if (all.All(x => x.Url != f.Url)) all.Add(f with { N = all.Count + 1 });
        var k = await Extract(obj, all, () => Math.Round(sw.Elapsed.TotalSeconds, 2), r, ct);
        return (k, r);
    }

    async Task<ObjectKnowledge?> Extract(StoryObject obj, List<StoryFragment> fragments, Func<double> clock, StoryResult r, CancellationToken ct)
    {
        var t0 = clock();
        try
        {
            var call = await llm.JsonWholeAsync(options.Model, options.KnowledgeReasoning, StoryPrompts.KnowledgeSystem, StoryPrompts.KnowledgeUser(obj, fragments),
                StoryPrompts.KnowledgeSchema(), "knowledge", 8000, 0.1, clock, ct);
            lock (r) r.LlmCalls += call.Attempts;
            Directory.CreateDirectory(options.CacheDir);
            File.WriteAllText(Path.Combine(options.CacheDir, "last-knowledge-raw.txt"), $"done={call.Stats.DoneReason} err={call.Stats.StreamError} out={call.Stats.OutputTokens} attempts={call.Attempts}\n" + call.Text);
            var k = JsonSerializer.Deserialize<ObjectKnowledge>(NormalizeKnowledge(CardJson.StripFence(call.Text)),
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString }) ?? new();
            k.ObjectId = obj.Id;
            k.SourceUrls = fragments.OrderBy(f => f.N).Select(f => f.Url).ToList();
            k.UpdatedAt = DateTimeOffset.UtcNow;
            foreach (var e in k.Events) if (e.Year == 0) e.Year = null;
            k.Sources = fragments.OrderBy(f => f.N).ToList();
            var rep = StoryKnowledgeVerify.Apply(k, k.Sources);
            lock (r) r.Warnings.Add($"Знания проверены кодом: оставлено {rep.Kept}, номера источников исправлены {rep.Fixed}, без опоры в источнике выброшено {rep.Dropped}, преданий {rep.Traditions}.");
            Sources.SaveKnowledge(k);
            lock (r) r.Timings["knowledgeSeconds"] = Math.Round(clock() - t0, 2);
            return k;
        }
        catch (Exception ex) when (ex is ProviderException or JsonException)
        {
            lock (r) r.Warnings.Add($"Извлечение знаний не удалось: {(ex as ProviderException)?.Code ?? "json"}.");
            return null;
        }
    }

    /// <summary>
    /// Ответ модели без строгой схемы → форма ObjectKnowledge: basics-объект → массив, строки вместо объектов → {text},
    /// отсутствующие поля — пустые, числа-строки в year — числа.
    /// </summary>
    static string NormalizeKnowledge(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("не объект");
        static JsonArray Items(JsonNode? n, string textKey) => n switch
        {
            JsonArray a => new JsonArray(a.Select(x => x is JsonObject o ? o.DeepClone() : new JsonObject { [textKey] = x?.ToString() ?? "" }).ToArray()),
            JsonObject o => new JsonArray(o.Select(kv => kv.Value is JsonObject v ? Merge(v, textKey == "concept" ? "concept" : textKey, kv.Key) : new JsonObject { [textKey] = kv.Key, ["value"] = kv.Value?.ToString() ?? "" }).ToArray()),
            _ => [],
        };
        static JsonNode Merge(JsonObject v, string key, string name) { var c = (JsonObject)v.DeepClone(); c[key] ??= name; return c; }
        foreach (var (key, text) in new[] { ("subjects", "name"), ("facts", "text"), ("events", "text"), ("traditions", "text"), ("conflicts", "description"), ("basics", "concept") })
        {
            var arr = Items(root[key], text);
            foreach (var it in arr.OfType<JsonObject>())
            {
                // модели без схемы называют поле по-своему («event», «fact», «description»): берём первую подходящую строку
                if (it[text] is null || it[text]!.ToString().Length == 0)
                    foreach (var alt in new[] { "text", "event", "fact", "tradition", "description", "name", "title", "value" })
                        if (alt != text && it[alt] is JsonValue av && av.ToString() is { Length: > 0 } atext) { it[text] = atext; break; }
                foreach (var (prop, val) in it.ToList())
                    if (prop is "sourceIds" or "aliases" && val is not JsonArray) it[prop] = new JsonArray();
                    else if (prop == "sourceIds" && val is JsonArray ids) it[prop] = new JsonArray(ids.Select(x => int.TryParse(x?.ToString(), out var n) ? (JsonNode)n : null).Where(x => x is not null).ToArray());
                    else if (prop == "year" && !(val is JsonValue yv && yv.TryGetValue<int>(out _))) it[prop] = int.TryParse(System.Text.RegularExpressions.Regex.Match(val?.ToString() ?? "", @"\d{3,4}").Value, out var y) ? y : 0;
                    else if (val is JsonValue sv && sv.TryGetValue<string>(out _) is false && prop is not "year") it[prop] = val.ToString();
            }
            root[key] = arr;
        }
        return root.ToJsonString();
    }

    /// <summary>Знания с номерами источников, пересчитанными на нумерацию фрагментов рассказа (по URL); прочие источники отбрасываются.</summary>
    static ObjectKnowledge Renumber(ObjectKnowledge k, IReadOnlyList<StoryFragment> fragments)
    {
        List<int> Map(List<int> ids) => ids.Select(i => i >= 1 && i <= k.SourceUrls.Count ? fragments.FirstOrDefault(f => f.Url == k.SourceUrls[i - 1])?.N ?? 0 : 0).Where(n => n > 0).Distinct().ToList();
        return new ObjectKnowledge
        {
            ObjectId = k.ObjectId, SourceUrls = fragments.Select(f => f.Url).ToList(),
            Subjects = k.Subjects.Select(s => new KnowledgeSubject { Name = s.Name, Aliases = s.Aliases, Type = s.Type, Preservation = s.Preservation, Location = s.Location, Date = s.Date, SourceIds = Map(s.SourceIds) }).ToList(),
            Facts = k.Facts, Events = k.Events, Traditions = k.Traditions, Conflicts = k.Conflicts, Basics = k.Basics,
        };
    }

    /// <summary>
    /// Подписи точек маршрута голосом профиля: одна фраза на точку только по выдержке Википедии; фраза без опоры на выдержку
    /// заменяется самой выдержкой. Плюс «чем хорош маршрут» для этого посетителя. Один короткий вызов быстрой модели.
    /// </summary>
    async Task VoiceRoutes(StoryResult r, StoryProfile p, Func<double> clock, CancellationToken ct)
    {
        var pts = r.Routes?.SelectMany(x => x.Points).Where(x => x.Extract.Length > 0).DistinctBy(x => x.Name).ToList() ?? [];
        if (pts.Count == 0) return;
        var ids = pts.Select((x, i) => (Id: $"p{i + 1}", P: x)).ToList();
        var interests = p.Interests.Count > 0 ? string.Join(", ", p.Interests.Select(i => StoryBlocks.InterestName.GetValueOrDefault(i, i))) : "особых интересов не указал";
        var system = "Ты пишешь рекомендации «куда дальше» к точкам на карте для одного посетителя, который только что осмотрел объект. " +
                     "Для каждой точки — see: 1–2 фразы, всего до 30 слов, которые ПРЯМО говорят, почему эта точка будет интересна именно ему: " +
                     "что там конкретно (из выдержки) и как это связано с его интересами или с объектом, который он только что видел (связь — только если она следует из выдержки: тот же век, тот же заказчик, та же тема, продолжение истории). " +
                     "Формула: ПОЧЕМУ ВАМ (явно назови интерес посетителя или связь с только что осмотренным объектом) + ЧТО ТАМ (конкретный факт из выдержки). " +
                     "Примеры формы: «Если вам интересна архитектура — здесь …», «Продолжение истории, которую вы только что услышали: …», «Для любителя икон: …». " +
                     "Если связи с интересами нет — скажи прямо, чем место выделяется (самое старое, единственное, главное) — только если это есть в выдержке. Без шаблона «Посетите…», «Это место…». " +
                     "Все факты, имена, даты и числа — только из выдержки к точке; ничего не добавляй и не обещай того, чего в выдержке нет. " +
                     $"Язык: {(p.Style == "kids" ? StoryPrompts.StyleText(p) : "простой современный, на «вы», без архаизмов")}. " +
                     "Для маршрута — why: одна фраза, чем этот маршрут хорош именно для этого посетителя. Верни только JSON.";
        var user = new System.Text.StringBuilder();
        user.Append($"Посетитель только что осмотрел: {r.ObjectName}. Его интересы: {interests}.\n\nТочки:\n");
        foreach (var (id, pt) in ids) user.Append($"{id}. {pt.Name} ({pt.Kind}, ~{pt.Meters} м; {pt.Reason}): {pt.Extract}\n");
        user.Append("\nМаршруты:\n");
        for (int i = 0; i < r.Routes!.Count; i++) user.Append($"r{i + 1}. {r.Routes[i].Title}: {string.Join(" → ", r.Routes[i].Points.Where(x => x.OnRoute).Select(x => x.Name))}\n");
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["points"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" }, ["see"] = new JsonObject { ["type"] = "string" } } } },
                ["routes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" }, ["why"] = new JsonObject { ["type"] = "string" } } } },
            },
        };
        try
        {
            var call = await llm.JsonWholeAsync(options.FastModel, options.QueryReasoning, system, user.ToString(), schema, "route_captions", 2500, 0.3, clock, ct);
            r.LlmCalls += call.Attempts;
            Directory.CreateDirectory(options.CacheDir);
            File.WriteAllText(Path.Combine(options.CacheDir, "last-routes-raw.txt"), call.Text);
            var root = Tolerant(CardJson.StripFence(call.Text));
            static string Sv(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var x) ? x.Trim() : "";
            // модель без схемы называет поле по-разному: see / why / text / description / recommendation
            static string Field(JsonObject o, string field) => new[] { field, "see", "why", "text", "description", "recommendation", "caption" }.Select(f => Sv(o[f])).FirstOrDefault(x => x.Length > 0) ?? "";
            IEnumerable<(string Id, string Text)> Pairs(JsonNode? n, string field) => n switch
            {
                JsonArray a => a.OfType<JsonObject>().Select(o => (Sv(o["id"]), Field(o, field))),
                JsonObject o => o.Select(kv => (kv.Key, kv.Value is JsonObject oo ? Field(oo, field) : Sv(kv.Value))),
                _ => [],
            };
            static HashSet<string> St(string x) => System.Text.RegularExpressions.Regex.Matches(x.ToLowerInvariant(), @"\p{L}{4,}").Select(m => m.Value[..Math.Min(5, m.Value.Length)]).ToHashSet();
            // слова-рамка рекомендации («загляните», «вам будет интересно») и слова интересов/объекта — не факты, их в выдержке не ищем
            var frame = St("загляните зайдите зайти стоит стоить увидите увидеть узнаете узнать посмотрите посмотреть полюбуйтесь полюбоваться " +
                           "интересно интересный интересна интересует интересуетесь интересам интересов понравится любите любителям ценителям вашему вашим вашей " +
                           "если особенно именно здесь сюда рядом дальше после этого место места точка продолжение продолжить связь связан тема теме тему " +
                           "только только-что осмотрели видели который которая которое также можно будет может " + interests + " " + r.ObjectName);
            int replaced = 0;
            // без обёртки «points» модель иногда отвечает словарём {"p1": {...}} прямо в корне
            var pointsNode = root?["points"] ?? (root is JsonObject ro && ro.Any(kv => kv.Key.Length > 1 && kv.Key[0] == 'p' && char.IsDigit(kv.Key[1])) ? root : null);
            foreach (var (id, text) in Pairs(pointsNode, "see"))
            {
                var pt = ids.FirstOrDefault(x => x.Id == id).P;
                if (pt is null || text.Length == 0) continue;
                var src = St(pt.Extract + " " + pt.Name + " " + pt.Kind);
                var facts = St(text).Where(w => !frame.Contains(w)).ToList();
                // опора: числа — только из выдержки; имена собственные (с заглавной не в начале фразы) — из выдержки, названия точки или объекта;
                // смысловые слова (кроме рамки рекомендации) — в основном из выдержки
                var numsOk = System.Text.RegularExpressions.Regex.Matches(text, @"\d+").All(m => pt.Extract.Contains(m.Value));
                var names = System.Text.RegularExpressions.Regex.Matches(text, @"(?<=[^.!?«\s]\s+)\p{Lu}\p{Ll}{3,}").Select(m => m.Value.ToLowerInvariant()[..5]);
                var allowedNames = St(pt.Extract + " " + pt.Name + " " + r.ObjectName);
                var namesOk = names.All(allowedNames.Contains);
                if (facts.Count > 0 && facts.Count(src.Contains) / (double)facts.Count >= 0.5 && numsOk && namesOk)
                    foreach (var same in r.Routes.SelectMany(x => x.Points).Where(x => x.Name == pt.Name)) same.See = text;
                else replaced++;
            }
            foreach (var (id, text) in Pairs(root?["routes"], "why"))
                if (int.TryParse(id.TrimStart('r'), out var n) && n >= 1 && n <= r.Routes.Count && text.Length > 0) r.Routes[n - 1].Why = text;
            if (replaced > 0) r.Warnings.Add($"Подписи точек без опоры на выдержку заменены выдержкой: {replaced}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { r.Warnings.Add("Подписи маршрутов: " + ex.Message); }
        // что не прошло проверку — честная рекомендация кодом: причина выбора + первая фраза выдержки
        foreach (var pt in r.Routes!.SelectMany(x => x.Points).Where(x => x.See.Length == 0 || x.See == x.Extract))
        {
            var why = pt.Reason.Length > 0 ? char.ToUpperInvariant(pt.Reason[0]) + pt.Reason[1..] : "Рядом";
            pt.See = pt.Extract.Length > 0 ? $"{why}: {FirstSentence(pt.Extract)}" : $"{why}: {pt.Kind} в {pt.Meters} м отсюда.";
        }
    }

    /// <summary>Проверенные знания для рассказчика: только с опорой на фрагменты этого рассказа, предания — только если разрешены.</summary>
    static List<string> Known(ObjectKnowledge? k, IReadOnlyList<StoryFragment> fragments, StoryProfile p)
    {
        if (k is null) return [];
        List<int> Map(List<int> ids) => ids.Select(i => i >= 1 && i <= k.SourceUrls.Count ? fragments.FirstOrDefault(f => f.Url == k.SourceUrls[i - 1])?.N ?? 0 : 0).Where(n => n > 0).Distinct().ToList();
        string Mark(string c) => c switch { "tradition" => "(предание) ", "hypothesis" => "(версия) ", _ => "" };
        var items = new List<string>();
        foreach (var e in k.Events) { var ids = Map(e.SourceIds); if (ids.Count > 0) items.Add($"• {Mark(e.Certainty)}{e.Date}: {e.Text} [{string.Join(", ", ids)}]"); }
        foreach (var f in k.Facts) { var ids = Map(f.SourceIds); if (ids.Count > 0) items.Add($"• {Mark(f.Certainty)}{f.Text} [{string.Join(", ", ids)}]"); }
        if (p.Legends != "none")
            foreach (var t in k.Traditions) { var ids = Map(t.SourceIds); if (ids.Count > 0) items.Add($"• (предание) {t.Text} [{string.Join(", ", ids)}]"); }
        return items.Take(45).ToList();
    }

    /// <summary>knownWarnings: утраты, перемещения, противоречия — коротко, с номерами фрагментов рассказа.</summary>
    static List<string> Warnings(ObjectKnowledge? k, IReadOnlyList<StoryFragment> fragments)
    {
        if (k is null) return [];
        var rk = Renumber(k, fragments);
        var list = new List<string>();
        foreach (var s in rk.Subjects.Where(s => s.Preservation is "destroyed" or "lost" or "moved"))
            list.Add($"«{s.Name}» — {s.Preservation switch { "destroyed" => "погиб, уничтожен", "lost" => "утрачен", _ => "перенесён" + (s.Location.Length > 0 ? $" ({s.Location})" : "") }}");
        foreach (var c in k.Conflicts.Take(4)) list.Add($"источники расходятся: {c.Description}");
        return list;
    }

    /// <summary>JSON модели с повторяющимися ключами (Gemma так делает): JsonNode падает при обращении, поэтому собираем узлы сами — побеждает последний ключ.</summary>
    /// <summary>
    /// Режим работы точек без часов в OSM — поиск в сети (Tavily, с кэшем): только точки маршрута и «обязательно/стоит зайти»,
    /// не больше 5 запросов на карточку; берётся дословный фрагмент страницы про эту точку. Не нашли — поле пустое.
    /// </summary>
    async Task WebHours(StoryResult r, StoryObject obj, CancellationToken ct)
    {
        var need = r.Routes?.SelectMany(x => x.Points).Where(x => x.Hours.Length == 0 && (x.OnRoute || x.Interest >= 2)).Take(5).ToList() ?? [];
        if (need.Count == 0 || string.IsNullOrWhiteSpace(options.TavilyApiKey)) return;
        var tavily = new NovguGuide.Guide.Providers.Real.TavilySource(http, options.TavilyApiKey, Path.Combine(options.CacheDir, "tavily"));
        var found = 0;
        foreach (var pt in need)
        {
            try
            {
                if (await StoryHours.WebAsync(tavily, pt.Name, obj.City, pt.Street, ct) is not { } h) continue;
                pt.Hours = h.Text; pt.HoursUrl = h.Url; pt.HoursSource = new Uri(h.Url).Host.Replace("www.", ""); found++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        r.Warnings.Add($"Режим работы из сети: найден у {found} из {need.Count} точек без данных OSM.");
    }

    static string FirstSentence(string t)
    {
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^.{30,220}?[.!?](?=\s+\p{Lu}|$)");
        return m.Success ? m.Value : t.Length <= 220 ? t : t[..220].TrimEnd() + "…";
    }

    static JsonNode? Tolerant(string json)
    {
        using var doc = JsonDocument.Parse(json);
        static JsonNode? Conv(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => Obj(e),
            JsonValueKind.Array => new JsonArray(e.EnumerateArray().Select(Conv).ToArray()),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => JsonValue.Create(e.Clone()),
        };
        static JsonObject Obj(JsonElement e)
        {
            var o = new JsonObject();
            foreach (var p in e.EnumerateObject()) o[p.Name] = Conv(p.Value);
            return o;
        }
        return Conv(doc.RootElement);
    }

    public static List<StoryStep> Parse(string json, string variant)
    {
        var root = Tolerant(CardJson.StripFence(json)) as JsonObject ?? throw new JsonException("не объект");
        static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        static List<string> L(JsonNode? n) => (n as JsonArray ?? []).Select(S).Where(x => x.Length > 0).ToList();
        var steps = new List<StoryStep>();
        var flow = StoryPrompts.IsFlow(variant);
        if (variant is "steps" || flow)
        {
            var plan = root["plan"] as JsonArray ?? [];
            var arr = root["steps"] as JsonArray ?? [];
            for (var i = 0; i < arr.Count; i++)
            {
                // модели без строгой схемы (Gemma в Ollama) кладут план строками, а суть и опоры — в шаг: берём что есть
                var pl = i < plan.Count ? plan[i] as JsonObject : null;
                var planTitle = i < plan.Count && plan[i] is JsonValue ? S(plan[i]) : S(pl?["title"]);
                if (arr[i] is not JsonObject st) continue;
                steps.Add(new StoryStep
                {
                    Id = $"s{steps.Count + 1}", Title = S(st["title"]) is { Length: > 0 } t ? t : planTitle,
                    Gist = S(pl?["gist"]) is { Length: > 0 } g ? g : S(st["gist"]),
                    Anchors = L(pl?["anchors"]) is { Count: > 0 } a ? a : L(st["anchors"]),
                    Text = S(st["text"]).Replace("\r", ""), Topics = L(st["topics"]),
                    Focus = flow ? (S(pl?["focus"]) is { Length: > 0 } fc ? fc : S(st["focus"])) : null,
                    Look = flow ? (st["look"] is JsonArray ? L(st["look"]) : S(st["look"]) is { Length: > 0 } one ? [one] : []) : null,
                    Question = flow && S(st["question"]) is { Length: > 0 } q ? q : null,
                    Extras = variant is "flowx" or "blocks" ? StoryExtras.Parse(st["extras"]) : null,
                    Block = variant == "blocks" && (S(st["block"]) is { Length: > 0 } bl ? bl : S(pl?["block"])) is { Length: > 0 } blk ? blk : null,
                    Items = variant == "blocks" ? StoryBlocks.ParseItems(st["items"]) : null,
                });
            }
        }
        else
        {
            foreach (var n in root["paragraphs"] as JsonArray ?? [])
                steps.Add(n is JsonObject o
                    ? new StoryStep { Id = $"p{steps.Count + 1}", Text = S(o["text"]).Replace("\r", ""), Topics = L(o["topics"]) }
                    : new StoryStep { Id = $"p{steps.Count + 1}", Text = S(n).Replace("\r", "") });
        }
        return steps.Where(s => s.Text.Length > 0 || s.Items is { Count: > 0 }).ToList();
    }
}
