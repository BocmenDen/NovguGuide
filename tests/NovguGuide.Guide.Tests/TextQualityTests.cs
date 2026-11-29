using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services.Pipeline;
using NovguGuide.Server;

namespace NovguGuide.Guide.Tests;

/// <summary>§3 и §4.3 плана: приёмы в тексте, проверки кодом, LLM-судья и один повтор.</summary>
public class TextQualityTests
{
    static CardBlock Block(string id, params string[] paragraphs) => new() { Id = id, Heading = id, Paragraphs = [.. paragraphs] };
    static Preferences Prefs(NarrativeStyle s) => new() { NarrativeStyle = s };

    [Fact]
    public void Code_FindsFluff_Imperatives_Monotony_Length()
    {
        var blocks = new List<CardBlock>
        {
            Block("b1",
                "Посмотрите на собор. Обратите внимание на главы. Представьте стройку. Найдите крест.",
                "Собор является одним из древнейших. Собор построен из камня. Собор поражает воображение."),
        };
        var issues = TextQuality.Check(blocks, Prefs(NarrativeStyle.Story), budgetWords: 10, hasVisibleFact: true);
        var codes = issues.Select(i => i.Code).ToList();
        Assert.Contains("cliche", codes);
        Assert.Contains("imperatives", codes);
        Assert.Contains("monotony", codes);
        Assert.Contains("length", codes);
        Assert.DoesNotContain("showFirst", codes); // начинается с показа
    }

    [Fact]
    public void Code_StyleRules_KidsAndFacts()
    {
        var kids = TextQuality.Check([Block("b1", "Собор построили в 1045 году. Его освятили в 1050 году.")], Prefs(NarrativeStyle.Kids), 200, false);
        Assert.Contains(kids, i => i.Code == "style" && i.Detail.Contains("одной даты"));
        Assert.Contains(kids, i => i.Code == "style" && i.Detail.Contains("задание"));

        var facts = new List<CardBlock> { Block("b1", "Почему глава золотая? Глава покрыта золочёной медью.") };
        Assert.Contains(TextQuality.Check(facts, Prefs(NarrativeStyle.Facts), 200, false), i => i.Code == "style");
        Assert.Equal(1, TextQuality.Strip(facts, Prefs(NarrativeStyle.Facts)));
        Assert.Equal("Глава покрыта золочёной медью.", facts[0].Paragraphs[0]);
    }

    [Fact]
    public void Normalize_SplitsLongParagraphs_WithoutChangingWords()
    {
        var text = "Раз. Два. Посмотрите вверх. Три. Обратите внимание на окна. Четыре. Пять.";
        var blocks = new List<CardBlock> { Block("b1", text) };
        TextQuality.Normalize(blocks);
        Assert.True(blocks[0].Paragraphs.Count >= 2);
        Assert.Equal(text, string.Join(" ", blocks[0].Paragraphs));
        Assert.All(blocks[0].Paragraphs, p => Assert.True(TextQuality.Sentences(p).Count(TextQuality.IsImperative) <= 1));
        Assert.DoesNotContain(TextQuality.Check(blocks, Prefs(NarrativeStyle.Story), 200, false), i => i.Code == "rhythm");
    }

    [Fact]
    public void ShortAddress_NeedsNoFactTag_ButClaimsDo()
    {
        Assert.True(PipelineText.IsAddress("Посмотрите вверх."));
        Assert.True(PipelineText.IsAddress("Найдите её на фасаде!"));
        Assert.False(PipelineText.IsAddress("Посмотрите: собор построили в 1045 году."));       // число — это сведение
        Assert.False(PipelineText.IsAddress("Посмотрите, здесь венчался Александр Невский.")); // имя — это сведение
        Assert.False(PipelineText.IsAddress("Собор очень древний."));
    }

    static async Task<(GuideTestApp App, CountingLlm Llm)> StartAsync(Func<ILlmBackend, ILlmBackend>? wrap = null, IDictionary<string, string?>? settings = null)
    {
        CountingLlm? llm = null;
        var app = await GuideTestApp.StartAsync(settings, Faults.WithLlm(inner => llm = new CountingLlm(wrap is null ? inner : wrap(inner))));
        app.App.Services.GetService(typeof(ProviderSet)); // создать обёртку LLM заранее
        return (app, llm!);
    }

    static object Card(string id, string length, string legends, string style) =>
        new { @object = new { id }, preferences = new { textLength = length, legendDensity = legends, narrativeStyle = style } };

    static string Text(System.Text.Json.Nodes.JsonNode card) =>
        string.Join(" ", card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings()));

    [Fact]
    public async Task RecordedCard_StartsWithShow_JudgeScores_NoRewrite()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card?diagnostics=true", Card("demo:sofia", "short", "none", "story"));
        var q = card["quality"]!;
        Assert.Empty(q["issues"]!.AsArray());
        Assert.False(q["rewritten"]!.GetValue<bool>());
        Assert.All(q["judge"]!.AsObject(), kv => Assert.True(kv.Value!.GetValue<int>() >= 4, kv.Key));
        Assert.True(TextQuality.HasLookCue(card["blocks"]![0]!["paragraphs"]![0].S()));
        Assert.Equal(1, llm.Count(LlmRole.TextJudge));
        Assert.Equal(1, llm.Count(LlmRole.PersonalizedNarrator));
        Assert.NotNull(card["diagnostics"]!["service"]!["textQuality"]);
    }

    [Fact]
    public async Task KidsStyle_HasTask_AndKidsStyleCard()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card", new { @object = new { id = "demo:sofia" }, preferences = new { withKids = true, timeBudgetMinutes = 60, legendDensity = "none" } });
        var narrator = llm.Calls.First(c => c.Role == LlmRole.PersonalizedNarrator);
        Assert.Equal("kids", narrator.Payload["styleCard"]!["narrativeStyle"].S());
        Assert.True(TextQuality.HasTask(Text(card)), Text(card));
        Assert.DoesNotContain(card["quality"]!["issues"].Strings(), i => i.StartsWith("style") && i.Contains("задание"));
    }

    [Fact]
    public async Task LowJudgeScore_OneRewrite_WithJudgeRemarks_ThenHonestWarning()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:palace", "short", "none", "academic"));
        Assert.Equal(2, llm.Count(LlmRole.PersonalizedNarrator)); // один повтор, не больше
        Assert.Equal(2, llm.Count(LlmRole.TextJudge));            // повторная оценка
        var rewrite = llm.Calls.Last(c => c.Role == LlmRole.PersonalizedNarrator);
        Assert.Contains(rewrite.Payload["revision"]!["problems"].Strings(), p => p.Contains("атрибуции"));
        Assert.True(card["quality"]!["rewritten"]!.GetValue<bool>());
        // Записанный судья строг и после повтора — карточка отдаётся с честным предупреждением, без бесконечных повторов.
        Assert.Contains(card["warnings"].Strings(), w => w.StartsWith("Оценка текста судьёй ниже 4"));
    }

    [Fact]
    public async Task ClicheInFirstDraft_RewrittenOnce_AndGone()
    {
        int calls = 0;
        var (app, llm) = await StartAsync(inner => new FaultyLlm(inner, LlmRole.PersonalizedNarrator, (json, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                var p = json["blocks"]![0]!["paragraphs"]!.AsArray();
                p.Add("Собор является одним из уникальных памятников [f1].");
            }
            return json;
        }));
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none", "story"));
        Assert.Equal(2, llm.Count(LlmRole.PersonalizedNarrator));
        Assert.DoesNotContain("является одним из", Text(card));
        Assert.True(card["quality"]!["rewritten"]!.GetValue<bool>());
        Assert.Empty(card["quality"]!["issues"]!.AsArray());
    }

    [Fact]
    public async Task JudgeOff_ByConfig_NoJudgeCall()
    {
        var (app, llm) = await StartAsync(settings: new Dictionary<string, string?> { ["Guide:Quality:Judge"] = "false" });
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none", "story"));
        Assert.Equal(0, llm.Count(LlmRole.TextJudge));
        Assert.Null(card["quality"]!["judge"]);
    }

    [Fact]
    public async Task Route_Transitions_ByCode_AndNoRankerInNewMode()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var r = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = new { latitude = 58.5225, longitude = 31.2700 },
            preferences = new { transport = "walk", timeBudgetMinutes = 60 },
        });
        Assert.Equal(0, llm.Count(LlmRole.RouteRanker));
        var points = r["points"]!.Arr().ToList();
        Assert.StartsWith("От старта", points[0]["transition"].S());
        Assert.All(points, p => Assert.Contains(p["object"]!["name"].S(), p["transition"].S()));
    }
}
