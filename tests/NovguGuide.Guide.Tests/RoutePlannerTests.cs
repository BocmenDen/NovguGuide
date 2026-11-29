using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>§2 плана: порядок и отбор считает код, ограничения проверяются кодом.</summary>
public class RoutePlannerTests
{
    static CatalogItem Item(string id, double lat, double lon, double sig = 0.5) =>
        new(new ObjectRef { Id = id, Name = id, Location = new GeoPoint(lat, lon), Categories = [ObjectCategory.Temple] }, Significance: sig);

    static PlanInput Input(GeoPoint origin, List<CatalogItem> items, Transport t = Transport.Walk, int? budgetMin = null, int? target = null, bool loop = false)
    {
        var stops = items.Select(i => new PlanStop { Members = [i], Score = i.Significance ?? 0.5, VisitSeconds = 600 }).ToList();
        var pts = new List<GeoPoint> { origin };
        pts.AddRange(stops.Select(s => s.Location));
        int n = pts.Count;
        var sec = new double[n, n];
        var met = new double[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                met[i, j] = Geo.DistanceMeters(pts[i], pts[j]) * 1.3;
                sec[i, j] = met[i, j] / RoutePlanner.Speed(t);
            }
        return new PlanInput
        {
            Origin = origin, Stops = stops, Matrix = new TravelMatrix(sec, met, true), Transport = t,
            BudgetSeconds = budgetMin * 60, TargetObjects = target, Loop = loop,
        };
    }

    [Fact]
    public void Budget_IsRespected_AndChecksPass()
    {
        var origin = new GeoPoint(58.52, 31.28);
        // Восемь точек на расстоянии 300–1500 м вокруг старта.
        var items = Enumerable.Range(0, 8).Select(k => Item($"p{k}", 58.52 + 0.003 * Math.Cos(k) * (1 + k % 3), 31.28 + 0.006 * Math.Sin(k) * (1 + k % 3))).ToList();
        var plan = RoutePlanner.Plan(Input(origin, items, budgetMin: 60, loop: true));
        Assert.InRange(plan.Order.Count, 2, 5);
        Assert.True(plan.TravelSeconds + plan.VisitSeconds <= 3600);
        Assert.True(plan.Valid, string.Join("; ", plan.Checks.Select(c => c.Detail)));
    }

    [Fact]
    public void Path_HasNoBacktrack_EvenIfValueLures()
    {
        // Старт на западе, точки по линии на восток; одна ценная — позади старта.
        var origin = new GeoPoint(58.52, 31.27);
        var items = new List<CatalogItem>
        {
            Item("e1", 58.52, 31.275), Item("e2", 58.52, 31.280), Item("e3", 58.52, 31.285),
            Item("back", 58.52, 31.262, sig: 1.0),
        };
        var plan = RoutePlanner.Plan(Input(origin, items, budgetMin: 120));
        var ids = plan.Order.Select(i => items[i].Object.Id).ToList();
        Assert.Empty(RoutePlanner.Violations(Input(origin, items, budgetMin: 120), plan.Order));
        // Если «back» взят, то первым (иначе — возврат к старту), и восточные точки идут по порядку.
        var east = ids.Where(i => i.StartsWith('e')).ToList();
        Assert.Equal(east.OrderBy(i => i), east);
        if (ids.Contains("back")) Assert.Equal("back", ids[0]);
    }

    [Fact]
    public void Improve_OrOpt_FindsOrderThatTwoOptMisses_RealRoadMatrix()
    {
        // Сценарий D, реальная матрица OSRM (минуты, машина): Юрьев, Витославлицы, Кремль, Аркажи, Перынь.
        // Дорога несимметрична: из Витославлиц к Перыни 9,7 мин, от Юрьева — 5,6. Правильно: Перынь → Витославлицы → Аркажи → Кремль.
        double[,] min =
        {
            { 0, 2.1, 9.5, 4.8, 5.6 }, { 11.4, 0, 7.4, 2.7, 9.7 }, { 13.8, 12.8, 0, 5.1, 12.1 },
            { 8.7, 7.6, 5.7, 0, 7.0 }, { 5.5, 4.5, 11.9, 7.0, 0 },
        };
        var sec = new double[5, 5];
        for (int i = 0; i < 5; i++) for (int j = 0; j < 5; j++) sec[i, j] = min[i, j] * 60;
        var items = new List<CatalogItem>
        {
            Item("vitoslavlitsy", 58.491, 31.276), Item("kremlin", 58.521, 31.275), Item("arkazhi", 58.493, 31.25), Item("peryn", 58.473, 31.275),
        };
        var input = new PlanInput
        {
            Origin = new GeoPoint(58.4867, 31.2842), Transport = Transport.Car, Loop = false,
            Stops = items.Select(i => new PlanStop { Members = [i], Score = 1, VisitSeconds = 900 }).ToList(),
            Matrix = new TravelMatrix(sec, sec, true), FinishTowards = new GeoPoint(58.5215, 31.2755),
        };
        var order = RoutePlanner.Improve(input, [0, 1, 2, 3]).Select(i => items[i].Object.Id).ToList();
        Assert.Equal(["peryn", "vitoslavlitsy", "arkazhi", "kremlin"], order);
    }

    [Fact]
    public void UTurns_TwiceInARow_AreViolation()
    {
        var o = new GeoPoint(58.52, 31.27);
        // Зигзаг: восток → запад → восток.
        var items = new List<CatalogItem> { Item("a", 58.52, 31.28), Item("b", 58.52, 31.271), Item("c", 58.52, 31.281) };
        var input = Input(o, items, loop: true);
        Assert.NotEmpty(RoutePlanner.Violations(input, [0, 1, 2]));
    }

    [Fact]
    public async Task Service_TimeBudget_Loop_ComplexTogether()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new
        {
            origin = new { latitude = 58.5225, longitude = 31.2700 },
            preferences = new { transport = "walk", timeBudgetMinutes = 60 },
        });
        // Час пешком — путь без возврата к старту (§2, сценарий A); кольцо — только у короткой прогулки (сценарий B).
        Assert.False(r["isLoop"]!.GetValue<bool>());
        Assert.Equal("walk", r["transport"].S());
        Assert.True(r["estimatedTotalMinutes"]!.GetValue<int>() <= 60);
        var shortWalk = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = new { latitude = 58.5225, longitude = 31.2700 },
            preferences = new { transport = "walk", timeBudgetMinutes = 30 },
        });
        Assert.True(shortWalk["isLoop"]!.GetValue<bool>());
        // Объекты Кремля — одна остановка, точки остановки идут подряд.
        var stops = r["points"]!.Arr().Select(p => p["stop"]!.GetValue<int>()).ToList();
        Assert.Equal(stops.OrderBy(s => s), stops);
        Assert.Contains(r["stops"]!.Arr(), s => s["pointIds"]!.AsArray().Count > 1);
        var plan = r["diagnostics"]!["service"]!["routePlan"]!;
        Assert.True(plan["valid"]!.GetValue<bool>(), plan.ToJsonString());
        Assert.NotNull(r["diagnostics"]!["service"]!["legs"]);
    }

    [Fact]
    public async Task Service_Car_OneParkingPerStop_StartComplexExcluded()
    {
        await using var app = await GuideTestApp.StartAsync();
        // Сценарии D/G: на машине соседние объекты — подпункты одной остановки, остановки не ближе 1 км друг к другу.
        var car = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = new { latitude = 58.5600, longitude = 31.3300 },
            preferences = new { transport = "car", timeBudgetMinutes = 120 },
        });
        var points = car["points"]!.Arr().ToList();
        Assert.NotEmpty(points);
        // Между подпунктами одной стоянки — пешком (скорость пешехода), а не объезд на машине.
        for (int i = 1; i < points.Count; i++)
            if (points[i]["stop"]!.GetValue<int>() == points[i - 1]["stop"]!.GetValue<int>())
            {
                double m = points[i]["distanceFromPreviousMeters"]!.GetValue<double>(), s = points[i]["durationFromPreviousSeconds"]!.GetValue<double>();
                Assert.InRange(m / Math.Max(1, s), 0.5, 2.0);
            }
        var heads = points.GroupBy(p => p["stop"]!.GetValue<int>()).Select(g => g.First()["object"]!["location"]!)
            .Select(l => new GeoPoint(l["latitude"]!.GetValue<double>(), l["longitude"]!.GetValue<double>())).ToList();
        for (int i = 0; i < heads.Count; i++)
            for (int j = i + 1; j < heads.Count; j++)
                Assert.True(Geo.DistanceMeters(heads[i], heads[j]) > NovguGuide.Guide.Services.RouteService.CarClusterMeters, $"остановки {i + 1} и {j + 1} рядом");

        // Сценарий A: старт у Софии, внутри Кремля — его объекты место старта, не остановки.
        var walk = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = new { latitude = 58.5222, longitude = 31.2760 },
            preferences = new { transport = "walk", timeBudgetMinutes = 60 },
        });
        Assert.DoesNotContain(walk["points"]!.Arr(), p => p["object"]!["id"].S() is "demo:sofia" or "demo:millennium");
    }

    [Fact]
    public async Task Service_Sparse_HonestMessage_AndCarAlternative()
    {
        await using var app = await GuideTestApp.StartAsync();
        // У Юрьева монастыря: пешком за час кругом в демо-каталоге ничего нет.
        var r = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = new { latitude = 58.4866, longitude = 31.2853 },
            preferences = new { transport = "walk", timeBudgetMinutes = 60 },
        });
        Assert.True(r["points"]!.AsArray().Count < 2);
        Assert.StartsWith("Пешком за 1 час", r["message"].S());
        Assert.Contains("На машине за то же время", r["message"].S());
        Assert.Equal("car", r["alternative"]!["transport"].S());
        Assert.True(r["alternative"]!["pointNames"]!.AsArray().Count >= 2);
    }

    [Fact]
    public async Task LegacyRequest_StillWorks()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, preferences = new { routePointCount = 3 } });
        Assert.Equal(3, r["points"]!.AsArray().Count);
        Assert.False(r["isLoop"]!.GetValue<bool>());
        Assert.Equal("verified", r["routingStatus"].S());
    }
}
