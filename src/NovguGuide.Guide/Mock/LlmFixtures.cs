using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Mock;

/// <summary>
/// Записанные ответы модели (Fixtures/llm): ответы, написанные «за LLM» по реальным промптам сервиса для демо-объектов
/// и профилей. Используются mock-бэкендом и HTTP-стабом OpenAI-compatible API в тестах.
/// <para>
/// ID в запросах модели короткие и зависят от отбора (f1…, g1…), поэтому fixtures ссылаются устойчиво:
/// <c>~начало текста</c> факта или <c>[~начало текста]</c> в метке предложения. Fixture применяется, только если ВСЕ
/// его ссылки разрешаются в данных этого запроса (как у модели, которая видит лишь переданное); иначе — null, и mock
/// строит ответ правилами. Все fixtures — демонстрационные, не проверенные материалы.
/// </para>
/// </summary>
public sealed partial class LlmFixtures(string dir)
{
    /// <summary>Имена применённых fixture-файлов (для тестов: ответ действительно взят из записи).</summary>
    public ConcurrentQueue<string> Hits { get; } = new();

    public JsonObject? TryAnswer(LlmRole role, JsonObject p)
    {
        var name = NameFor(role, p);
        if (name is null || Load(name) is not { } file) return null;
        if (role == LlmRole.ResearchExtractor && file.Meta["_documentTitle"]?.GetValue<string>() is { } title && title != S(p["document"]?["title"])) return null;
        var answer = Apply(role, p, file.Json);
        if (answer is not null) Hits.Enqueue(name);
        return answer;
    }

    /// <summary>Подставить ссылки fixture (своего или «плохого») под ID конкретного запроса. null — ссылки не разрешились.</summary>
    public JsonObject? Apply(LlmRole role, JsonObject p, JsonObject fx) => role switch
    {
        LlmRole.FactConsolidator => Consolidator(p, fx),
        LlmRole.CardOutliner => Outliner(p, fx),
        LlmRole.PersonalizedNarrator => Writer(p, fx),
        LlmRole.FactVerifier => Verifier(p, fx),
        LlmRole.TimelineCurator => Curator(p, fx),
        LlmRole.RouteRanker => Ranker(p, fx),
        LlmRole.RecognitionResolver => Resolver(p, fx),
        LlmRole.QuizAuthor => Quiz(p, fx),
        _ => fx,
    };

    static string? NameFor(LlmRole role, JsonObject p)
    {
        string Obj() => Key(S(p["object"]?["id"]));
        string Profile() => $"{S(p["profile"]?["textLength"])}-{S(p["profile"]?["legendDensity"])}-{S(p["profile"]?["narrativeStyle"])}";
        return role switch
        {
            LlmRole.ResearchExtractor => $"research-extractor.{Obj()}.{S(p["document"]?["id"])}" +
                                         (p["document"]?["chunks"]?.GetValue<int>() is > 1 ? $".c{p["document"]!["chunk"]}" : ""),
            LlmRole.FactConsolidator => $"fact-consolidator.{Obj()}",
            LlmRole.CardOutliner => $"card-outliner.{Obj()}.{Profile()}",
            LlmRole.PersonalizedNarrator => $"personalized-narrator.{Obj()}.{Profile()}",
            LlmRole.FactVerifier => "fact-verifier.pool",
            LlmRole.TimelineCurator => $"timeline-curator.{Obj()}",
            LlmRole.RouteRanker => "route-ranker." + RankerKey(p),
            LlmRole.RecognitionResolver => "recognition-resolver." + string.Join('+', p["candidates"]!.AsArray().Select(c => Key(S(c!["id"]))).Order(StringComparer.Ordinal)),
            LlmRole.QuizAuthor => "quiz-author.pool",
            LlmRole.TextJudge => $"text-judge.{Obj()}.{Profile()}",
            _ => null,
        };
    }

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToString() ?? "";
    static string Key(string id) => id.Replace(':', '-');

    sealed record FixtureFile(JsonObject Json, JsonObject Meta);

    FixtureFile? Load(string name)
    {
        var path = Path.Combine(dir, name + ".json");
        if (!File.Exists(path)) return null;
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var meta = new JsonObject();
        foreach (var k in json.Select(kv => kv.Key).Where(k => k.StartsWith('_')).ToList())
        {
            meta[k] = json[k]?.DeepClone();
            json.Remove(k);
        }
        return new FixtureFile(json, meta);
    }

    /// <summary>«~префикс» → ID элемента, чей текст начинается с префикса; иначе точное совпадение ID; иначе null.</summary>
    static string? Ref(string r, IReadOnlyList<(string Id, string Text)> items) =>
        r.StartsWith('~')
            ? items.FirstOrDefault(i => i.Text.StartsWith(r[1..], StringComparison.Ordinal)).Id
            : items.Any(i => i.Id == r) ? r : null;

    /// <summary>Метки «[~префикс]» в тексте → «[fN]». Неразрешимая метка → null; обычные [fN] остаются как есть.</summary>
    static string? Tags(string text, IReadOnlyList<(string Id, string Text)> facts)
    {
        bool ok = true;
        var result = TildeTag().Replace(text, m =>
        {
            var id = Ref("~" + m.Groups[1].Value, facts);
            ok &= id is not null;
            return $"[{id}]";
        });
        return ok ? result : null;
    }

    static List<(string Id, string Text)> Facts(JsonNode? arr) =>
        (arr as JsonArray ?? []).Select(f => (S(f!["id"]), S(f["text"]))).ToList();

    // FactConsolidator: группы ищутся по началу текста любого из их фактов.
    static JsonObject? Consolidator(JsonObject p, JsonObject fx)
    {
        var answers = new JsonArray();
        foreach (var g in p["groups"]!.AsArray())
        {
            var texts = g!["facts"]!.AsArray().Select(f => S(f!["text"])).ToList();
            var hit = fx["groups"]!.AsArray().FirstOrDefault(e => S(e!["groupRef"]) is var r && texts.Any(t => t.StartsWith(r.TrimStart('~'), StringComparison.Ordinal)));
            if (hit is null) return null;
            answers.Add(new JsonObject
            {
                ["groupId"] = S(g["groupId"]), ["conflict"] = hit["conflict"]!.DeepClone(), ["text"] = hit["text"]!.DeepClone(), ["dateLabel"] = hit["dateLabel"]?.DeepClone(),
            });
        }
        return new JsonObject { ["groups"] = answers, ["warnings"] = fx["warnings"]?.DeepClone() ?? new JsonArray() };
    }

    static JsonObject? Outliner(JsonObject p, JsonObject fx)
    {
        var facts = Facts(p["facts"]);
        if (Tags(S(fx["summary"]), facts) is not { } summary) return null;
        var blocks = new JsonArray();
        foreach (var b in fx["blocks"]!.AsArray())
        {
            var ids = b!["factIds"]!.AsArray().Select(x => Ref(S(x), facts) ?? (S(x).StartsWith('~') ? null : S(x))).ToList();
            if (ids.Any(i => i is null)) return null;
            blocks.Add(new JsonObject
            {
                ["type"] = b["type"]!.DeepClone(), ["heading"] = b["heading"]!.DeepClone(),
                ["factIds"] = new JsonArray(ids.Select(i => (JsonNode)i!).ToArray()), ["targetWords"] = b["targetWords"]!.DeepClone(),
            });
        }
        return new JsonObject { ["title"] = fx["title"]!.DeepClone(), ["summary"] = summary, ["blocks"] = blocks, ["warnings"] = fx["warnings"]?.DeepClone() ?? new JsonArray() };
    }

    // Тексты блоков: блок запроса ищется по заголовку; метки — по фактам этого блока.
    static JsonObject? Writer(JsonObject p, JsonObject fx)
    {
        var result = new JsonArray();
        foreach (var b in p["blocks"]!.AsArray())
        {
            var hit = fx["blocks"]!.AsArray().FirstOrDefault(x => S(x!["heading"]) == S(b!["heading"]));
            if (hit is null) return null;
            var facts = Facts(b!["facts"]);
            var paragraphs = hit["paragraphs"]!.AsArray().Select(x => Tags(S(x), facts)).ToList();
            if (paragraphs.Any(x => x is null)) return null;
            result.Add(new JsonObject { ["blockId"] = S(b["blockId"]), ["paragraphs"] = new JsonArray(paragraphs.Select(x => (JsonNode)x!).ToArray()) });
        }
        return new JsonObject { ["blocks"] = result, ["warnings"] = fx["warnings"]?.DeepClone() ?? new JsonArray() };
    }

    // Проверка: вердикт по началу предложения; без записи — null (mock проверит правилами).
    static JsonObject? Verifier(JsonObject p, JsonObject fx)
    {
        var results = new JsonArray();
        foreach (var i in p["items"]!.AsArray())
        {
            var sentence = S(i!["sentence"]);
            var hit = fx["items"]!.AsArray().FirstOrDefault(x => sentence.StartsWith(S(x!["sentence"]).TrimStart('~'), StringComparison.Ordinal));
            if (hit is null) return null;
            var verdict = S(hit["verdict"]);
            results.Add(new JsonObject
            {
                ["id"] = S(i["id"]), ["verdict"] = verdict,
                ["factIds"] = verdict == "supported" ? new JsonArray(Facts(i["facts"]).Select(f => (JsonNode)f.Id).ToArray()) : new JsonArray(),
                ["note"] = hit["note"]?.DeepClone() ?? "",
            });
        }
        return new JsonObject { ["results"] = results, ["warnings"] = new JsonArray() };
    }

    // TimelineCurator: порядок в fixture — приоритет событий; maxEvents и разрешение реконструкции — из запроса.
    static JsonObject? Curator(JsonObject p, JsonObject fx)
    {
        var events = p["events"]!.AsArray().Select(e => (S(e!["eventId"]), S(e["title"]))).ToList();
        int max = p["maxEvents"]!.GetValue<int>();
        bool allow = p["allowReconstruction"]!.GetValue<bool>();
        var result = new JsonArray();
        foreach (var e in fx["events"]!.AsArray())
        {
            if (Ref(S(e!["eventRef"]), events) is not { } id) continue; // событие могло не пройти сведение — пропускаем
            if (result.Count >= max) break;
            result.Add(new JsonObject { ["eventId"] = id, ["reconstructionDescription"] = allow ? e["reconstructionDescription"]?.DeepClone() : null });
        }
        return result.Count == 0 ? null : new JsonObject { ["events"] = result, ["warnings"] = fx["warnings"]?.DeepClone() ?? new JsonArray() };
    }

    static string RankerKey(JsonObject p)
    {
        var cats = p["preferences"]!["objectCategories"]!.AsArray().Select(c => S(c)).Order(StringComparer.Ordinal).ToList();
        return cats.Count == 0 ? "any" : string.Join('+', cats);
    }

    // RouteRanker: модель возвращает только переданных кандидатов; fixture должен покрывать всех.
    static JsonObject? Ranker(JsonObject p, JsonObject fx)
    {
        var candidates = p["candidates"]!.AsArray().Select(c => S(c!["id"])).ToHashSet();
        var ranked = fx["ranked"]!.AsArray().Where(r => candidates.Contains(S(r!["id"]))).Select(r => r!.DeepClone()).ToArray();
        if (ranked.Length != candidates.Count) return null;
        return new JsonObject { ["ranked"] = new JsonArray(ranked), ["warnings"] = fx["warnings"]?.DeepClone() ?? new JsonArray() };
    }

    static JsonObject? Resolver(JsonObject p, JsonObject fx)
    {
        var ids = p["candidates"]!.AsArray().Select(c => S(c!["id"])).ToHashSet();
        return fx["candidates"]!.AsArray().All(c => ids.Contains(S(c!["id"]))) ? fx.DeepClone().AsObject() : null;
    }

    // QuizAuthor: общий банк вопросов; берутся те, чьи факты есть в materials, сначала нужной сложности.
    static JsonObject? Quiz(JsonObject p, JsonObject fx)
    {
        var facts = p["materials"]!.AsArray().SelectMany(m => m!["facts"]!.AsArray()).Select(f => (S(f!["id"]), S(f["text"]))).ToList();
        int count = p["questionCount"]!.GetValue<int>();
        var difficulty = S(p["difficulty"]);
        var usable = new List<(JsonObject Q, bool Match)>();
        foreach (var q in fx["questions"]!.AsArray().Select(q => q!.AsObject()))
        {
            var ids = q["factRefs"]!.AsArray().Select(r => Ref(S(r), facts)).ToList();
            if (ids.Count == 0 || ids.Any(i => i is null)) continue;
            usable.Add((new JsonObject
            {
                ["text"] = q["text"]!.DeepClone(), ["options"] = q["options"]!.DeepClone(), ["correctIndex"] = q["correctIndex"]!.DeepClone(),
                ["explanation"] = q["explanation"]!.DeepClone(), ["factIds"] = new JsonArray(ids.Distinct().Select(i => (JsonNode)i!).ToArray()),
            }, S(q["difficulty"]) == difficulty));
        }
        if (usable.Count == 0) return null;
        var chosen = usable.Where(u => u.Match).Concat(usable.Where(u => !u.Match)).Take(count).Select(u => (JsonNode)u.Q).ToArray();
        var warnings = new JsonArray();
        if (chosen.Length < count) warnings.Add("Изученных фактов хватило не на все вопросы.");
        return new JsonObject { ["questions"] = new JsonArray(chosen), ["warnings"] = warnings };
    }

    /// <summary>Плохой ответ модели для негативных тестов: Fixtures/llm/bad/{name}.json (или .txt — сырой текст).</summary>
    public string? Bad(string name)
    {
        foreach (var ext in new[] { ".json", ".txt" })
        {
            var path = Path.Combine(dir, "bad", name + ext);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        return null;
    }

    [GeneratedRegex(@"\[~([^\]]+)\]")] private static partial Regex TildeTag();
}
