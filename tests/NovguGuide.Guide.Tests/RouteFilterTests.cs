using System.Text.Json.Nodes;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Tests;

/// <summary>Маршрут: код фильтрует кандидатов ДО RouteRanker (старт, просмотренные, прошлые маршруты, дубли, радиус).</summary>
public class RouteFilterTests
{
    // Старт в Кремлёвском парке, ~350 м западнее собора: объекты Кремля дальше 150 м и идут одной остановкой.
    static readonly object Origin = new { latitude = 58.5225, longitude = 31.2700 };
    static readonly object ViewedSofia = new { viewedObjects = new[] { new { objectId = "demo:sofia", viewedAt = "2026-11-24T12:00:00Z" } }, previousRoutes = Array.Empty<object>() };

    static async Task<(GuideTestApp App, CountingLlm Llm)> StartAsync()
    {
        CountingLlm? llm = null;
        var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(inner => llm = new CountingLlm(inner)));
        app.App.Services.GetService(typeof(NovguGuide.Server.ProviderSet)); // создать обёртку модели заранее
        return (app, llm!);
    }

    static List<string> Ids(JsonNode route) => route["points"]!.Arr().Select(p => p["object"]!["id"].S()).ToList();

    static List<string> RankerCandidates(CountingLlm llm) =>
        llm.Calls.Where(c => c.Role == LlmRole.RouteRanker).SelectMany(c => c.Payload["candidates"]!.AsArray().Select(x => x!["id"].S())).ToList();

    [Fact]
    public async Task ViewedObject_NeverReachesModelOrRoute()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var route = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = Origin,
            preferences = new { routePointCount = 4, objectCategories = new[] { "temple", "architecture" }, avoidViewed = true },
            history = ViewedSofia,
        });
        Assert.DoesNotContain("demo:sofia", Ids(route));
        Assert.DoesNotContain("demo:sofia", RankerCandidates(llm));
        Assert.Equal(4, Ids(route).Count);
        Assert.Equal(Ids(route).Count, Ids(route).Distinct().Count());
        Assert.Contains("route-ranker.architecture+temple", ((Mock.MockLlmBackend)llm.Inner).Fixtures.Hits);
    }

    [Fact]
    public async Task ObjectAtStart_IsExcluded_ByDistanceAndById()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        // Старт прямо у палаты: она ближе 50 м — не точка маршрута.
        var atPalace = await app.OkAsync("/api/v1/routes/generate", new { origin = new { latitude = 58.52251, longitude = 31.2765 }, preferences = new { routePointCount = 3 } });
        Assert.DoesNotContain("demo:palace", Ids(atPalace));
        Assert.DoesNotContain("demo:palace", RankerCandidates(llm));
        // Стартовый объект по ID (startObjectId), даже если он дальше 50 м.
        llm.Reset();
        var byId = await app.OkAsync("/api/v1/routes/generate", new { origin = Origin, preferences = new { routePointCount = 3 }, constraints = new { startObjectId = "demo:sofia" } });
        Assert.DoesNotContain("demo:sofia", Ids(byId));
        Assert.DoesNotContain("demo:sofia", RankerCandidates(llm));
    }

    [Fact]
    public async Task PreviousRoutePoints_AndRadius_AreFilteredBeforeModel()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var route = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = Origin,
            preferences = new { routePointCount = 5, walkingRadiusMeters = 2000, avoidPreviousRoutePoints = true },
            history = new { viewedObjects = Array.Empty<object>(), previousRoutes = new[] { new { routeId = "r1", pointIds = new[] { "demo:millennium", "demo:yaroslav" } } } },
        });
        var candidates = RankerCandidates(llm);
        Assert.DoesNotContain("demo:millennium", candidates);
        Assert.DoesNotContain("demo:yaroslav", candidates);
        Assert.DoesNotContain("demo:yuriev", candidates); // ~4 км — дальше радиуса
        Assert.DoesNotContain("demo:millennium", Ids(route));
        Assert.DoesNotContain("demo:yuriev", Ids(route));
    }

    [Fact]
    public async Task TooFewCandidates_FewerPoints_AndWarning()
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        var route = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = Origin,
            preferences = new { routePointCount = 5, objectCategories = new[] { "temple" }, walkingRadiusMeters = 2000, avoidViewed = true },
            history = ViewedSofia,
        });
        var ids = Ids(route);
        Assert.InRange(ids.Count, 1, 4); // храмов в радиусе без собора — меньше пяти
        Assert.DoesNotContain("demo:sofia", ids);
        Assert.Contains(route["warnings"].Strings(), w => w.Contains($"меньше запрошенного: {ids.Count} из 5") && w.Contains("уже просмотрены — 1"));
    }

    [Fact]
    public async Task ModelUnknownId_IsDropped_WithWarning()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.RouteRanker, (json, _) =>
        {
            json["ranked"]!.AsArray().Insert(0, new JsonObject { ["id"] = "demo:sofia", ["reason"] = "Модель вернула исключённый собор" });
            return json;
        })));
        var route = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new
        {
            origin = Origin, preferences = new { routePointCount = 3, avoidViewed = true }, history = ViewedSofia,
        });
        Assert.DoesNotContain("demo:sofia", Ids(route));
        // Служебная заметка — только в diagnostics, не в warnings пользователя.
        Assert.Contains(route.AllNotes(), w => w.Contains("вне списка кандидатов"));
        Assert.DoesNotContain(route["warnings"].Strings(), w => w.Contains("вне списка кандидатов"));
    }
}
