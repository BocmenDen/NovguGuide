using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services.Pipeline;

/// <summary>Замечание к тексту: что не так, в каком блоке; <see cref="NeedsRewrite"/> — повод для одного повтора.</summary>
public sealed record QualityIssue(string Code, string Detail, string? BlockId = null, bool NeedsRewrite = true);

/// <summary>
/// §3 плана, контроль качества кодом: «вода» (стоп-лист штампов), доля императивов ≤ 30%, нет трёх подряд предложений
/// одной структуры, длина ≤ бюджета, абзацы по 2–4 предложения, «сначала показ», соответствие стилю (для детей — не
/// больше одной даты и есть задание; «коротко по делу» — без риторических вопросов).
/// </summary>
public static partial class TextQuality
{
    public static readonly string[] Cliches =
    [
        "уникальный памятник", "является одним из", "является одной из", "является одним из самых", "поражает воображение",
        "неотъемлемая часть", "неотъемлемой частью", "не оставит равнодушным", "по праву считается", "жемчужина",
        "богатая история", "богатую историю", "настоящий шедевр", "стоит отметить", "следует отметить", "интересно отметить",
        "овеян легендами", "дух захватывает",
    ];

    public const double MaxImperativeShare = 0.30;

    public static List<string> Sentences(string paragraph) =>
        SentenceSplit().Split(paragraph.Trim()).Where(s => s.Trim().Length > 0).Select(s => s.Trim()).ToList();

    public static bool IsImperative(string sentence)
    {
        var first = FirstWord(sentence);
        return first is "давайте" or "пойдём" or "идём" or "пройдём" || (first.Length >= 5 && (first.EndsWith("ите") || first.EndsWith("йте")));
    }

    public static string FirstWord(string sentence) =>
        Word().Match(sentence) is { Success: true } m ? m.Value.ToLowerInvariant() : "";

    public static bool HasLookCue(string s) => LookCue().IsMatch(s);
    public static bool HasTask(string s) => Task().IsMatch(s);
    public static int DateMentions(string s) => Year().Matches(s).Count + PipelineText.Centuries(s).Count();
    public static string? ClicheIn(string s) => Cliches.FirstOrDefault(c => s.Contains(c, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ритм кодом, без новых слов: абзац длиннее четырёх предложений или со вторым обращением-императивом разбивается
    /// (по 2–4 предложения, не больше одного императива в абзаце).
    /// </summary>
    public static void Normalize(List<CardBlock> blocks)
    {
        foreach (var b in blocks)
        {
            var result = new List<string>();
            foreach (var p in b.Paragraphs)
            {
                var cur = new List<string>();
                foreach (var s in Sentences(p))
                {
                    bool full = cur.Count >= 4 || (cur.Count >= 1 && IsImperative(s) && cur.Any(IsImperative));
                    if (full) { result.Add(string.Join(' ', cur)); cur = []; }
                    cur.Add(s);
                }
                if (cur.Count == 1 && result.Count > 0 && Sentences(result[^1]).Count < 4 && !(IsImperative(cur[0]) && Sentences(result[^1]).Any(IsImperative)))
                    result[^1] += " " + cur[0];
                else if (cur.Count > 0) result.Add(string.Join(' ', cur));
            }
            b.Paragraphs = result;
        }
    }

    /// <summary>Проверить блоки карточки. <paramref name="hasVisibleFact"/> — есть ли что показать с места.</summary>
    public static List<QualityIssue> Check(IReadOnlyList<CardBlock> blocks, Preferences prefs, int budgetWords, bool hasVisibleFact)
    {
        var issues = new List<QualityIssue>();
        var all = blocks.SelectMany(b => b.Paragraphs.SelectMany(Sentences).Select(s => (Block: b.Id, S: s))).ToList();
        if (all.Count == 0) return issues;

        foreach (var (block, s) in all)
            if (ClicheIn(s) is { } c) issues.Add(new("cliche", $"штамп «{c}»: «{Short(s)}» — замените конкретной деталью из фактов или уберите", block));

        int imperatives = all.Count(x => IsImperative(x.S));
        if (all.Count >= 4 && imperatives > Math.Max(1, MaxImperativeShare * all.Count))
            issues.Add(new("imperatives", $"обращений-императивов {imperatives} из {all.Count} предложений (не больше 30%, не больше одного на абзац)"));
        foreach (var b in blocks)
            foreach (var p in b.Paragraphs)
            {
                var ss = Sentences(p);
                if (ss.Count(IsImperative) > 1) issues.Add(new("imperatives", $"в абзаце больше одного императива: «{Short(p)}»", b.Id));
                if (ss.Count > 5) issues.Add(new("rhythm", $"абзац из {ss.Count} предложений — разбейте на абзацы по 2–4", b.Id));
            }

        for (int i = 2; i < all.Count; i++)
        {
            var w = FirstWord(all[i].S);
            if (w.Length > 0 && w == FirstWord(all[i - 1].S) && w == FirstWord(all[i - 2].S))
            {
                issues.Add(new("monotony", $"три предложения подряд начинаются с «{w}»: «{Short(all[i].S)}»", all[i].Block));
                i += 2;
            }
        }

        int words = blocks.Sum(b => b.Paragraphs.Sum(PipelineText.WordCount));
        if (words > budgetWords * 1.1) issues.Add(new("length", $"{words} слов при потолке {budgetWords}: сократите, оставив самое интересное"));

        bool showStyle = prefs.NarrativeStyle is NarrativeStyle.Story or NarrativeStyle.Kids;
        if (showStyle && hasVisibleFact && !all.Take(2).Any(x => HasLookCue(x.S)))
            issues.Add(new("showFirst", "карточка не начинается с показа: первая фраза должна сказать, куда посмотреть (факт visible)", blocks[0].Id));

        if (prefs.NarrativeStyle == NarrativeStyle.Kids)
        {
            int dates = all.Sum(x => DateMentions(x.S));
            if (dates > 1) issues.Add(new("style", $"для детей — не больше одной даты, сейчас {dates}"));
            if (!all.Any(x => HasTask(x.S))) issues.Add(new("style", "для детей нужно хотя бы одно задание «найди / сосчитай»"));
        }
        if (prefs.NarrativeStyle == NarrativeStyle.Facts && all.Any(x => x.S.TrimEnd().EndsWith('?')))
            issues.Add(new("style", "в стиле «коротко по делу» нет риторических вопросов", NeedsRewrite: false));
        return issues;
    }

    /// <summary>
    /// Последний шаг (после единственного повтора): то, что безопасно исправить кодом, — убрать предложения со штампами и
    /// риторические вопросы в стиле «по делу». Новых слов код не пишет.
    /// </summary>
    public static int Strip(List<CardBlock> blocks, Preferences prefs)
    {
        int removed = 0;
        foreach (var b in blocks)
        {
            b.Paragraphs = b.Paragraphs.Select(p =>
            {
                var keep = Sentences(p).Where(s =>
                {
                    bool drop = ClicheIn(s) is not null || (prefs.NarrativeStyle == NarrativeStyle.Facts && s.TrimEnd().EndsWith('?'));
                    if (drop) removed++;
                    return !drop;
                });
                return string.Join(' ', keep);
            }).Where(p => p.Length > 0).ToList();
        }
        blocks.RemoveAll(b => b.Paragraphs.Count == 0);
        return removed;
    }

    static string Short(string s) => s.Length <= 70 ? s : s[..70] + "…";

    [GeneratedRegex(@"(?<=[.!?…])\s+")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"[\p{L}-]+")] private static partial Regex Word();
    [GeneratedRegex(@"(?i)посмотрите|взгляните|взглядом|встаньте|перед вами|над вами|видите|видно|увидеть|увидите|обратите внимание|поднимите|присмотритесь|слева|справа|напротив|у входа|найдите|оглянитесь|подойдите|отойдите|обойдите|осмотр|смотреть|смотри|посмотри|видишь")] private static partial Regex LookCue();
    [GeneratedRegex(@"(?i)\b(найди|найдите|сосчитай|сосчитайте|посчитай|посчитайте|отыщи|отыщите|угадай|угадайте|попробуй|попробуйте|сравни|сравните|рассмотри|рассмотрите)\b")] private static partial Regex Task();
    [GeneratedRegex(@"\b(1[0-9]{3}|20[0-2][0-9])\b")] private static partial Regex Year();
}

/// <summary>Оценка судьи по рубрике §3 (1–5).</summary>
public sealed record JudgeScores(int Engaging, int WhereToLook, int StyleMatch, int NoFluff)
{
    public int Min => new[] { Engaging, WhereToLook, StyleMatch, NoFluff }.Min();
}

public sealed record JudgeResult(JudgeScores Scores, List<QualityIssue> Remarks);

/// <summary>
/// LLM-судья (<see cref="LlmRole.TextJudge"/>): один вызов на карточку, рубрика 1–5 — вовлекает? понятно, куда смотреть?
/// соответствует стилю? нет ли «воды»? Факты судья не проверяет (это делает <see cref="VerificationStage"/>).
/// </summary>
public sealed class JudgeStage(GuideLlm llm)
{
    public const string FunctionName = "submit_judgement";

    public async Task<JudgeResult> RunAsync(ObjectRef obj, IReadOnlyList<CardBlock> blocks, Preferences prefs, int budgetWords,
        IReadOnlyList<QualityIssue> codeIssues, bool hasVisibleFact, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["object"] = CardPayload.Object(obj),
            ["profile"] = CardPayload.Profile(prefs),
            ["styleCard"] = StyleCards.For(prefs.NarrativeStyle, prefs.Complexity),
            ["budgetWords"] = budgetWords,
            ["hasVisibleFact"] = hasVisibleFact,
            ["blocks"] = new JsonArray(blocks.Select(b => (JsonNode)new JsonObject
            {
                ["blockId"] = b.Id, ["heading"] = b.Heading,
                ["paragraphs"] = new JsonArray(b.Paragraphs.Select(p => (JsonNode)p).ToArray()),
            }).ToArray()),
            ["codeChecks"] = new JsonArray(codeIssues.Select(i => (JsonNode)$"{i.Code}: {i.Detail}").ToArray()),
        };
        var r = await llm.RunAsync(Prompts.Task(LlmRole.TextJudge, FunctionName, RoleSchemas.TextJudge(), payload), ct);
        var s = r["scores"]!;
        int G(string k) => Math.Clamp(s[k]!.GetValue<int>(), 1, 5);
        var ids = blocks.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var remarks = r["remarks"]!.AsArray().Select(x =>
        {
            var id = x!["blockId"]?.GetValue<string>();
            return new QualityIssue("judge", x["text"]!.GetValue<string>().Trim(), id is not null && ids.Contains(id) ? id : null);
        }).Where(x => x.Detail.Length > 0).ToList();
        return new JudgeResult(new JudgeScores(G("engaging"), G("whereToLook"), G("styleMatch"), G("noFluff")), remarks);
    }
}
