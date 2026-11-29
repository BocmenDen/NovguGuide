using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services.Pipeline;

/// <summary>Отобранный факт: короткий ID для модели (f1…), оценка и подпись даты по профилю.</summary>
public sealed record SelectedFact(string ShortId, Fact Fact, double Score, string? DateLabel)
{
    /// <summary>Видно с места: отметка модели-выписчика или, если её нет (старый кеш), — эвристика по тексту.</summary>
    public bool Visible => Fact.Visible ?? (Fact.Kind == FactKind.Fact && PipelineText.LooksVisible(Fact.Text));
}

/// <summary>Предлагаемый кодом блок: тема, факты, целевой объём.</summary>
public sealed record BlockPlan(BlockType Type, Topic Topic, List<SelectedFact> Facts, int TargetWords);

public sealed class Selection
{
    public List<SelectedFact> Facts { get; init; } = [];
    public List<BlockPlan> Blocks { get; init; } = [];
    public int BudgetWords { get; init; }
    public bool InsufficientData { get; init; }
    public List<string> Warnings { get; init; } = [];
}

/// <summary>
/// 3.4 Отбор фактов — только код, без модели. score = вес темы × (1 + надёжность); темы с весом 0 исключены; легенды —
/// по legendDensity; даты — по dateDensity; бюджет слов делится между блоками пропорционально сумме весов тем.
/// </summary>
public static class FactSelectionStage
{
    public static int Budget(TextLength t) => t switch { TextLength.Short => 140, TextLength.Detailed => 620, _ => 300 };
    public static int LegendLimit(LegendDensity d) => d switch { LegendDensity.None => 0, LegendDensity.Low => 1, LegendDensity.Medium => 3, _ => 5 };
    static int MaxBlocks(TextLength t) => t switch { TextLength.Short => 2, TextLength.Detailed => 6, _ => 4 };
    /// <summary>Сколько слов текста приходится на один факт (для оценки «фактов хватает»).</summary>
    public const int WordsPerFact = 45;

    public static Topic TopicOf(Fact f) => f.Kind == FactKind.Legend ? Topic.Legends : f.Topic ?? Topic.History;

    public static BlockType BlockTypeOf(Topic t) => t switch
    {
        Topic.Legends => BlockType.Legends, Topic.Architecture => BlockType.Architecture, Topic.Culture => BlockType.Culture,
        Topic.Archaeology => BlockType.Archaeology, Topic.People => BlockType.People, Topic.Curiosities => BlockType.Facts,
        _ => BlockType.History,
    };

    public static Selection Select(IReadOnlyList<Fact> all, Preferences prefs)
    {
        var warnings = new List<string>();
        int budget = Budget(prefs.TextLength);
        double W(Fact f) => prefs.TopicWeights.Get(TopicOf(f));
        var ranked = all.Select((f, i) => (Fact: f, Index: i, Score: W(f) * (1 + f.Reliability))).Where(x => W(x.Fact) > 0).ToList();
        if (ranked.Count < all.Count) warnings.Add($"Исключено фактов по темам с весом 0: {all.Count - ranked.Count}.");

        int maxFacts = budget / 20;
        var legends = ranked.Where(x => x.Fact.Kind == FactKind.Legend).OrderByDescending(x => x.Score).ThenBy(x => x.Index)
            .Take(LegendLimit(prefs.LegendDensity)).ToList();
        if (prefs.LegendDensity != LegendDensity.None && !all.Any(f => f.Kind == FactKind.Legend))
            warnings.Add("Подтверждённых преданий об объекте не найдено — легенды не добавлялись.");
        var others = ranked.Where(x => x.Fact.Kind != FactKind.Legend).OrderByDescending(x => x.Score).ThenBy(x => x.Index)
            .Take(Math.Max(0, maxFacts - legends.Count)).ToList();
        var chosen = others.Concat(legends).ToList();
        // «Сначала показ» (§3): если среди отобранных нет того, что видно с места, — добавляем лучший видимый факт (один, сверх лимита).
        bool Vis(Fact f) => f.Visible ?? (f.Kind == FactKind.Fact && PipelineText.LooksVisible(f.Text));
        if (!chosen.Any(x => Vis(x.Fact)) && ranked.Where(x => x.Fact.Kind == FactKind.Fact && Vis(x.Fact)).OrderByDescending(x => x.Score).FirstOrDefault() is { Fact: not null } vis)
            chosen.Add(vis);

        // Блоки: по темам, сильнейшие по сумме весов; лишние темы (и их факты) отпадают.
        var groups = chosen.GroupBy(x => TopicOf(x.Fact))
            .Select(g => (Topic: g.Key, Items: g.OrderBy(x => x.Index).ToList(), Weight: g.Sum(x => W(x.Fact))))
            .OrderByDescending(g => g.Weight).ThenBy(g => g.Topic).Take(MaxBlocks(prefs.TextLength)).ToList();
        int count = groups.Sum(g => g.Items.Count);
        bool insufficient = count < (budget + WordsPerFact - 1) / WordsPerFact;
        if (insufficient && count > 0)
        {
            budget = Math.Max(40, count * WordsPerFact);
            warnings.Add($"insufficientData: подтверждённых фактов {count} — рассказ сокращён до ≈{budget} слов, объём не добирался выдуманными сведениями.");
        }

        // Даты: minimal — только века; key — годы у ключевых (верхние 30% по оценке); detailed — как в источнике.
        var keyIds = chosen.OrderByDescending(x => x.Score).Take((int)Math.Ceiling(chosen.Count * 0.3)).Select(x => x.Fact.Id).ToHashSet();
        string? Label(Fact f) => prefs.DateDensity switch
        {
            DateDensity.Detailed => f.DateLabel,
            DateDensity.Key when keyIds.Contains(f.Id) => f.DateLabel,
            _ => PipelineText.CenturyLabel(f.YearFrom, f.YearTo) ?? (f.DateLabel is { } d && d.Contains("век", StringComparison.OrdinalIgnoreCase) ? d : null),
        };

        double total = groups.Sum(g => g.Weight);
        int n = 0;
        var blocks = new List<BlockPlan>();
        var selected = new List<SelectedFact>();
        foreach (var g in groups)
        {
            var facts = g.Items.Select(x => new SelectedFact($"f{++n}", x.Fact, x.Score, Label(x.Fact))).ToList();
            selected.AddRange(facts);
            blocks.Add(new BlockPlan(BlockTypeOf(g.Topic), g.Topic, facts, Math.Max(20, (int)Math.Round(budget * g.Weight / total))));
        }
        return new Selection { Facts = selected, Blocks = blocks, BudgetWords = budget, InsufficientData = insufficient, Warnings = warnings };
    }
}

public sealed class OutlineBlock
{
    public string Id { get; init; } = "";
    public BlockType Type { get; init; }
    public string Heading { get; init; } = "";
    public List<SelectedFact> Facts { get; init; } = [];
    public int TargetWords { get; set; }
}

public sealed class Outline
{
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public List<OutlineBlock> Blocks { get; init; } = [];
}

/// <summary>Общие части полезной нагрузки этапов карточки.</summary>
static class CardPayload
{
    public static JsonObject Object(ObjectRef obj) => new() { ["id"] = obj.Id, ["name"] = obj.Name };

    public static JsonNode? Profile(Preferences p) => JsonSerializer.SerializeToNode(new
    {
        p.Language, p.TextLength, p.NarrativeStyle, p.Complexity, p.DateDensity, p.LegendDensity,
    }, GuideJson.Options);

    public static JsonObject Fact(SelectedFact f) => new()
    {
        ["id"] = f.ShortId, ["text"] = f.Fact.Text, ["kind"] = JsonNamingPolicy.CamelCase.ConvertName(f.Fact.Kind.ToString()),
        ["topic"] = JsonNamingPolicy.CamelCase.ConvertName(FactSelectionStage.TopicOf(f.Fact).ToString()), ["dateLabel"] = f.DateLabel,
        ["visible"] = f.Visible,
    };

    public static string Heading(BlockType type) => type switch
    {
        BlockType.History => "История", BlockType.Legends => "Предания", BlockType.Architecture => "Архитектура", BlockType.Culture => "Культура",
        BlockType.Archaeology => "Археология", BlockType.People => "Люди", BlockType.Facts => "Любопытные факты", _ => "Разное",
    };
}

/// <summary>3.5 План карточки: один вызов <see cref="LlmRole.CardOutliner"/>; код проверяет ID фактов и сумму объёмов.</summary>
public sealed class OutlineStage(GuideLlm llm)
{
    public const string FunctionName = "submit_outline";

    public async Task<Outline> RunAsync(ObjectRef obj, Selection sel, Preferences prefs, List<string> warnings, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["object"] = CardPayload.Object(obj),
            ["profile"] = CardPayload.Profile(prefs),
            ["budgetWords"] = sel.BudgetWords,
            ["suggestedBlocks"] = new JsonArray(sel.Blocks.Select(b => (JsonNode)new JsonObject
            {
                ["type"] = JsonNamingPolicy.CamelCase.ConvertName(b.Type.ToString()), ["targetWords"] = b.TargetWords,
                ["factIds"] = new JsonArray(b.Facts.Select(f => (JsonNode)f.ShortId).ToArray()),
            }).ToArray()),
            ["facts"] = new JsonArray(sel.Facts.Select(f => (JsonNode)CardPayload.Fact(f)).ToArray()),
        };
        var r = await llm.RunAsync(Prompts.Task(LlmRole.CardOutliner, FunctionName, RoleSchemas.CardOutliner(), payload), ct);

        var byId = sel.Facts.ToDictionary(f => f.ShortId, StringComparer.Ordinal);
        int unknown = 0, misplacedLegends = 0, dropped = 0;
        var blocks = new List<OutlineBlock>();
        foreach (var b in r["blocks"]!.AsArray())
        {
            var type = Enum.Parse<BlockType>(b!["type"]!.GetValue<string>(), ignoreCase: true);
            var ids = b["factIds"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            unknown += ids.Count(i => !byId.ContainsKey(i));
            var facts = ids.Where(byId.ContainsKey).Distinct().Select(i => byId[i]).ToList();
            if (type != BlockType.Legends)
            {
                misplacedLegends += facts.RemoveAll(f => f.Fact.Kind == FactKind.Legend);
            }
            else if (prefs.LegendDensity == LegendDensity.None || facts.All(f => f.Fact.Kind != FactKind.Legend))
            {
                dropped++;
                continue;
            }
            if (facts.Count == 0) { dropped++; continue; }
            blocks.Add(new OutlineBlock
            {
                Id = $"b{blocks.Count + 1}", Type = type, Heading = b["heading"]!.GetValue<string>().Trim(), Facts = facts,
                TargetWords = b["targetWords"]!.GetValue<int>(),
            });
        }
        if (unknown > 0) warnings.Add($"Модель сослалась на неизвестные факты ({unknown}) — ссылки отброшены.");
        if (misplacedLegends > 0) warnings.Add($"Легенды вне блока «Предания» убраны из плана: {misplacedLegends}.");
        if (dropped > 0) warnings.Add($"Отброшено блоков плана без подтверждённых фактов или с нарушением правил легенд: {dropped}.");
        foreach (var w in r["warnings"]!.AsArray()) warnings.Add("Модель: " + w!.GetValue<string>());

        if (blocks.Count == 0)
        {
            warnings.Add("План модели непригоден — блоки составлены кодом по темам.");
            blocks = sel.Blocks.Select((b, i) => new OutlineBlock { Id = $"b{i + 1}", Type = b.Type, Heading = CardPayload.Heading(b.Type), Facts = b.Facts, TargetWords = b.TargetWords }).ToList();
        }

        // «Сначала показ»: блок с фактом visible — первым, сам факт — первым в блоке (порядок задаёт код).
        if (blocks.FindIndex(b => b.Facts.Any(f => f.Visible)) is > 0 and var vi) { var vb = blocks[vi]; blocks.RemoveAt(vi); blocks.Insert(0, vb); }
        if (blocks.Count > 0 && blocks[0].Facts.FindIndex(f => f.Visible) is > 0 and var fi) { var vf = blocks[0].Facts[fi]; blocks[0].Facts.RemoveAt(fi); blocks[0].Facts.Insert(0, vf); }
        for (int i = 0; i < blocks.Count; i++) blocks[i] = new OutlineBlock { Id = $"b{i + 1}", Type = blocks[i].Type, Heading = blocks[i].Heading, Facts = blocks[i].Facts, TargetWords = blocks[i].TargetWords };

        // Сумма targetWords — в пределах ±10% бюджета, иначе пропорциональный пересчёт.
        int sum = blocks.Sum(b => b.TargetWords);
        if (sum < sel.BudgetWords * 0.9 || sum > sel.BudgetWords * 1.1)
        {
            foreach (var b in blocks) b.TargetWords = Math.Max(15, (int)Math.Round((double)b.TargetWords * sel.BudgetWords / Math.Max(1, sum)));
            warnings.Add($"Объёмы блоков плана ({sum} слов) пересчитаны под бюджет {sel.BudgetWords}.");
        }
        return new Outline { Title = r["title"]!.GetValue<string>().Trim(), Summary = r["summary"]!.GetValue<string>().Trim(), Blocks = blocks };
    }
}

/// <summary>
/// 3.6 Тексты блоков (<see cref="LlmRole.PersonalizedNarrator"/>): short и medium — один вызов на все блоки, detailed —
/// вызов на каждый блок параллельно. Каждое предложение заканчивается меткой факта [fN].
/// </summary>
public sealed class BlockWritingStage(GuideLlm llm)
{
    public const string FunctionName = "submit_blocks";

    public async Task<Dictionary<string, List<string>>> WriteAsync(ObjectRef obj, Outline outline, Preferences prefs, List<string> warnings, CancellationToken ct)
    {
        var texts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (prefs.TextLength != TextLength.Detailed)
        {
            var r = await CallAsync(obj, outline.Blocks, prefs, null, ct);
            Collect(r, outline.Blocks, texts, warnings);
            return texts;
        }
        var results = await Task.WhenAll(outline.Blocks.Select(async b =>
        {
            try { return (Block: b, Json: (JsonObject?)await CallAsync(obj, [b], prefs, null, ct), Error: (ProviderException?)null); }
            catch (ProviderException ex) { return (Block: b, Json: (JsonObject?)null, Error: ex); }
        }));
        if (results.All(x => x.Error is not null)) throw results[0].Error!;
        foreach (var x in results)
        {
            if (x.Error is not null) warnings.Add($"Блок «{x.Block.Heading}» не написан: {x.Error.Message}");
            else Collect(x.Json!, [x.Block], texts, warnings);
        }
        return texts;
    }

    /// <summary>Переписать один блок с перечнем ошибок (не больше одного раза за карточку на блок).</summary>
    public async Task<List<string>?> RewriteAsync(ObjectRef obj, OutlineBlock block, Preferences prefs, IReadOnlyList<string> problems, CancellationToken ct)
    {
        var r = await CallAsync(obj, [block], prefs, new JsonObject
        {
            ["blockId"] = block.Id,
            ["problems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
        }, ct);
        return r["blocks"]!.AsArray().FirstOrDefault(b => b!["blockId"]!.GetValue<string>() == block.Id) is { } hit
            ? hit["paragraphs"]!.AsArray().Select(p => p!.GetValue<string>()).ToList()
            : null;
    }

    /// <summary>§3: единственный повтор написания карточки по замечаниям судьи и кода (все блоки, один вызов; detailed — по блоку).</summary>
    public async Task<Dictionary<string, List<string>>> RewriteAllAsync(ObjectRef obj, Outline outline, Preferences prefs,
        IReadOnlyList<string> problems, List<string> warnings, CancellationToken ct)
    {
        var texts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var revision = new JsonObject { ["problems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()) };
        if (prefs.TextLength != TextLength.Detailed)
        {
            Collect(await CallAsync(obj, outline.Blocks, prefs, revision, ct), outline.Blocks, texts, warnings);
            return texts;
        }
        var results = await Task.WhenAll(outline.Blocks.Select(async b =>
        {
            try { return (Block: b, Json: (JsonObject?)await CallAsync(obj, [b], prefs, (JsonObject)revision.DeepClone(), ct)); }
            catch (ProviderException) { return (Block: b, Json: (JsonObject?)null); }
        }));
        foreach (var x in results.Where(x => x.Json is not null)) Collect(x.Json!, [x.Block], texts, warnings);
        return texts;
    }

    Task<JsonObject> CallAsync(ObjectRef obj, IReadOnlyList<OutlineBlock> blocks, Preferences prefs, JsonObject? revision, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["object"] = CardPayload.Object(obj),
            ["profile"] = CardPayload.Profile(prefs),
            ["styleCard"] = StyleCards.For(prefs.NarrativeStyle, prefs.Complexity),
            ["blocks"] = new JsonArray(blocks.Select(b => (JsonNode)new JsonObject
            {
                ["blockId"] = b.Id, ["type"] = JsonNamingPolicy.CamelCase.ConvertName(b.Type.ToString()), ["heading"] = b.Heading,
                ["targetWords"] = b.TargetWords, ["facts"] = new JsonArray(b.Facts.Select(f => (JsonNode)CardPayload.Fact(f)).ToArray()),
            }).ToArray()),
        };
        if (revision is not null) payload["revision"] = revision;
        return llm.RunAsync(Prompts.Task(LlmRole.PersonalizedNarrator, FunctionName, RoleSchemas.PersonalizedNarrator(), payload), ct);
    }

    static void Collect(JsonObject r, IReadOnlyList<OutlineBlock> blocks, Dictionary<string, List<string>> texts, List<string> warnings)
    {
        var ids = blocks.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var b in r["blocks"]!.AsArray())
        {
            var id = b!["blockId"]!.GetValue<string>();
            if (ids.Contains(id)) texts[id] = b["paragraphs"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
        }
        foreach (var missing in blocks.Where(b => !texts.ContainsKey(b.Id)))
            warnings.Add($"Модель не вернула текст блока «{missing.Heading}» — блок пропущен.");
        foreach (var w in r["warnings"]!.AsArray()) warnings.Add("Модель: " + w!.GetValue<string>());
    }
}

/// <summary>Карточки стиля для промпта писателя (правила + один короткий пример).</summary>
public static class StyleCards
{
    public static JsonObject For(NarrativeStyle style, Complexity complexity)
    {
        var (rules, example) = style switch
        {
            NarrativeStyle.Facts => (new[]
            {
                "«Коротко по делу»: 3–5 фактов, что смотреть, даты. Одно сведение — одно предложение.",
                "Без вступлений, оценок, риторических вопросов и обращений к читателю.",
            }, "Смотреть: центральная глава покрыта золочёной медью [f4]. Построен в 1045–1050 гг. [f2]."),
            NarrativeStyle.Academic => (new[]
            {
                "«Как в книге»: контекст и сравнения, нейтральный научно-популярный тон, термины (закомары, апсида, нервюрный свод).",
                "Точные датировки в форме dateLabel; источник сведения — оборотами «по данным…», «согласно летописи…».",
            }, "По данным летописи, строительство велось в 1045–1050 гг. по заказу князя Владимира Ярославича [f2]."),
            NarrativeStyle.Kids => (new[]
            {
                "Пиши для ребёнка 8–12 лет: короткие предложения, бытовые сравнения («высотой с десятиэтажный дом»).",
                "Дай задание глазам: найти, сосчитать, сравнить то, что видно на месте.",
                "Без страшных подробностей; легенду называй легендой.",
            }, "Найдите над входом самую большую главу — она золотая и видна даже с моста [f4]. Сосчитайте, сколько их всего!"),
            _ => (new[]
            {
                "«Как экскурсовод»: показ → история → крючок → переход. Начни с того, куда посмотреть.",
                "Связный рассказ вокруг одной мысли, а не перечень; обращения («посмотрите», «представьте») — не чаще раза в абзац.",
            }, "Встаньте у западного портала и поднимите голову: над вами пять глав, и центральная горит золотом [f4]. Почему одна из них золотая? К концу рассказа узнаете."),
        };
        var all = rules.ToList();
        all.Add(complexity switch
        {
            Complexity.Simple => "Предложения до 15 слов; редкие термины поясняй простыми словами.",
            Complexity.Advanced => "Термины можно не пояснять.",
            _ => "Термины поясняй коротко при первом упоминании.",
        });
        return new JsonObject
        {
            ["narrativeStyle"] = JsonNamingPolicy.CamelCase.ConvertName(style.ToString()),
            ["complexity"] = JsonNamingPolicy.CamelCase.ConvertName(complexity.ToString()),
            ["rules"] = new JsonArray(all.Select(r => (JsonNode)r).ToArray()),
            ["example"] = example,
        };
    }
}

public sealed class VerifiedCard
{
    public string Summary { get; set; } = "";
    public List<CardBlock> Blocks { get; } = [];
    public int VerifierCalls { get; set; }
    public int Rewrites { get; set; }
}

/// <summary>
/// 3.7 Проверка текста. Сначала код: метки [fN] переносятся в factIds; предложение без метки, с неизвестной меткой или с
/// годом/веком/числом, которых нет в его фактах, — подозрительное; легенда вне блока «Предания» или без пометки —
/// удаляется. Модель (<see cref="LlmRole.FactVerifier"/>) проверяет ТОЛЬКО подозрительные предложения, одним вызовом:
/// contradicted/notFound удаляются. Блок короче 50% цели после удаления переписывается один раз (повторно — только код).
/// </summary>
public sealed partial class VerificationStage(GuideLlm llm, BlockWritingStage writer)
{
    public const string FunctionName = "submit_verification";

    sealed class Sentence
    {
        public string Text = "";
        public List<string> Tags = [];
        public List<string> Problems = [];
        public bool Removed;
    }

    public async Task<VerifiedCard> RunAsync(ObjectRef obj, Outline outline, IReadOnlyDictionary<string, List<string>> texts, Preferences prefs,
        IReadOnlyList<SelectedFact> selected, List<string> warnings, CancellationToken ct)
    {
        var byShort = selected.ToDictionary(f => f.ShortId, StringComparer.Ordinal);
        var result = new VerifiedCard();
        var blocks = outline.Blocks.Where(b => texts.ContainsKey(b.Id)).ToList();
        var parsed = blocks.ToDictionary(b => b.Id, b => Parse(texts[b.Id], b, byShort, b.Facts));
        var summary = Parse([outline.Summary], null, byShort, selected).SelectMany(p => p).ToList();
        int legendRemoved = Count(parsed.Values) - Count(parsed.Values, s => !s.Removed);

        // LLM — только подозрительные предложения, одним вызовом.
        var suspicious = parsed.SelectMany(kv => kv.Value.SelectMany(p => p).Select(s => (Block: blocks.First(b => b.Id == kv.Key), S: s)))
            .Concat(summary.Select(s => (Block: (OutlineBlock?)null, S: s)))
            .Where(x => !x.S.Removed && x.S.Problems.Count > 0).ToList();
        var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (suspicious.Count > 0)
        {
            result.VerifierCalls = 1;
            var payload = new JsonObject
            {
                ["object"] = CardPayload.Object(obj),
                ["items"] = new JsonArray(suspicious.Select((x, i) => (JsonNode)new JsonObject
                {
                    ["id"] = $"v{i + 1}", ["sentence"] = x.S.Text,
                    ["facts"] = new JsonArray(FactsFor(x.S, x.Block?.Facts ?? selected, byShort).Select(f => (JsonNode)CardPayload.Fact(f)).ToArray()),
                }).ToArray()),
            };
            var r = await llm.RunAsync(Prompts.Task(LlmRole.FactVerifier, FunctionName, RoleSchemas.FactVerifier(), payload), ct);
            var answers = r["results"]!.AsArray().Select(a => a!.AsObject()).GroupBy(a => a["id"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.First());
            int removed = 0;
            for (int i = 0; i < suspicious.Count; i++)
            {
                var (block, s) = suspicious[i];
                if (answers.TryGetValue($"v{i + 1}", out var a) && a["verdict"]!.GetValue<string>() == "supported")
                {
                    var support = a["factIds"]!.AsArray().Select(x => x!.GetValue<string>()).Where(byShort.ContainsKey).ToList();
                    s.Tags = s.Tags.Where(byShort.ContainsKey).Union(support).ToList();
                    if (s.Tags.Count > 0) continue;
                }
                s.Removed = true;
                removed++;
                var note = a?["note"]?.GetValue<string>() is { Length: > 0 } n ? n : string.Join("; ", s.Problems);
                if (block is not null) (notes.TryGetValue(block.Id, out var l) ? l : notes[block.Id] = []).Add($"«{Short(s.Text)}»: {note}");
            }
            if (removed > 0) warnings.Add($"Удалено предложений, не подтверждённых фактами: {removed}.");
        }
        if (legendRemoved > 0) warnings.Add($"Удалено предложений с легендами вне блока «Предания» или без пометки «по преданию»: {legendRemoved}.");

        // Блок стал короче 50% цели — один раз переписать (повторная проверка — только кодом, подозрительное удаляется).
        foreach (var b in blocks)
        {
            int words = Words(parsed[b.Id]);
            if (words >= b.TargetWords * 0.5 || !notes.ContainsKey(b.Id)) continue;
            result.Rewrites++;
            try
            {
                var problems = notes[b.Id].Append($"Блок сократился до {words} слов при цели {b.TargetWords}: перепиши его только по фактам блока.").ToList();
                if (await writer.RewriteAsync(obj, b, prefs, problems, ct) is { } again)
                {
                    var fresh = Parse(again, b, byShort, b.Facts);
                    foreach (var s in fresh.SelectMany(p => p).Where(s => s.Problems.Count > 0)) s.Removed = true;
                    if (Words(fresh) > words) parsed[b.Id] = fresh;
                }
            }
            catch (ProviderException ex) { warnings.Add($"Переписать блок «{b.Heading}» не удалось: {ex.Message}"); }
        }

        foreach (var b in blocks)
        {
            var paragraphs = parsed[b.Id].Select(p => string.Join(' ', p.Where(s => !s.Removed).Select(s => s.Text))).Where(p => p.Length > 0).ToList();
            var ids = parsed[b.Id].SelectMany(p => p).Where(s => !s.Removed).SelectMany(s => s.Tags).Where(byShort.ContainsKey).Distinct().ToList();
            if (paragraphs.Count == 0 || ids.Count == 0) { warnings.Add($"Блок «{b.Heading}» после проверки пуст — пропущен."); continue; }
            int words = paragraphs.Sum(PipelineText.WordCount);
            if (words < b.TargetWords * 0.8 || words > b.TargetWords * 1.2)
                warnings.Add($"Объём блока «{b.Heading}»: {words} слов при цели {b.TargetWords} (допуск ±20%).");
            var facts = ids.Select(i => byShort[i].Fact).ToList();
            result.Blocks.Add(new CardBlock
            {
                Id = $"b{result.Blocks.Count + 1}-{b.Type.ToString().ToLowerInvariant()}", Type = b.Type, Heading = b.Heading,
                Paragraphs = paragraphs, FactIds = facts.Select(f => f.Id).ToList(), SourceIds = facts.SelectMany(f => f.SourceIds).Distinct().ToList(),
            });
        }
        var kept = summary.Where(s => !s.Removed).Select(s => s.Text).ToList();
        result.Summary = kept.Count > 0 ? string.Join(' ', kept)
            : result.Blocks.FirstOrDefault()?.Paragraphs[0] is { } p0 ? FirstSentence(p0) : obj.Name;
        return result;
    }

    static int Count(IEnumerable<List<List<Sentence>>> blocks, Func<Sentence, bool>? where = null) =>
        blocks.SelectMany(b => b).SelectMany(p => p).Count(where ?? (_ => true));

    static int Words(List<List<Sentence>> paragraphs) => paragraphs.SelectMany(p => p).Where(s => !s.Removed).Sum(s => PipelineText.WordCount(s.Text));

    static string Short(string s) => s.Length <= 80 ? s : s[..80] + "…";

    static string FirstSentence(string p) => SentenceSplit().Split(p)[0];

    static IEnumerable<SelectedFact> FactsFor(Sentence s, IEnumerable<SelectedFact> blockFacts, IReadOnlyDictionary<string, SelectedFact> byShort)
    {
        var cited = s.Tags.Where(byShort.ContainsKey).Select(t => byShort[t]).ToList();
        return cited.Count > 0 ? cited : blockFacts;
    }

    /// <summary>Разбор абзацев на предложения с метками и кодовые проверки.</summary>
    static List<List<Sentence>> Parse(IEnumerable<string> paragraphs, OutlineBlock? block, IReadOnlyDictionary<string, SelectedFact> byShort, IEnumerable<SelectedFact> scope)
    {
        var scopeList = scope.ToList();
        var result = new List<List<Sentence>>();
        foreach (var raw in paragraphs)
        {
            // «… лет. [f3]» → «… лет [f3].» — метка после точки относится к этому же предложению.
            var text = TagAfterPunct().Replace(raw.Trim(), m => " " + m.Groups[2].Value.Trim() + m.Groups[1].Value);
            var list = new List<Sentence>();
            foreach (var part in SentenceSplit().Split(text).Where(p => p.Trim().Length > 0))
            {
                var tags = Tag().Matches(part).SelectMany(m => m.Groups[1].Value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
                var clean = Spaces().Replace(Tag().Replace(part, ""), " ").Trim();
                clean = SpaceBeforePunct().Replace(clean, "$1");
                if (clean.Length == 0) continue;
                var s = new Sentence { Text = clean, Tags = tags };
                var known = tags.Where(byShort.ContainsKey).Select(t => byShort[t]).ToList();
                // Короткое обращение без сведений («Посмотрите вверх.», «Найдите её на фасаде!») — не утверждение, метка не нужна.
                if (tags.Count == 0 && !PipelineText.IsAddress(clean)) s.Problems.Add("предложение без метки факта");
                if (tags.Any(t => !byShort.ContainsKey(t))) s.Problems.Add("метка неизвестного факта");
                var facts = known.Count > 0 ? known : scopeList;
                var haystack = string.Join(" ", facts.Select(f => $"{f.Fact.Text} {f.Fact.DateLabel} {f.DateLabel} {f.Fact.YearFrom} {f.Fact.YearTo}"));
                var numbers = PipelineText.Numbers(haystack).ToHashSet();
                var missing = PipelineText.Numbers(clean).Where(n => !numbers.Contains(n)).ToList();
                if (missing.Count > 0) s.Problems.Add("числа/годы, которых нет в фактах: " + string.Join(", ", missing));
                var centuries = PipelineText.Centuries(haystack).ToHashSet();
                foreach (var y in facts.SelectMany(f => new[] { f.Fact.YearFrom, f.Fact.YearTo }).Concat(PipelineText.Numbers(haystack).Select(n => (int?)int.Parse(n))))
                    if (y is > 0) centuries.Add(PipelineText.ToRoman(PipelineText.CenturyOf(y.Value)));
                var badCenturies = PipelineText.Centuries(clean).Where(c => !centuries.Contains(c)).ToList();
                if (badCenturies.Count > 0) s.Problems.Add("века, которых нет в фактах: " + string.Join(", ", badCenturies));
                // Легенды: только в блоке «Предания» и с явной пометкой — нарушение удаляется кодом сразу.
                if (block is not null && known.Any(f => f.Fact.Kind == FactKind.Legend) &&
                    (block.Type != BlockType.Legends || !LegendMarker().IsMatch(clean)))
                    s.Removed = true;
                list.Add(s);
            }
            result.Add(list);
        }
        return result;
    }

    [GeneratedRegex(@"\[\s*(f\d+(?:\s*[,; ]\s*f\d+)*)\s*\]")] private static partial Regex Tag();
    [GeneratedRegex(@"([.!?…])\s*((?:\[\s*f\d+(?:\s*[,; ]\s*f\d+)*\s*\]\s*)+)")] private static partial Regex TagAfterPunct();
    [GeneratedRegex(@"(?<=[.!?…])\s+")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\s+([.,;:!?…])")] private static partial Regex SpaceBeforePunct();
    [GeneratedRegex(@"(?i)по преданию|согласно легенде|легенд|предани|рассказывают|говорят")] private static partial Regex LegendMarker();
}
