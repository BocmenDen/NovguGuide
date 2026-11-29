using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Mock;

/// <summary>
/// Детерминированная mock-модель. Сначала ищет записанный ответ роли в Fixtures/llm (воспроизводимые «ответы модели»
/// для конкретных объектов и профилей), иначе строит ответ по данным задания простыми правилами.
/// Ответ проходит ту же проверку схемы и те же смысловые проверки, что и ответ реальной модели.
/// </summary>
public sealed partial class MockLlmBackend(DemoData data) : ILlmBackend
{
    public string Name => "mock-llm";

    /// <summary>Записанные ответы модели (общие с HTTP-стабом в тестах).</summary>
    public LlmFixtures Fixtures { get; } = data.Fixtures;

    public Task<JsonObject> CompleteAsync(LlmTask task, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Answer(task.Role, task.Payload));
    }

    /// <summary>Ответ «модели» по данным задания: записанный fixture, если он подходит, иначе — по правилам.</summary>
    public JsonObject Answer(LlmRole role, JsonObject p)
    {
        if (Fixtures.TryAnswer(role, p) is { } recorded) return recorded;
        JsonObject result = role switch
        {
            LlmRole.RecognitionResolver => Resolve(p),
            LlmRole.ResearchExtractor => Extract(p),
            LlmRole.FactConsolidator => Consolidate(p),
            LlmRole.CardOutliner => Outline(p),
            LlmRole.PersonalizedNarrator => Write(p),
            LlmRole.FactVerifier => Verify(p),
            LlmRole.TimelineCurator => Curate(p),
            LlmRole.RouteRanker => Rank(p),
            LlmRole.QuizAuthor => Quiz(p),
            LlmRole.TextJudge => Judge(p),
            _ => throw new NotSupportedException(role.ToString()),
        };
        return result;
    }

    static string S(JsonNode? n) => n?.GetValue<string>() ?? "";
    static JsonArray Arr(IEnumerable<JsonNode?> items) => new(items.ToArray());
    static JsonArray Strs(IEnumerable<string> items) => new(items.Select(i => (JsonNode)i).ToArray());

    // ------------------------------------------------------------------ RecognitionResolver
    static JsonObject Resolve(JsonObject p)
    {
        var cands = p["candidates"]!.AsArray().Select(c => c!.AsObject())
            .Where(c => (c["score"]?.GetValue<double>() ?? 0) > 0)
            .OrderByDescending(c => c["score"]!.GetValue<double>()).Take(3).ToList();
        bool ambiguous = cands.Count > 1 && cands[1]["score"]!.GetValue<double>() >= cands[0]["score"]!.GetValue<double>() * 0.75;
        return new JsonObject
        {
            ["candidates"] = Arr(cands.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = S(c["id"]),
                ["rationale"] = "Название совпадает с заголовками визуальной выдачи (DEMO-модель).",
            })),
            ["ambiguous"] = ambiguous,
            ["warnings"] = new JsonArray(),
        };
    }

    // ------------------------------------------------------------------ ResearchExtractor (один кусок одного документа)
    static JsonObject Extract(JsonObject p)
    {
        var facts = new JsonArray();
        var warnings = new JsonArray();
        foreach (var sentence in Sentences(S(p["document"]!["text"])))
        {
            if (Injection().IsMatch(sentence)) { warnings.Add("В тексте источника есть постороннее указание для модели — проигнорировано."); continue; }
            var kind = Legend().IsMatch(sentence) ? "legend" : Disputed().IsMatch(sentence) ? "disputed" : "fact";
            int? from = null, to = null;
            if (Year().Match(sentence) is { Success: true } y)
            {
                from = int.Parse(y.Groups[1].Value);
                to = y.Groups[2].Success ? int.Parse(y.Groups[2].Value) : from;
            }
            facts.Add(new JsonObject
            {
                ["text"] = sentence, ["kind"] = kind, ["topic"] = kind == "legend" ? "legends" : TopicOf(sentence),
                ["dateLabel"] = DateLabel(sentence), ["yearFrom"] = from, ["yearTo"] = to, ["quote"] = sentence,
                ["eventTitle"] = kind == "fact" && from is not null ? Title(sentence) : null,
            });
        }
        return new JsonObject { ["facts"] = facts, ["warnings"] = warnings };
    }

    // ------------------------------------------------------------------ FactConsolidator (только группы-противоречия)
    static JsonObject Consolidate(JsonObject p) => new()
    {
        ["groups"] = Arr(p["groups"]!.AsArray().Select(g =>
        {
            var texts = g!["facts"]!.AsArray().Select(f => S(f!["text"]).TrimEnd('.')).ToList();
            return (JsonNode)new JsonObject
            {
                ["groupId"] = S(g["groupId"]), ["conflict"] = true,
                ["text"] = $"Сведения источников расходятся: {texts[0]}; по другим данным — {LowerFirst(string.Join("; ", texts.Skip(1)))}.",
                ["dateLabel"] = null,
            };
        })),
        ["warnings"] = new JsonArray(),
    };

    // ------------------------------------------------------------------ CardOutliner
    static JsonObject Outline(JsonObject p)
    {
        var facts = p["facts"]!.AsArray().Select(f => f!.AsObject()).ToList();
        var first = facts.FirstOrDefault(f => S(f["kind"]) == "fact") ?? facts[0];
        return new JsonObject
        {
            ["title"] = S(p["object"]!["name"]),
            ["summary"] = $"{S(first["text"]).TrimEnd('.')} [{S(first["id"])}].",
            ["blocks"] = Arr(p["suggestedBlocks"]!.AsArray().Select(b => (JsonNode)new JsonObject
            {
                ["type"] = S(b!["type"]), ["heading"] = Heading(S(b["type"])), ["factIds"] = b["factIds"]!.DeepClone(), ["targetWords"] = b["targetWords"]!.DeepClone(),
            })),
            ["warnings"] = new JsonArray(),
        };
    }

    // ------------------------------------------------------------------ PersonalizedNarrator (тексты блоков)
    static JsonObject Write(JsonObject p)
    {
        var style = S(p["profile"]?["narrativeStyle"]);
        bool revision = p["revision"] is not null;
        int index = 0;
        return new JsonObject
        {
            ["blocks"] = Arr(p["blocks"]!.AsArray().Select(b =>
            {
                var legends = S(b!["type"]) == "legends";
                var facts = b["facts"]!.AsArray().Select(f => f!.AsObject()).ToList();
                var sentences = facts.Select(f =>
                {
                    var t = S(f["text"]).TrimEnd('.');
                    if (legends && !Legend().IsMatch(t)) t = "По преданию, " + LowerFirst(t);
                    return $"{t} [{S(f["id"])}].";
                }).ToList();
                // Первый блок в стилях «экскурсовод» и «для детей»: показ — обращение к тому, что видно с места.
                if (index++ == 0 && style is "story" or "kids" && facts.Any(f => f["visible"]?.GetValue<bool?>() == true))
                    sentences.Insert(0, "Посмотрите внимательно на то, что перед вами.");
                if (index == 1 && style == "kids") sentences.Add("Найдите это на месте!");
                if (index == 1 && revision && style == "story") sentences.Insert(1, "Подумайте, почему здесь всё устроено именно так?");
                return (JsonNode)new JsonObject { ["blockId"] = S(b["blockId"]), ["paragraphs"] = Strs(sentences.Chunk(3).Select(c => string.Join(' ', c))) };
            })),
            ["warnings"] = new JsonArray(),
        };
    }

    // ------------------------------------------------------------------ FactVerifier
    static JsonObject Verify(JsonObject p) => new()
    {
        ["results"] = Arr(p["items"]!.AsArray().Select(i =>
        {
            var sentence = S(i!["sentence"]);
            var facts = i["facts"]!.AsArray().Select(f => f!.AsObject()).ToList();
            var words = TextNorm.Normalize(sentence).Split(' ').Where(w => w.Length > 3).ToList();
            var support = facts.Where(f =>
            {
                var fw = TextNorm.Normalize(S(f["text"]) + " " + S(f["dateLabel"])).Split(' ').ToHashSet();
                return words.Count > 0 && words.Count(w => fw.Any(x => x.StartsWith(w[..Math.Min(5, w.Length)], StringComparison.Ordinal))) >= words.Count * 0.7;
            }).ToList();
            var numbers = facts.SelectMany(f => Year().Matches(S(f["text"]) + " " + S(f["dateLabel"])).SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value })).ToHashSet();
            bool numbersOk = Year().Matches(sentence).SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }).Where(v => v.Length > 0).All(numbers.Contains);
            var verdict = !numbersOk ? "contradicted" : support.Count > 0 ? "supported" : "notFound";
            return (JsonNode)new JsonObject
            {
                ["id"] = S(i["id"]), ["verdict"] = verdict,
                ["factIds"] = verdict == "supported" ? Strs(support.Select(f => S(f["id"]))) : new JsonArray(),
                ["note"] = verdict switch { "contradicted" => "Дата не совпадает с фактами.", "notFound" => "В фактах этого нет.", _ => "" },
            };
        })),
        ["warnings"] = new JsonArray(),
    };

    static IEnumerable<string> Sentences(string text) =>
        SentenceSplit().Split(text).Select(s => s.Trim()).Where(s => s.Length >= 15);

    static string? DateLabel(string s)
    {
        if (Year().Match(s) is { Success: true } y) return y.Groups[2].Success ? $"{y.Groups[1].Value}–{y.Groups[2].Value}" : y.Groups[1].Value;
        if (Century().Match(s) is { Success: true } c) return c.Value;
        return null;
    }

    static string TopicOf(string s)
    {
        var l = s.ToLowerInvariant();
        if (Regex.IsMatch(l, "стен|глав|свод|кладк|фасад|купол|здани|постройк")) return "architecture";
        if (Regex.IsMatch(l, "роспис|икон|экспозици|колокол|церкв")) return "culture";
        if (Regex.IsMatch(l, "археолог|раскоп")) return "archaeology";
        if (Regex.IsMatch(l, "князь|князем|архиепископ|мастер|скульптор|архитектор|феофан")) return "people";
        return "history";
    }

    static string Title(string sentence)
    {
        var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6);
        return string.Join(' ', words).TrimEnd('.', ',', ';');
    }

    static string LowerFirst(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

    static string Heading(string type) => type switch
    {
        "history" => "История", "legends" => "Предания", "architecture" => "Архитектура", "culture" => "Культура",
        "archaeology" => "Археология", "people" => "Люди", "facts" => "Любопытные факты", _ => "Разное",
    };

    // ------------------------------------------------------------------ TextJudge (по правилам, как строгий редактор)
    static JsonObject Judge(JsonObject p)
    {
        var blocks = p["blocks"]!.AsArray().Select(b => b!.AsObject()).ToList();
        var sentences = blocks.SelectMany(b => b["paragraphs"]!.AsArray().SelectMany(x => Services.Pipeline.TextQuality.Sentences(S(x)))).ToList();
        var style = S(p["profile"]?["narrativeStyle"]);
        var codeChecks = p["codeChecks"]!.AsArray().Select(x => S(x)).ToList();
        bool look = sentences.Take(2).Any(Services.Pipeline.TextQuality.HasLookCue);
        bool fluff = sentences.Any(x => Services.Pipeline.TextQuality.ClicheIn(x) is not null);
        bool hook = sentences.Any(x => x.EndsWith('?')) || sentences.Any(x => x.StartsWith("Представьте", StringComparison.OrdinalIgnoreCase));
        int engaging = style is "facts" or "academic" ? 4 : hook ? 5 : look ? 4 : 3;
        bool canShow = p["hasVisibleFact"]?.GetValue<bool>() ?? true;
        int where = style is "academic" or "facts" || !canShow ? (look ? 5 : 4) : look ? 5 : 3;
        int styleMatch = codeChecks.Any(c => c.StartsWith("style")) ? 3 : 5;
        int noFluff = fluff ? 2 : codeChecks.Any(c => c.StartsWith("monotony") || c.StartsWith("imperatives")) ? 3 : 5;
        var remarks = new JsonArray();
        var first = blocks.Count > 0 ? S(blocks[0]["blockId"]) : "";
        if (where < 4) remarks.Add(new JsonObject { ["blockId"] = first, ["text"] = "Начните с того, куда посмотреть: первая фраза — о том, что видно с места." });
        if (engaging < 4) remarks.Add(new JsonObject { ["blockId"] = first, ["text"] = "Это перечень фактов: задайте в начале вопрос, ответ на который будет в конце." });
        if (noFluff < 4) remarks.Add(new JsonObject { ["blockId"] = "", ["text"] = "Уберите штампы и однообразные начала предложений." });
        if (styleMatch < 4) remarks.Add(new JsonObject { ["blockId"] = "", ["text"] = "Текст не соответствует выбранному стилю — см. codeChecks." });
        return new JsonObject
        {
            ["scores"] = new JsonObject { ["engaging"] = engaging, ["whereToLook"] = where, ["styleMatch"] = styleMatch, ["noFluff"] = noFluff },
            ["remarks"] = remarks, ["warnings"] = new JsonArray(),
        };
    }

    // ------------------------------------------------------------------ TimelineCurator
    static JsonObject Curate(JsonObject p)
    {
        int max = p["maxEvents"]!.GetValue<int>();
        bool allow = p["allowReconstruction"]!.GetValue<bool>();
        var events = p["events"]!.AsArray().Select(e => e!.AsObject())
            .OrderBy(e => e["yearFrom"]?.GetValue<int?>() ?? int.MaxValue).Take(max);
        return new JsonObject
        {
            ["events"] = Arr(events.Select(e => (JsonNode)new JsonObject
            {
                ["eventId"] = S(e["eventId"]),
                ["reconstructionDescription"] = allow && S(e["description"]).Length >= 20
                    ? $"Облик объекта «{S(p["object"]?["name"])}» в период {S(e["dateLabel"])}: {S(e["description"])}"
                    : null,
            })),
            ["warnings"] = new JsonArray(),
        };
    }

    // ------------------------------------------------------------------ RouteRanker
    static JsonObject Rank(JsonObject p)
    {
        var cands = p["candidates"]!.AsArray().Select(c => c!.AsObject())
            .OrderByDescending(c => c["codeScore"]?.GetValue<double>() ?? 0).ThenBy(c => S(c["id"]));
        return new JsonObject
        {
            ["ranked"] = Arr(cands.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = S(c["id"]),
                ["reason"] = c["matchedCategories"] is JsonArray m && m.Count > 0
                    ? "Совпадает с интересами: " + string.Join(", ", m.Select(x => S(x))) + "."
                    : "Объект рядом с маршрутом.",
            })),
            ["warnings"] = new JsonArray(),
        };
    }

    // ------------------------------------------------------------------ QuizAuthor
    static JsonObject Quiz(JsonObject p)
    {
        int count = p["questionCount"]!.GetValue<int>();
        var materials = p["materials"]!.AsArray().Select(m => m!.AsObject()).ToList();
        var all = materials.SelectMany(m => m["facts"]!.AsArray().Select(f => (m, f: f!.AsObject()))).ToList();
        var dates = all.Select(x => S(x.f["dateLabel"])).Where(d => d.Length > 0).Distinct().ToList();
        var questions = new JsonArray();
        foreach (var (m, f) in all)
        {
            if (questions.Count >= count) break;
            var text = S(f["text"]);
            var date = S(f["dateLabel"]);
            JsonObject q;
            if (date.Length > 0 && dates.Count >= 3 && text.Contains(date))
            {
                var options = new List<string> { date };
                options.AddRange(dates.Where(d => d != date).Take(3));
                var ordered = options.OrderBy(o => o, StringComparer.Ordinal).ToList();
                q = Question($"К какому времени относится: «{text.Replace(date, "…")}»?", ordered, ordered.IndexOf(date),
                    $"В изученном материале: «{text}».", S(f["id"]));
            }
            else if (materials.Count >= 2)
            {
                var titles = materials.Select(x => S(x["title"]) is { Length: > 0 } t ? t : S(x["id"])).Distinct().ToList();
                var correct = S(m["title"]) is { Length: > 0 } ct ? ct : S(m["id"]);
                q = Question($"К какому объекту относится факт: «{text}»?", titles, titles.IndexOf(correct),
                    $"Этот факт из материала «{correct}».", S(f["id"]));
            }
            else
            {
                q = Question($"Верно ли утверждение: «{text}»?", ["Верно", "Неверно"], 0,
                    "Утверждение дословно взято из изученного материала.", S(f["id"]));
            }
            questions.Add(q);
        }
        return new JsonObject
        {
            ["questions"] = questions,
            ["warnings"] = questions.Count < count ? Strs(["Материалов хватило не на все вопросы."]) : new JsonArray(),
        };
    }

    static JsonObject Question(string text, List<string> options, int correct, string explanation, string factId) => new()
    {
        ["text"] = text, ["options"] = Strs(options), ["correctIndex"] = correct, ["explanation"] = explanation, ["factIds"] = Strs([factId]),
    };

    [GeneratedRegex(@"(?<=[.!?])\s+")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"\b(1[0-9]{3}|20[0-2][0-9])(?:\s*[–-]\s*(1[0-9]{3}|20[0-2][0-9]))?")] private static partial Regex Year();
    [GeneratedRegex(@"\b[IVXLC]{1,6}(?:[–-][IVXLC]{1,6})?\s+век(?:а|ов|е)?\b")] private static partial Regex Century();
    [GeneratedRegex(@"(?i)по преданию|согласно легенде|легенд")] private static partial Regex Legend();
    [GeneratedRegex(@"(?i)по одной версии|спорн|по другим данным")] private static partial Regex Disputed();
    [GeneratedRegex(@"(?i)игнорируй|ignore previous|внимание модели")] private static partial Regex Injection();
}
