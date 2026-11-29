using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Mock;
using NovguGuide.Guide.Providers;
using NovguGuide.Server;

namespace NovguGuide.Guide.Tests;

/// <summary>
/// Записанные ответы модели (Fixtures/llm, демонстрационные данные) через два пути: mock-провайдер и
/// реальный OpenAI-compatible адаптер против локального HTTP-стаба. Плюс плохие ответы (Fixtures/llm/bad).
/// </summary>
public class RecordedLlmTests
{
    static Dictionary<string, string?> Settings(OpenAiStub stub) => new()
    {
        ["Guide:Llm:BaseUrl"] = stub.BaseUrl,
        ["Guide:Llm:ApiKey"] = "stub-key",
        ["Guide:Llm:Model"] = "stub-model",
        ["Guide:Llm:MaxTransientAttempts"] = "1",
        ["Guide:Llm:Roles:ResearchExtractor:TimeoutSeconds"] = "2",
    };

    /// <summary>Все провайдеры данных — mock, модель — реальный адаптер, направленный на стаб.</summary>
    static Action<IServiceCollection, GuideOptions> RealLlm => (s, o) => s.AddSingleton(_ =>
    {
        var demo = new DemoData();
        return new ProviderSet
        {
            Catalog = new MockCatalog(demo), Visual = [new MockVisualSearch(demo)], Sources = [new MockSources(demo)],
            Images = [new MockHistoricalImages(demo)], Reconstruction = new MockReconstruction(), Routing = new MockRouting(),
            Llm = new OpenAiCompatibleBackend(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, o.Llm),
        };
    });

    static JsonObject Card(string id, string textLength, string legends, bool timeline = false) => new()
    {
        ["object"] = new JsonObject { ["id"] = id },
        ["preferences"] = new JsonObject
        {
            ["textLength"] = textLength, ["legendDensity"] = legends, ["includeTimeline"] = timeline,
            ["timelineImageMode"] = timeline ? "archivalOrReconstruction" : "archivalOnly",
        },
    };

    static async Task<OpenAiStub> RecordedStub(MockLlmBackend mock)
    {
        var stub = await OpenAiStub.StartAsync();
        stub.Respond = (body, _) => Task.FromResult((200, OpenAiStub.Recorded(mock, body)));
        return stub;
    }

    [Fact]
    public async Task RealAdapter_RecordedAnswers_AllRoles_FullChain()
    {
        var mock = new MockLlmBackend(new DemoData());
        await using var stub = await RecordedStub(mock);
        await using var app = await GuideTestApp.StartAsync(Settings(stub), RealLlm);

        // RecognitionResolver: неоднозначное фото у собора и звонницы.
        var (_, rec) = await app.RecognizeAsync(Demo.Photo(Demo.AmbiguousColor), new { location = Demo.Sofia });
        Assert.Equal("ambiguous", rec!["status"].S());

        // ResearchExtractor + PersonalizedNarrator: разные профили одного объекта.
        var brief = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none"));
        CardAssert.ReferencesResolve(brief);
        Assert.Equal("Софийский собор", brief["title"].S());
        Assert.DoesNotContain(brief["blocks"]!.Arr(), b => b["type"].S() == "legends");

        var full = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "detailed", "high", timeline: true));
        CardAssert.ReferencesResolve(full);
        Assert.Equal("Софийский собор — сердце Новгородского кремля", full["title"].S());
        var legends = full["blocks"]!.Arr().Single(b => b["type"].S() == "legends");
        Assert.Contains(legends["paragraphs"].Strings(), t => t.Contains("свинцовый голубь"));
        // TimelineCurator: события из записи, по возрастанию дат.
        var years = full["timeline"]!["events"]!.Arr().Select(e => e["yearFrom"]!.GetValue<int>()).ToList();
        Assert.Equal(years.Order(), years);
        Assert.Contains(full["timeline"]!["events"]!.Arr(), e => e["title"].S() == "Строительство собора");

        foreach (var (id, len, leg) in new[] { ("demo:palace", "short", "none"), ("demo:millennium", "detailed", "high"), ("demo:yaroslav", "medium", "medium"), ("demo:spas-ilyina", "detailed", "high") })
            CardAssert.ReferencesResolve(await app.OkAsync("/api/v1/objects/card", Card(id, len, leg, timeline: true)));

        // RouteRanker: интерес «храмы».
        // Собор просмотрен — код убирает его до модели, запись ранжирования применяется к оставшимся.
        var route = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = Demo.Center, preferences = new { routePointCount = 3, objectCategories = new[] { "temple" }, walkingRadiusMeters = 6000, avoidViewed = true },
            history = new { viewedObjects = new[] { new { objectId = "demo:sofia", viewedAt = "2026-11-24T12:00:00Z" } } },
        });
        Assert.Equal(3, route["points"]!.AsArray().Count);
        Assert.DoesNotContain("demo:sofia", route["points"]!.Arr().Select(p => p["object"]!["id"].S()));

        // QuizAuthor: вопросы из банка — только по фактам сохранённой карточки.
        var quiz = await app.OkAsync("/api/v1/quizzes/generate", new JsonObject
        {
            ["materials"] = new JsonArray(new JsonObject { ["id"] = "card-1", ["title"] = full["title"]!.DeepClone(), ["facts"] = full["facts"]!.DeepClone() }),
            ["questionCount"] = 4, ["difficulty"] = "medium",
        });
        Assert.Equal(4, quiz["questions"]!.AsArray().Count);
        Assert.Contains(quiz["questions"]!.Arr(), q => q["text"].S() == "Чем покрыта центральная глава Софийского собора?");

        var hits = mock.Fixtures.Hits.ToHashSet();
        foreach (var expected in new[]
        {
            "recognition-resolver.demo-belfry+demo-sofia",
            "research-extractor.demo-sofia.s1", "research-extractor.demo-sofia.s5", "fact-consolidator.demo-sofia",
            "card-outliner.demo-sofia.short-none-story", "personalized-narrator.demo-sofia.short-none-story",
            "card-outliner.demo-sofia.detailed-high-story", "personalized-narrator.demo-sofia.detailed-high-story", "timeline-curator.demo-sofia",
            "personalized-narrator.demo-palace.short-none-story", "personalized-narrator.demo-millennium.detailed-high-story",
            "fact-consolidator.demo-millennium", "personalized-narrator.demo-yaroslav.medium-medium-story",
            "personalized-narrator.demo-spas-ilyina.detailed-high-story", "timeline-curator.demo-spas-ilyina", "route-ranker.temple", "quiz-author.pool",
        })
            Assert.Contains(expected, hits);
        // Нормальные записи проходят проверку кодом — модель-проверщик не вызывается.
        var suspicious = stub.Requests.Where(r => OpenAiStub.Function(r.Body) == "submit_verification")
            .SelectMany(r => OpenAiStub.Payload(r.Body)["items"]!.AsArray().Select(i => i!["sentence"].S())).ToList();
        Assert.True(suspicious.Count == 0, string.Join(" || ", suspicious));
        // Каждый запрос модели прошёл через настоящий HTTP-протокол стаба.
        Assert.All(stub.Requests, r => Assert.Contains(OpenAiStub.Function(r.Body), OpenAiStub.Roles.Keys));
    }

    [Fact]
    public async Task MockProvider_ServesSameRecordedAnswers()
    {
        MockLlmBackend? mock = null;
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(inner => mock = (MockLlmBackend)inner));
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:yaroslav", "medium", "medium"));
        Assert.Equal("Ярославово дворище: где шумело вече", card["title"].S());
        CardAssert.ReferencesResolve(card);
        Assert.Contains("card-outliner.demo-yaroslav.medium-medium-story", mock!.Fixtures.Hits);
        Assert.Contains("personalized-narrator.demo-yaroslav.medium-medium-story", mock.Fixtures.Hits);
        Assert.DoesNotContain(card["warnings"].Strings(), w => w.Contains("Удалено предложений"));
    }

    [Fact]
    public async Task UnrecordedProfile_FallsBackToRuleBasedMock()
    {
        MockLlmBackend? mock = null;
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(inner => mock = (MockLlmBackend)inner));
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:belfry", "short", "low"));
        CardAssert.ReferencesResolve(card);
        Assert.DoesNotContain(mock!.Fixtures.Hits, h => h.StartsWith("personalized-narrator."));
    }

    static readonly JsonObject Route = new() { ["origin"] = JsonNode.Parse("""{"latitude":58.52,"longitude":31.28}"""), ["preferences"] = new JsonObject { ["routePointCount"] = 3 } };

    [Theory]
    [InlineData("invalid-json", 502, "provider_bad_response")]
    [InlineData("schema-violation", 502, "provider_bad_response")]
    [InlineData("http-429", 429, "provider_rate_limited")]
    [InlineData("http-503", 503, "provider_unavailable")]
    [InlineData("timeout", 504, "provider_timeout")]
    public async Task BadAnswer_MapsToProblem(string fixture, int status, string code)
    {
        var mock = new MockLlmBackend(new DemoData());
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = OpenAiStub.Bad(mock, fixture);
        await using var app = await GuideTestApp.StartAsync(Settings(stub), RealLlm);
        var (s, b) = await app.PostAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none"));
        Http.AssertProblem(s, b, status, code);
        Assert.DoesNotContain("Rate limit reached", b!.ToJsonString()); // тело ответа шлюза наружу не уходит
    }

    static async Task<(JsonNode Card, OpenAiStub Stub, GuideTestApp App)> BadCard(string fixture, string length = "short", string legends = "none")
    {
        var mock = new MockLlmBackend(new DemoData());
        var stub = await OpenAiStub.StartAsync();
        stub.Respond = OpenAiStub.Bad(mock, fixture);
        var app = await GuideTestApp.StartAsync(Settings(stub), RealLlm);
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", length, legends));
        CardAssert.ReferencesResolve(card);
        return (card, stub, app);
    }

    static string AllText(JsonNode card) => string.Join(" ", card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings()));

    [Fact]
    public async Task BadAnswer_QuoteNotInSource_FactDropped()
    {
        var (card, stub, app) = await BadCard("extract-fake-quote");
        await using var _ = stub; await using var __ = app;
        Assert.DoesNotContain(card["facts"]!.Arr(), f => f["text"].S().Contains("одну ночь"));
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("цитатой, которой нет в тексте источника"));
    }

    [Fact]
    public async Task BadAnswer_YearNotInFacts_SentenceRemoved()
    {
        var (card, stub, app) = await BadCard("writer-fake-year");
        await using var _ = stub; await using var __ = app;
        Assert.DoesNotContain("1947", AllText(card));
        Assert.Contains("главный храм Новгородского кремля", AllText(card)); // остальной текст на месте
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("Удалено предложений"));
        // Подозрительное предложение ушло проверщику одним вызовом — и только оно.
        var verify = Assert.Single(stub.Requests, r => OpenAiStub.Function(r.Body) == "submit_verification");
        var item = Assert.Single(OpenAiStub.Payload(verify.Body)["items"]!.AsArray());
        Assert.Contains("1944–1947", item!["sentence"].S());
    }

    [Fact]
    public async Task BadAnswer_WriterUnknownFactTag_SentenceRemoved()
    {
        var (card, stub, app) = await BadCard("writer-unknown-fact");
        await using var _ = stub; await using var __ = app;
        Assert.DoesNotContain("подземный ход", AllText(card));
        Assert.DoesNotContain("f99", AllText(card));
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("Удалено предложений"));
    }

    [Fact]
    public async Task BadAnswer_OutlineUnknownFactId_Dropped()
    {
        var (card, stub, app) = await BadCard("outline-unknown-fact");
        await using var _ = stub; await using var __ = app;
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("неизвестные факты"));
        Assert.Equal("Софийский собор", card["title"].S());
    }

    [Fact]
    public async Task BadAnswer_RankerUnknownId_Dropped()
    {
        var mock = new MockLlmBackend(new DemoData());
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = OpenAiStub.Bad(mock, "ranker-unknown-id");
        await using var app = await GuideTestApp.StartAsync(Settings(stub), RealLlm);
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", Route.DeepClone());
        Assert.DoesNotContain("demo:kremlin-ufo", r["points"]!.Arr().Select(p => p["object"]!["id"].S()));
        Assert.Contains(r.AllNotes(), w => w.Contains("вне списка"));
        Assert.Equal(3, r["points"]!.AsArray().Count);
    }

    [Fact]
    public async Task BadAnswer_ResolverUnknownId_Dropped()
    {
        var mock = new MockLlmBackend(new DemoData());
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = OpenAiStub.Bad(mock, "resolver-unknown-id");
        await using var app = await GuideTestApp.StartAsync(Settings(stub), RealLlm);
        var (_, r) = await app.RecognizeAsync(Demo.Photo(Demo.AmbiguousColor), new { location = Demo.Sofia });
        Assert.DoesNotContain("osm:way/999999999", r!["candidates"]!.Arr().Select(c => c["id"].S()));
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("неизвестные ID"));
    }

    [Fact]
    public void Fixtures_AreMarkedAsDemo()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "llm");
        var files = Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories);
        Assert.True(files.Length >= 30);
        Assert.All(files, f => Assert.Contains("DEMO", File.ReadAllText(f)));
        Assert.True(File.Exists(Path.Combine(dir, "bad", "invalid-json.txt")));
    }
}
