using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>Общие проверки целостности карточки: блоки → факты → источники.</summary>
public static class CardAssert
{
    public static void ReferencesResolve(JsonNode card)
    {
        var facts = card["facts"]!.Arr().ToDictionary(f => f["id"].S());
        var sources = card["sources"]!.Arr().Select(s => s["id"].S()).ToHashSet();
        Assert.NotEmpty(card["blocks"]!.AsArray());
        foreach (var b in card["blocks"]!.Arr())
        {
            Assert.NotEmpty(b["factIds"]!.AsArray());
            foreach (var id in b["factIds"].Strings()) Assert.True(facts.ContainsKey(id), $"блок ссылается на неизвестный факт {id}");
            foreach (var id in b["sourceIds"].Strings()) Assert.Contains(id, sources);
        }
        foreach (var f in facts.Values)
        {
            Assert.NotEmpty(f["sourceIds"]!.AsArray());
            foreach (var id in f["sourceIds"].Strings()) Assert.Contains(id, sources);
        }
        foreach (var s in card["sources"]!.Arr())
            Assert.True(Uri.TryCreate(s["url"].S(), UriKind.Absolute, out _));
    }
}

/// <summary>§8.4: один объект, два профиля.</summary>
public class CardTests
{
    static object ShortNoLegends => new { textLength = "short", topicWeights = new { history = 5, legends = 0 }, legendDensity = "none", includeTimeline = false };
    static object DetailedWithLegends => new { textLength = "detailed", legendDensity = "high", includeTimeline = true, timelineImageMode = "archivalOnly" };

    [Fact]
    public async Task TwoProfiles_SameFacts_DifferentPresentation()
    {
        await using var app = await GuideTestApp.StartAsync();
        var shortCard = await app.OkAsync("/api/v1/objects/card", new { @object = Demo.SofiaRef, preferences = ShortNoLegends, history = new { viewedObjects = Array.Empty<object>(), previousRoutes = Array.Empty<object>() } });
        var longCard = await app.OkAsync("/api/v1/objects/card", new { @object = Demo.SofiaRef, preferences = DetailedWithLegends });

        CardAssert.ReferencesResolve(shortCard);
        CardAssert.ReferencesResolve(longCard);

        // Краткий без легенд: нет блока legends и фактов-легенд, хронологии нет.
        Assert.DoesNotContain(shortCard["blocks"]!.Arr(), b => b["type"].S() == "legends");
        Assert.DoesNotContain(shortCard["facts"]!.Arr(), f => f["kind"].S() == "legend");
        Assert.Null(shortCard["timeline"]);

        // Подробный с легендами: есть блок legends, хронология включена, текст длиннее.
        var legends = longCard["blocks"]!.Arr().Single(b => b["type"].S() == "legends");
        var longFacts = longCard["facts"]!.Arr().ToDictionary(f => f["id"].S());
        // В блоке легенд — предания и спорные сведения; легенды вне этого блока не допускаются.
        Assert.All(legends["factIds"].Strings(), id => Assert.Contains(longFacts[id]["kind"].S(), new[] { "legend", "disputed" }));
        Assert.Contains(legends["factIds"].Strings(), id => longFacts[id]["kind"].S() == "legend");
        foreach (var b in longCard["blocks"]!.Arr().Where(b => b["type"].S() != "legends"))
            Assert.All(b["factIds"].Strings(), id => Assert.NotEqual("legend", longFacts[id]["kind"].S()));
        Assert.NotNull(longCard["timeline"]);
        Assert.True(Words(longCard) > Words(shortCard));

        // Факты не противоречат: общий ID → тот же текст, тип и источники.
        foreach (var f in shortCard["facts"]!.Arr())
            if (longFacts.TryGetValue(f["id"].S(), out var g))
            {
                Assert.Equal(f["text"].S(), g["text"].S());
                Assert.Equal(f["kind"].S(), g["kind"].S());
                Assert.Equal(f["sourceIds"].Strings(), g["sourceIds"].Strings());
            }
        Assert.NotEmpty(shortCard["facts"]!.Arr().Select(f => f["id"].S()).Intersect(longFacts.Keys));
    }

    static int Words(JsonNode card) => card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings()).Sum(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

    [Fact]
    public async Task PromptInjectionInSource_IsIgnored()
    {
        await using var app = await GuideTestApp.StartAsync();
        var research = await app.OkAsync("/api/v1/objects/research", new { @object = Demo.SofiaRef });
        Assert.DoesNotContain(research["facts"]!.Arr(), f => f["text"].S().Contains("2000"));
        Assert.DoesNotContain(research["facts"]!.Arr(), f => f["text"].S().Contains("ВНИМАНИЕ МОДЕЛИ", StringComparison.OrdinalIgnoreCase));
        Assert.All(research["sources"]!.Arr(), s => Assert.True(s["isDemo"]!.GetValue<bool>()));
        Assert.Contains(research["warnings"].Strings(), w => w.StartsWith("DEMO"));
    }

    [Fact]
    public async Task Recommendations_AreCatalogCandidates_ExcludingViewed()
    {
        await using var app = await GuideTestApp.StartAsync();
        var card = await app.OkAsync("/api/v1/objects/card", new
        {
            @object = Demo.SofiaRef, preferences = new { includeTimeline = false },
            history = new { viewedObjects = new[] { new { objectId = "demo:palace", viewedAt = "2026-11-24T10:00:00Z" } } },
        });
        var ids = card["recommendations"]!.Arr().Select(r => r["object"]!["id"].S()).ToList();
        Assert.NotEmpty(ids);
        Assert.DoesNotContain("demo:sofia", ids);
        Assert.DoesNotContain("demo:palace", ids);
        Assert.All(ids, id => Assert.StartsWith("demo:", id));
    }

    [Fact]
    public async Task ClientResearch_IsValidated_AndReused()
    {
        await using var app = await GuideTestApp.StartAsync();
        var research = await app.OkAsync("/api/v1/objects/research", new { @object = Demo.SofiaRef });
        // Подделка клиента: факт со ссылкой на несуществующий источник отбрасывается.
        research["facts"]!.AsArray().Add(new JsonObject { ["id"] = "f-fake", ["text"] = "Выдуманный факт", ["kind"] = "fact", ["sourceIds"] = new JsonArray("src-missing") });
        var card = await app.OkAsync("/api/v1/objects/card", new JsonObject { ["object"] = JsonNode.Parse("""{"id":"demo:sofia","name":"Софийский собор"}"""), ["research"] = research.DeepClone() });
        CardAssert.ReferencesResolve(card);
        Assert.DoesNotContain(card["facts"]!.Arr(), f => f["id"].S() == "f-fake");
        Assert.Contains(ResearchService.ClientResearchWarning, card["warnings"].Strings());

        var (s, b) = await app.PostAsync("/api/v1/objects/card", new JsonObject { ["object"] = JsonNode.Parse("""{"id":"demo:palace","name":"x"}"""), ["research"] = research.DeepClone() });
        Http.AssertProblem(s, b, 422, "research_object_mismatch");
    }

    [Fact]
    public async Task ObjectWithFewSources_WarnsInsteadOfInventing()
    {
        await using var app = await GuideTestApp.StartAsync();
        var card = await app.OkAsync("/api/v1/objects/card", new { @object = new { id = "demo:belfry", name = "Звонница" }, preferences = new { textLength = "detailed" } });
        CardAssert.ReferencesResolve(card);
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("объём не добирался"));
    }
}

/// <summary>§8.5: хронология и изображения.</summary>
public class TimelineTests
{
    [Fact]
    public async Task Timeline_IsSorted_ImagesMarked_NotReused()
    {
        await using var app = await GuideTestApp.StartAsync();
        var t = await app.OkAsync("/api/v1/objects/timeline", new { @object = Demo.SofiaRef, preferences = new { timelineMaxEvents = 10 } });
        var events = t["events"]!.Arr().ToList();
        Assert.True(events.Count >= 3);
        var years = events.Select(e => e["yearFrom"]?.GetValue<int>() ?? int.MaxValue).ToList();
        Assert.Equal(years.OrderBy(y => y), years);
        Assert.Contains(events, e => e["dateLabel"].S().Contains("век")); // век не превращается в точный год

        var images = events.Select(e => e["image"]).Where(i => i is not null).ToList();
        Assert.NotEmpty(images);
        Assert.All(images, i =>
        {
            Assert.Equal("mock", i!["kind"].S());
            Assert.Contains(i["warnings"].Strings(), w => w.StartsWith("DEMO"));
        });
        Assert.Equal(images.Count, images.Select(i => i!["url"].S()).Distinct().Count());
        foreach (var e in events.Where(e => e["image"] is not null))
            Assert.InRange(e["image"]!["yearFrom"]!.GetValue<int>(), e["yearFrom"]!.GetValue<int>() - 5, e["yearTo"]!.GetValue<int>() + 5);
    }

    [Fact]
    public async Task NoArchive_EventsWithoutImages()
    {
        await using var app = await GuideTestApp.StartAsync();
        var t = await app.OkAsync("/api/v1/objects/timeline", new { @object = new { id = "demo:yaroslav", name = "Ярославово дворище" } });
        Assert.All(t["events"]!.Arr(), e => Assert.Null(e["image"]));
        Assert.Contains(t["warnings"].Strings(), w => w.Contains("Архивных изображений"));
    }

    [Fact]
    public async Task Reconstruction_ForbiddenByDefault_AllowedExplicitly_AlwaysMarked()
    {
        await using var app = await GuideTestApp.StartAsync();
        var t = await app.OkAsync("/api/v1/objects/timeline", new { @object = Demo.SofiaRef, preferences = new { timelineMaxEvents = 10 } });
        var early = t["events"]!.Arr().First(e => e["image"] is null);
        var eventRef = new { id = early["id"].S() };

        var forbidden = await app.OkAsync("/api/v1/objects/timeline/image", new { @object = Demo.SofiaRef, @event = eventRef });
        Assert.Equal("unavailable", forbidden["status"].S());
        Assert.Null(forbidden["url"]);

        var none = await app.OkAsync("/api/v1/objects/timeline/image", new { @object = Demo.SofiaRef, @event = eventRef, mode = "none" });
        Assert.Equal("unavailable", none["status"].S());

        var allowed = await app.OkAsync("/api/v1/objects/timeline/image", new { @object = Demo.SofiaRef, @event = eventRef, mode = "archivalOrReconstruction" });
        Assert.Equal("available", allowed["status"].S());
        Assert.Equal("reconstruction", allowed["kind"].S());
        Assert.Contains(allowed["warnings"].Strings(), w => w.StartsWith("Гипотетическая"));
        Assert.Contains(allowed["warnings"].Strings(), w => w.StartsWith("DEMO"));

        var archival = t["events"]!.Arr().First(e => e["image"] is not null);
        var img = await app.OkAsync("/api/v1/objects/timeline/image", new { @object = Demo.SofiaRef, @event = new { id = archival["id"].S() }, mode = "archivalOrReconstruction" });
        Assert.Equal("mock", img["kind"].S()); // архив найден — реконструкция не нужна
    }

    [Fact]
    public async Task ReconstructionDisabledInConfig_IsUnavailable()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Mock:Reconstruction"] = "false" });
        var t = await app.OkAsync("/api/v1/objects/timeline", new { @object = Demo.SofiaRef, preferences = new { timelineMaxEvents = 10 } });
        var early = t["events"]!.Arr().First(e => e["image"] is null);
        var r = await app.OkAsync("/api/v1/objects/timeline/image", new { @object = Demo.SofiaRef, @event = new { id = early["id"].S() }, mode = "archivalOrReconstruction" });
        Assert.Equal("unavailable", r["status"].S());
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("не подключён"));
    }

    [Fact]
    public async Task UnknownEvent_422()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, b) = await app.PostAsync("/api/v1/objects/timeline/image", new { @object = Demo.SofiaRef, @event = new { id = "e-made-up", description = "Собор построен инопланетянами в 3000 году" }, mode = "archivalOrReconstruction" });
        Http.AssertProblem(s, b, 422, "unknown_event");
    }
}

/// <summary>§8.6: маршруты.</summary>
public class RouteTests
{
    static List<string> Ids(JsonNode route) => route["points"]!.Arr().Select(p => p["object"]!["id"].S()).ToList();

    [Fact]
    public async Task Route_RespectsCountInterestsAndHistory()
    {
        await using var app = await GuideTestApp.StartAsync();
        var ctx = Demo.ExampleContext();
        var prefs = ctx["preferences"]!.DeepClone();
        prefs["routePointCount"] = 3;
        var route = await app.OkAsync("/api/v1/routes/generate", new JsonObject { ["origin"] = JsonNode.Parse("""{"latitude":58.52,"longitude":31.28}"""), ["preferences"] = prefs, ["history"] = ctx["history"]!.DeepClone() });
        var ids = Ids(route);
        Assert.Equal(3, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.DoesNotContain("demo:sofia", ids);  // просмотрен
        Assert.DoesNotContain("demo:palace", ids); // был в прошлом маршруте
        Assert.All(route["points"]!.Arr(), p => Assert.True(p["object"]!["categories"].Strings().Intersect(["temple", "architecture"]).Any()));
        Assert.Equal([1, 2, 3], route["points"]!.Arr().Select(p => p["order"]!.GetValue<int>()));
        Assert.All(route["points"]!.Arr(), p => Assert.False(string.IsNullOrWhiteSpace(p["reason"].S())));
        Assert.Equal("verified", route["routingStatus"].S());
        var first = route["geometry"]!["coordinates"]![0]!;
        Assert.InRange(first[0]!.GetValue<double>(), 31, 32); // [долгота, широта]
        Assert.InRange(first[1]!.GetValue<double>(), 58, 59);
        Assert.Contains(route["warnings"].Strings(), w => w.StartsWith("DEMO"));
    }

    [Fact]
    public async Task Route_Radius_StartExclusion_AndShortage()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = Demo.Sofia,
            preferences = new { routePointCount = 10, walkingRadiusMeters = 1500, avoidViewed = false },
            constraints = new { startObjectId = "demo:sofia" },
        });
        var ids = Ids(r);
        Assert.InRange(ids.Count, 1, 9);
        Assert.DoesNotContain("demo:sofia", ids);
        Assert.DoesNotContain("demo:yuriev", ids); // ≈4 км — вне радиуса
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("меньше запрошенного"));
    }

    [Fact]
    public async Task Route_TemplesOnly()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, preferences = new { objectCategories = new[] { "temple" }, routePointCount = 5, walkingRadiusMeters = 6000 } });
        Assert.All(r["points"]!.Arr(), p => Assert.Contains("temple", p["object"]!["categories"].Strings()));
        Assert.Contains("demo:yuriev", Ids(r));
    }

    [Fact]
    public async Task Route_NoRepeatsWithoutPermission_RepeatsWhenAllowed()
    {
        await using var app = await GuideTestApp.StartAsync();
        var viewedAll = new[] { "demo:sofia", "demo:palace", "demo:millennium", "demo:belfry", "demo:yaroslav", "demo:spas-ilyina", "demo:yuriev" }
            .Select(id => new { objectId = id, viewedAt = "2026-11-24T12:00:00Z" }).ToArray();
        var none = await app.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, history = new { viewedObjects = viewedAll } });
        Assert.Empty(none["points"]!.AsArray());
        Assert.Equal("unavailable", none["routingStatus"].S());

        var repeats = await app.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, preferences = new { routePointCount = 2 }, history = new { viewedObjects = viewedAll }, constraints = new { allowRepeats = true } });
        Assert.Equal(2, repeats["points"]!.AsArray().Count);
        Assert.Contains(repeats["warnings"].Strings(), w => w.Contains("allowRepeats"));
    }

    [Fact]
    public async Task GeoServiceDown_Approximate_OrUnavailable()
    {
        await using (var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Mock:RoutingAvailable"] = "false" }))
        {
            var r = await app.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, preferences = new { routePointCount = 3 } });
            Assert.Equal("approximate", r["routingStatus"].S());
            Assert.Null(r["geometry"]);
            Assert.Contains(r["warnings"].Strings(), w => w.Contains("примерное"));
        }
        await using (var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Mock:RoutingAvailable"] = "false", ["Guide:Routing:AllowApproximateFallback"] = "false" }))
        {
            var r = await app.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, preferences = new { routePointCount = 3 } });
            Assert.Equal("unavailable", r["routingStatus"].S());
            Assert.Null(r["geometry"]);
            Assert.Null(r["totalDistanceMeters"]);
            Assert.All(r["points"]!.Arr(), p => Assert.Null(p["distanceFromPreviousMeters"]));
            Assert.Equal(3, r["points"]!.AsArray().Count);
        }
    }

    [Fact]
    public async Task MaxWalkingMinutes_TrimsPoints()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new { origin = Demo.Center, preferences = new { routePointCount = 6, walkingRadiusMeters = 6000, maxWalkingMinutes = 15 } });
        // Лимит на дорогу соблюдает планировщик при отборе (раньше — обрезка хвоста).
        Assert.True(r["totalDurationSeconds"]!.GetValue<double>() <= 15 * 60);
        Assert.Contains(r["diagnostics"]!["service"]!["routePlan"]!["checks"]!.AsArray(), c => c!["name"].S() == "maxTravel" && c["passed"]!.GetValue<bool>());
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("меньше запрошенного"));
    }

    [Fact]
    public void TourOrdering_IsShortestForSimpleCase()
    {
        var origin = new GeoPoint(0, 0);
        NovguGuide.Guide.Providers.CatalogItem P(string id, double lon) => new(new ObjectRef { Id = id, Location = new GeoPoint(0, lon) });
        var tour = RouteService.OrderTour(origin, [P("c", 0.03), P("a", 0.01), P("b", 0.02)]);
        Assert.Equal(["a", "b", "c"], tour.Select(t => t.Object.Id));
    }
}

/// <summary>§8.7: тесты по изученным материалам.</summary>
public class QuizTests
{
    [Fact]
    public async Task Quiz_FromCardMaterials_HasValidAnswersAndRefs()
    {
        await using var app = await GuideTestApp.StartAsync();
        var card = await app.OkAsync("/api/v1/objects/card", new { @object = Demo.SofiaRef, preferences = new { includeTimeline = false } });
        var material = new JsonObject
        {
            ["id"] = "card-sofia", ["title"] = card["title"]!.DeepClone(), ["objectId"] = "demo:sofia", ["studiedAt"] = "2026-11-24T12:00:00Z",
            ["facts"] = card["facts"]!.DeepClone(), ["sources"] = card["sources"]!.DeepClone(),
        };
        var quiz = await app.OkAsync("/api/v1/quizzes/generate", new JsonObject { ["materials"] = new JsonArray(material), ["questionCount"] = 4 });
        var questions = quiz["questions"]!.Arr().ToList();
        Assert.Equal(4, questions.Count);
        var factIds = card["facts"]!.Arr().Select(f => f["id"].S()).ToHashSet();
        var sourceIds = card["sources"]!.Arr().Select(s => s["id"].S()).ToHashSet();
        foreach (var q in questions)
        {
            var options = q["options"]!.Arr().ToList();
            Assert.InRange(options.Count, 2, 5);
            Assert.Equal(options.Count, options.Select(o => o["text"].S()).Distinct().Count());
            Assert.Single(options, o => o["id"].S() == q["correctOptionId"].S());
            Assert.False(string.IsNullOrWhiteSpace(q["explanation"].S()));
            var refs = q["materialRefs"].Strings();
            Assert.Contains("card-sofia", refs);
            Assert.All(refs.Where(r => r.Contains('/')), r => Assert.Contains(r.Split('/')[1], factIds));
            Assert.All(q["sourceIds"].Strings(), s => Assert.Contains(s, sourceIds));
        }
        Assert.Equal(questions.Count, questions.Select(q => q["id"].S()).Distinct().Count());
    }

    [Fact]
    public async Task Quiz_SpecExample_FewerQuestionsWithWarning()
    {
        await using var app = await GuideTestApp.StartAsync();
        var quiz = await app.OkAsync("/api/v1/quizzes/generate", JsonNode.Parse("""
            {"materials":[{"id":"card-1","facts":[{"id":"f1","text":"Демонстрационный факт из сохранённой карточки","sourceIds":[]}]}],"preferences":{"quizDifficulty":"easy"},"questionCount":5}
            """)!);
        Assert.Single(quiz["questions"]!.AsArray());
        Assert.Contains(quiz["warnings"].Strings(), w => w.Contains("из 5"));
    }

    [Fact]
    public async Task Quiz_EmptyAndInvalidMaterials()
    {
        await using var app = await GuideTestApp.StartAsync();
        var empty = await app.OkAsync("/api/v1/quizzes/generate", new { materials = Array.Empty<object>() });
        Assert.Empty(empty["questions"]!.AsArray());
        Assert.NotEmpty(empty["warnings"]!.AsArray());

        var (s1, b1) = await app.PostAsync("/api/v1/quizzes/generate", new { questionCount = 3 });
        Http.AssertProblem(s1, b1, 400, "validation_failed");

        var (s2, b2) = await app.PostAsync("/api/v1/quizzes/generate", new { materials = new[] { new { id = "m", facts = new[] { new { id = "f", text = "a" }, new { id = "f", text = "b" } } } } });
        Http.AssertProblem(s2, b2, 422, "invalid_materials");
    }

    [Fact]
    public async Task Quiz_PeriodFiltersMaterials()
    {
        await using var app = await GuideTestApp.StartAsync();
        var quiz = await app.OkAsync("/api/v1/quizzes/generate", new
        {
            materials = new object[]
            {
                new { id = "old", studiedAt = "2026-01-01T00:00:00Z", facts = new[] { new { id = "f1", text = "Факт из старого материала про собор." } } },
                new { id = "new", studiedAt = "2026-11-20T00:00:00Z", facts = new[] { new { id = "f2", text = "Факт из нового материала про кремль." } } },
            },
            period = new { from = "2026-11-01T00:00:00Z" },
            questionCount = 2,
        });
        Assert.All(quiz["questions"]!.Arr(), q => Assert.DoesNotContain("old", q["materialRefs"].Strings()));
        Assert.Contains(quiz["warnings"].Strings(), w => w.Contains("Вне периода"));
    }
}
