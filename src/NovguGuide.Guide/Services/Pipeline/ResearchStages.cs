using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services.Pipeline;

/// <summary>Результат выписки по всем источникам.</summary>
public sealed class ExtractionResult
{
    public List<ExtractedFact> Facts { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Сколько вызовов модели сделано (по одному на кусок источника).</summary>
    public int Calls { get; set; }
    /// <summary>Фактов в ответах модели до проверок; отброшено проверкой цитат; повторов из перекрытия кусков.</summary>
    public int RawFacts { get; set; }
    public int BadQuotes { get; set; }
    public int Duplicates { get; set; }
}

/// <summary>
/// 3.1 Выписка фактов: один вызов <see cref="LlmRole.ResearchExtractor"/> на каждый кусок каждого источника, все — через
/// <c>Task.WhenAll</c> (лимиты параллелизма — в <see cref="GuideLlm"/>). Выписка не зависит от профиля пользователя.
/// Код проверяет, что цитата факта действительно есть в тексте источника; иначе факт отбрасывается.
/// </summary>
public sealed class FactExtractionStage(GuideLlm llm, GuideOptions options)
{
    public const string FunctionName = "submit_facts";

    public async Task<ExtractionResult> RunAsync(ObjectRef obj, string language, IReadOnlyList<SourceDoc> docs, CancellationToken ct)
    {
        var jobs = docs.SelectMany(d =>
        {
            var chunks = PipelineText.Chunk(d.Text, options.Research.ChunkChars, options.Research.ChunkOverlap);
            return chunks.Select((text, i) => (Doc: d, Index: i + 1, Count: chunks.Count, Text: text));
        }).ToList();

        var outcomes = await Task.WhenAll(jobs.Select(async j =>
        {
            var payload = new JsonObject
            {
                ["object"] = new JsonObject { ["id"] = obj.Id, ["name"] = obj.Name, ["aliases"] = new JsonArray(obj.Aliases.Select(a => (JsonNode)a).ToArray()) },
                ["language"] = language,
                ["document"] = new JsonObject
                {
                    ["id"] = j.Doc.LocalId, ["title"] = j.Doc.Source.Title, ["chunk"] = j.Index, ["chunks"] = j.Count, ["text"] = j.Text,
                },
            };
            try
            {
                var json = await llm.RunAsync(Prompts.Task(LlmRole.ResearchExtractor, FunctionName, RoleSchemas.ResearchExtractor(), payload), ct);
                return (Job: j, Json: (JsonObject?)json, Error: (ProviderException?)null);
            }
            catch (ProviderException ex) { return (Job: j, Json: (JsonObject?)null, Error: ex); }
        }));

        var result = new ExtractionResult { Calls = jobs.Count };
        if (outcomes.Length > 0 && outcomes.All(o => o.Error is not null)) throw outcomes[0].Error!;

        int order = 0;
        foreach (var doc in docs)
        {
            var docText = PipelineText.QuoteNorm(doc.Text);
            var seen = new HashSet<string>();
            int index = 0, badQuotes = 0;
            foreach (var o in outcomes.Where(o => o.Job.Doc == doc))
            {
                if (o.Error is not null)
                {
                    result.Warnings.Add($"Источник «{doc.Source.Title}» (кусок {o.Job.Index}) не разобран моделью: {o.Error.Message}");
                    continue;
                }
                foreach (var f in o.Json!["facts"]!.AsArray())
                {
                    var text = f!["text"]!.GetValue<string>().Trim();
                    var quote = f["quote"]!.GetValue<string>();
                    result.RawFacts++;
                    if (!docText.Contains(PipelineText.QuoteNorm(quote), StringComparison.Ordinal)) { badQuotes++; result.BadQuotes++; continue; }
                    if (!seen.Add(PipelineText.FactNorm(text))) { result.Duplicates++; continue; } // повтор из перекрытия соседних кусков
                    int? from = f["yearFrom"]?.GetValue<int?>(), to = f["yearTo"]?.GetValue<int?>();
                    if (!Years.Plausible(ref from, ref to)) result.Warnings.Add($"У факта из «{doc.Source.Title}» некорректные годы — оставлена подпись даты.");
                    var label = f["dateLabel"]?.GetValue<string>();
                    if (from is null && to is null && PipelineText.CenturyYears(label) is { } cy) (from, to) = cy; // «XII век» → 1101–1200 (считает код)
                    result.Facts.Add(new ExtractedFact
                    {
                        Id = $"{doc.LocalId}.f{++index}",
                        Doc = doc,
                        Text = text,
                        Kind = Enum.Parse<FactKind>(f["kind"]!.GetValue<string>(), ignoreCase: true),
                        Topic = Enum.Parse<Topic>(f["topic"]!.GetValue<string>(), ignoreCase: true),
                        DateLabel = label,
                        YearFrom = from, YearTo = to,
                        Quote = quote,
                        EventTitle = f["eventTitle"]?.GetValue<string>() is { Length: > 2 } t ? t.Trim() : null,
                        Visible = f["visible"]?.GetValue<bool>(),
                        Order = order++,
                    });
                }
                foreach (var w in o.Json["warnings"]!.AsArray()) result.Warnings.Add($"Модель ({doc.LocalId}): {w!.GetValue<string>()}");
            }
            if (badQuotes > 0)
                result.Warnings.Add($"Отброшено фактов с цитатой, которой нет в тексте источника «{doc.Source.Title}»: {badQuotes}.");
        }
        return result;
    }
}

public static class Years
{
    public static bool Plausible(ref int? from, ref int? to)
    {
        int max = DateTime.UtcNow.Year + 1;
        bool ok = (from is null || from is >= -3000 && from <= max) && (to is null || to is >= -3000 && to <= max) && (from is null || to is null || from <= to);
        if (!ok) { from = null; to = null; }
        return ok;
    }
}

/// <summary>Сведённые сведения об объекте.</summary>
public sealed record MergeResult(List<Fact> Facts, List<TimelineEvent> Events, List<string> Warnings, int Calls);

/// <summary>
/// 3.2 Сведение: сначала КОД склеивает повторы (триграммы ≥ 0.85 при одинаковых числах, или одинаковые годы + тема при
/// заметном сходстве текста) и находит противоречия (похожие утверждения с разными годами/числами из разных
/// источников). Модель (<see cref="LlmRole.FactConsolidator"/>) вызывается ОДИН раз и только для групп-противоречий.
/// Надёжность факта = число независимых источников + 1 за источник Tier 1.
/// </summary>
public sealed class FactMergeStage(GuideLlm llm)
{
    public const string FunctionName = "submit_conflicts";
    public const double DuplicateSimilarity = 0.85;
    /// <summary>
    /// Для склейки по «одинаковым годам + теме» дополнительно нужно сходство текста: без него разные утверждения об одном
    /// годе (например, «заложен» и «расписан») слились бы в один факт и одно из них потерялось бы.
    /// </summary>
    public const double SameYearsSimilarity = 0.5;
    public const double ConflictSimilarity = 0.8;

    public async Task<MergeResult> RunAsync(ObjectRef obj, string language, IReadOnlyList<ExtractedFact> items, CancellationToken ct)
    {
        var warnings = new List<string>();
        var norm = items.Select(i => PipelineText.FactNorm(i.Text)).ToArray();
        var noDigits = norm.Select(PipelineText.StripDigits).ToArray();
        var numbers = items.Select(i => string.Join(",", PipelineText.Numbers(i.Text))).ToArray();

        // 1. Повторы.
        var dsu = new Dsu(items.Count);
        for (int i = 0; i < items.Count; i++)
            for (int j = i + 1; j < items.Count; j++)
            {
                if ((items[i].Kind == FactKind.Legend) != (items[j].Kind == FactKind.Legend)) continue;
                bool same = numbers[i] == numbers[j] && PipelineText.Similarity(norm[i], norm[j]) >= DuplicateSimilarity;
                bool sameYears = items[i].YearFrom is not null && items[i].YearFrom == items[j].YearFrom && items[i].YearTo == items[j].YearTo &&
                                 items[i].Topic == items[j].Topic && PipelineText.Similarity(noDigits[i], noDigits[j]) >= SameYearsSimilarity;
                if (same || sameYears) dsu.Union(i, j);
            }
        var clusters = Enumerable.Range(0, items.Count).GroupBy(dsu.Find)
            .Select(g => g.OrderBy(i => items[i].Order).ToList()).OrderBy(c => items[c[0]].Order).ToList();
        int Rep(List<int> c) => c.OrderBy(i => items[i].Doc.Tier).ThenByDescending(i => items[i].Text.Length).ThenBy(i => items[i].Order).First();

        // 2. Противоречия между группами: похожие утверждения, разные годы/числа, разные источники.
        var conflicts = new Dsu(clusters.Count);
        bool anyConflict = false;
        for (int a = 0; a < clusters.Count; a++)
            for (int b = a + 1; b < clusters.Count; b++)
            {
                int ra = Rep(clusters[a]), rb = Rep(clusters[b]);
                if (items[ra].Kind == FactKind.Legend || items[rb].Kind == FactKind.Legend) continue;
                if (numbers[ra] == numbers[rb] || numbers[ra].Length == 0 || numbers[rb].Length == 0) continue;
                var srcA = clusters[a].Select(i => items[i].Doc.LocalId).ToHashSet();
                if (clusters[b].All(i => srcA.Contains(items[i].Doc.LocalId))) continue; // один источник — не противоречие источников
                if (PipelineText.Similarity(noDigits[ra], noDigits[rb]) < ConflictSimilarity) continue;
                conflicts.Union(a, b);
                anyConflict = true;
            }
        var groups = Enumerable.Range(0, clusters.Count).GroupBy(conflicts.Find).Select(g => g.ToList()).ToList();
        var conflictGroups = groups.Where(g => g.Count > 1).ToList();

        // 3. Модель — только для групп-противоречий, одним вызовом.
        var disputed = new Dictionary<int, (string Text, string? DateLabel)>(); // индекс группы → итоговый disputed
        int calls = 0;
        if (anyConflict)
        {
            var payload = new JsonObject
            {
                ["object"] = new JsonObject { ["id"] = obj.Id, ["name"] = obj.Name },
                ["language"] = language,
                ["groups"] = new JsonArray(conflictGroups.Select((g, gi) => (JsonNode)new JsonObject
                {
                    ["groupId"] = $"g{gi + 1}",
                    ["facts"] = new JsonArray(g.Select(ci => (JsonNode)new JsonObject
                    {
                        ["id"] = items[Rep(clusters[ci])].Id,
                        ["sourceIds"] = new JsonArray(clusters[ci].Select(i => items[i].Doc.LocalId).Distinct().Select(x => (JsonNode)x).ToArray()),
                        ["text"] = items[Rep(clusters[ci])].Text,
                        ["dateLabel"] = items[Rep(clusters[ci])].DateLabel,
                        ["quote"] = items[Rep(clusters[ci])].Quote,
                    }).ToArray()),
                }).ToArray()),
            };
            calls = 1;
            var r = await llm.RunAsync(Prompts.Task(LlmRole.FactConsolidator, FunctionName, RoleSchemas.FactConsolidator(), payload), ct);
            var answered = r["groups"]!.AsArray().Select(x => x!.AsObject()).ToDictionary(x => x["groupId"]!.GetValue<string>(), x => x, StringComparer.Ordinal);
            for (int gi = 0; gi < conflictGroups.Count; gi++)
            {
                var g = conflictGroups[gi];
                if (!answered.TryGetValue($"g{gi + 1}", out var a)) { warnings.Add("Модель не разобрала одно из расхождений источников — версии оставлены отдельными фактами."); continue; }
                if (!a["conflict"]!.GetValue<bool>()) continue;
                var text = a["text"]!.GetValue<string>().Trim();
                var allowed = g.SelectMany(ci => clusters[ci]).SelectMany(i => PipelineText.Numbers(items[i].Text + " " + items[i].DateLabel)).ToHashSet();
                if (PipelineText.Numbers(text).Any(n => !allowed.Contains(n)))
                {
                    warnings.Add("В формулировке расхождения модель указала число, которого нет в источниках, — формулировку составил код.");
                    text = "Источники расходятся: " + string.Join(" — или: ", g.Select(ci => items[Rep(clusters[ci])].Text.TrimEnd('.'))) + ".";
                }
                disputed[gi] = (text, a["dateLabel"]?.GetValue<string>());
            }
            foreach (var w in r["warnings"]!.AsArray()) warnings.Add("Модель: " + w!.GetValue<string>());
            if (disputed.Count > 0) warnings.Add($"Источники расходятся в {disputed.Count} сведениях — они помечены как спорные (disputed).");
        }

        // 4. Итоговые факты и события.
        var facts = new List<(int Order, Fact Fact)>();
        var events = new List<TimelineEvent>();
        var inDisputed = new HashSet<int>();
        foreach (var (gi, d) in disputed)
        {
            var members = conflictGroups[gi].SelectMany(ci => clusters[ci]).ToList();
            members.ForEach(m => inDisputed.Add(m));
            facts.Add((members.Min(i => items[i].Order), Build(obj, d.Text, FactKind.Disputed, items[Rep(clusters[conflictGroups[gi][0]])].Topic, d.DateLabel, null, null, members.Select(i => items[i]))));
        }
        foreach (var c in clusters)
        {
            if (c.Any(inDisputed.Contains)) continue;
            var rep = items[Rep(c)];
            var kind = c.All(i => items[i].Kind == FactKind.Legend) ? FactKind.Legend
                : c.Any(i => items[i].Kind == FactKind.Disputed) ? FactKind.Disputed : FactKind.Fact;
            var fact = Build(obj, rep.Text, kind, kind == FactKind.Legend ? Topic.Legends : rep.Topic, rep.DateLabel, rep.YearFrom, rep.YearTo, c.Select(i => items[i]));
            facts.Add((items[c[0]].Order, fact));
            var title = rep.EventTitle ?? c.Select(i => items[i].EventTitle).FirstOrDefault(t => t is not null);
            if (kind == FactKind.Fact && title is not null && rep.YearFrom is not null)
            {
                var label = rep.DateLabel ?? (rep.YearTo is { } y2 && y2 != rep.YearFrom ? $"{rep.YearFrom}–{y2}" : rep.YearFrom.ToString()!);
                events.Add(new TimelineEvent
                {
                    Id = Ids.Stable("e-", obj.Id, label, title), DateLabel = label, YearFrom = rep.YearFrom, YearTo = rep.YearTo ?? rep.YearFrom,
                    Title = title, Description = rep.Text, SourceIds = [.. fact.SourceIds],
                });
            }
        }
        var ordered = facts.OrderBy(f => f.Order).Select(f => f.Fact).DistinctBy(f => f.Id).ToList();
        var merged = items.Count - clusters.Count;
        if (merged > 0) warnings.Add($"Склеено повторов из разных источников: {merged}.");
        return new MergeResult(ordered, events.DistinctBy(e => e.Id).ToList(), warnings, calls);
    }

    static Fact Build(ObjectRef obj, string text, FactKind kind, Topic topic, string? dateLabel, int? from, int? to, IEnumerable<ExtractedFact> members)
    {
        var list = members.ToList();
        var sources = list.Select(m => m.Doc.Source.Id).Distinct().ToList();
        return new Fact
        {
            Id = Ids.Stable("f-", obj.Id, text), Text = text, Kind = kind, Topic = topic, DateLabel = dateLabel, YearFrom = from, YearTo = to,
            SourceIds = sources,
            Reliability = sources.Count + (list.Any(m => m.Doc.Tier == 1) ? 1 : 0),
            Visible = list.Any(m => m.Visible == true) ? true : list.All(m => m.Visible == false) && list.Count > 0 ? false : null,
        };
    }

    sealed class Dsu(int n)
    {
        readonly int[] _p = Enumerable.Range(0, n).ToArray();
        public int Find(int x) => _p[x] == x ? x : _p[x] = Find(_p[x]);
        public void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) _p[Math.Max(a, b)] = Math.Min(a, b); }
    }
}
