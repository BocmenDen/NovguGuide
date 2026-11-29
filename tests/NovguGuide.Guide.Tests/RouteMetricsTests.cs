using System.Net;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Mock;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>Б4: итоги маршрута — ровно сумма видимых слагаемых (дорога к остановкам, переходы внутри, нога назад, осмотр).</summary>
public class RouteMetricsTests
{
    static object Origin => new { lat = Demo.Center.Latitude, lon = Demo.Center.Longitude };

    static int I(JsonNode? n) => n!.GetValue<int>();

    /// <summary>Все равенства контракта для одного ответа /routes.</summary>
    static void AssertConsistent(JsonNode route)
    {
        var stops = route["stops"]!.AsArray();
        Assert.NotEmpty(stops);
        foreach (var st in stops)
        {
            var places = st!["places"]!.AsArray();
            Assert.Equal(places.Count, st["points"]!.AsArray().Count);
            Assert.Equal(places.Sum(p => I(p!["visitMinutes"])), I(st["visitMinutes"]));
            Assert.Equal(places.Sum(p => I(p!["walkMinutes"])), I(st["walkMinutes"]));
            Assert.Equal(places.Sum(p => I(p!["walkMeters"])), I(st["walkMeters"]));
            Assert.Equal(0, I(places[0]!["walkMinutes"]));   // у первого места остановки перехода нет — дорога в legMinutes
            Assert.Equal(I(st["legMinutes"]) + I(st["walkMinutes"]) + I(st["visitMinutes"]), I(st["totalMinutes"]));
        }
        int travel = stops.Sum(s => I(s!["legMinutes"]) + I(s["walkMinutes"])) + I(route["returnMinutes"]);
        Assert.Equal(travel, I(route["walkMinutes"]));
        Assert.Equal(stops.Sum(s => I(s!["visitMinutes"])), I(route["visitMinutes"]));
        Assert.Equal(I(route["walkMinutes"]) + I(route["visitMinutes"]), I(route["totalMinutes"]));
        Assert.Equal(stops.Sum(s => I(s!["legMeters"]) + I(s["walkMeters"])) + I(route["returnMeters"]), I(route["totalMeters"]));
        Assert.Equal(stops.Sum(s => I(s!["totalMinutes"])) + I(route["returnMinutes"]), I(route["totalMinutes"]));
    }

    [Theory]
    [InlineData("walk", 120)]
    [InlineData("walk", 30)]    // кольцо: нога назад к старту входит в итог
    [InlineData("walk", 240)]
    [InlineData("car", 120)]
    public async Task Route_Totals_EqualSumOfVisibleParts(string transport, int minutes)
    {
        await using var app = await GuideTestApp.StartAsync();
        var profile = new { interests = new[] { "architecture" }, timeBudgetMinutes = minutes, transport };
        var (s, route) = await app.PostAsync("/api/v1/routes", new { origin = Origin, profile });
        Assert.True(s == HttpStatusCode.OK, route?.ToJsonString());
        AssertConsistent(route!);
    }

    [Fact]
    public async Task Suggest_Estimate_MatchesRouteOfPreselected_AndVisitIsTheSame()
    {
        await using var app = await GuideTestApp.StartAsync();
        var profile = new { interests = new[] { "architecture" }, timeBudgetMinutes = 120 };
        var (_, sug) = await app.PostAsync("/api/v1/routes/suggest", new { origin = Origin, profile });
        var pre = sug!["points"]!.AsArray().Where(p => p!["preselected"]!.GetValue<bool>()).ToList();
        var (_, route) = await app.PostAsync("/api/v1/routes", new { origin = Origin, profile, include = pre.Select(p => p!["place"]!["id"]!.GetValue<string>()).ToArray() });
        var est = sug["estimate"]!;
        Assert.Equal(pre.Count, I(est["places"]));
        Assert.Equal(I(est["visitMinutes"]), pre.Sum(p => I(p!["visitMinutes"])));   // осмотр в suggest — тот же, что в маршруте
        Assert.Equal(I(est["walkMinutes"]) + I(est["visitMinutes"]), I(est["totalMinutes"]));
        // по тем же местам маршрут «include» отдаёт те же осмотры
        var visits = route!["stops"]!.AsArray().SelectMany(st => st!["places"]!.AsArray()).ToDictionary(p => p!["place"]!["id"]!.GetValue<string>(), p => I(p!["visitMinutes"]));
        Assert.All(pre, p => Assert.Equal(visits[p!["place"]!["id"]!.GetValue<string>()], I(p["visitMinutes"])));
    }

    [Fact]
    public void Totals_Unit_RoundOnceAndSum()
    {
        Route R(params RoutePoint[] points) => new() { Points = [.. points], ReturnSeconds = 100, ReturnMeters = 140 };
        RoutePoint P(int stop, double sec, double m, int visit) => new() { Stop = stop, Object = new ObjectRef { Id = "x" + stop + sec }, DurationFromPreviousSeconds = sec, DistanceFromPreviousMeters = m, VisitMinutes = visit };
        var t = RouteMetrics.Compute(R(P(1, 500, 600, 10), P(1, 20, 30, 5), P(2, 300, 400, 8)))!;
        Assert.Equal([true, false, true], t.Points.Select(p => p.IsLeg));
        Assert.Equal([8, 1, 5], t.Points.Select(p => p.Minutes));   // 500 с → 8, 20 с → 1 (не 0), 300 с → 5
        Assert.Equal((2, 140), (t.ReturnMinutes, t.ReturnMeters));  // 100 с → 2
        Assert.Equal(8 + 1 + 5 + 2, t.TravelMinutes);
        Assert.Equal(23, t.VisitMinutes);
        Assert.Equal(16 + 23, t.TotalMinutes);
        Assert.Equal(600 + 30 + 400 + 140, t.TotalMeters);
        Assert.Null(RouteMetrics.Compute(new Route { Points = [new RoutePoint { Stop = 1, Object = new ObjectRef { Id = "y" } }] }));   // нет ног — нет итогов
    }
}

/// <summary>Б1–Б3 через HTTP (mock-каталог): область карты, районы старта, обязательные места.</summary>
public class MapAndStartsApiTests
{
    static string Inv(double d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static object Origin => new { lat = Demo.Center.Latitude, lon = Demo.Center.Longitude };

    [Fact]
    public async Task Objects_ByBox_InsideTheBox_Limited_AndValidated()
    {
        await using var app = await GuideTestApp.StartAsync();
        double s = Demo.Center.Latitude - 0.02, n = Demo.Center.Latitude + 0.02, w = Demo.Center.Longitude - 0.04, e = Demo.Center.Longitude + 0.04;
        var box = $"{Inv(s)},{Inv(w)},{Inv(n)},{Inv(e)}";
        var all = JsonNode.Parse(await app.Client.GetStringAsync($"/api/v1/objects?bbox={box}&limit=100"))!["objects"]!.AsArray();
        Assert.NotEmpty(all);
        Assert.All(all, o => { Assert.InRange(o!["lat"]!.GetValue<double>(), s, n); Assert.InRange(o["lon"]!.GetValue<double>(), w, e); });
        var two = JsonNode.Parse(await app.Client.GetStringAsync($"/api/v1/objects?bbox={box}&limit=2"))!["objects"]!.AsArray();
        Assert.Equal(Math.Min(2, all.Count), two.Count);
        Assert.Equal(all.Take(two.Count).Select(o => o!["id"]!.GetValue<string>()), two.Select(o => o!["id"]!.GetValue<string>()));   // значимые сначала, порядок стабилен
        // пустая область — пустой список, не ошибка
        var empty = JsonNode.Parse(await app.Client.GetStringAsync($"/api/v1/objects?bbox=10,10,10.01,10.01"))!["objects"]!.AsArray();
        Assert.Empty(empty);
        foreach (var bad in new[] { "1,2,3", "a,b,c,d", $"{Inv(n)},{Inv(w)},{Inv(s)},{Inv(e)}", "58,31,59,33", $"{box}&lat=58.5&lon=31.2", $"{box}&query=собор" })
        {
            var resp = await app.Client.GetAsync($"/api/v1/objects?bbox={bad}");
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal("bad_request", JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Starts_Endpoint_Shape_AndLanguage()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (st, body) = await app.PostAsync("/api/v1/routes/starts", new { origin = Origin, profile = new { interests = new[] { "architecture" }, language = "en" } });
        Assert.Equal(HttpStatusCode.OK, st);
        var starts = body!["starts"]!.AsArray();
        Assert.InRange(starts.Count, 1, 3);
        Assert.Equal(["center", "title", "count", "examples", "walkMinutes", "carMinutes"], starts[0]!.AsObject().Select(kv => kv.Key));
        Assert.Equal(["lat", "lon"], starts[0]!["center"]!.AsObject().Select(kv => kv.Key));
        Assert.InRange(starts[0]!["examples"]!.AsArray().Count, 1, 3);
        Assert.Equal(["id", "name", "kind"], starts[0]!["examples"]![0]!.AsObject().Select(kv => kv.Key));
        Assert.True(starts[0]!["count"]!.GetValue<int>() >= 1);
        Assert.DoesNotMatch("[А-Яа-яЁё]", body.ToJsonString());   // en: имена латиницей
        var (st2, bad) = await app.PostAsync("/api/v1/routes/starts", new { profile = new { } });
        Assert.Equal(HttpStatusCode.BadRequest, st2);
    }

    [Fact]
    public async Task Suggest_MustInclude_Required_AndLimit()
    {
        await using var app = await GuideTestApp.StartAsync();
        var profile = new { interests = new[] { "architecture" }, timeBudgetMinutes = 120 };
        var (_, first) = await app.PostAsync("/api/v1/routes/suggest", new { origin = Origin, profile });
        var last = first!["points"]!.AsArray().Last()!["place"]!["id"]!.GetValue<string>();   // заведомо не предвыбранное
        var (st, sug) = await app.PostAsync("/api/v1/routes/suggest", new { origin = Origin, profile, mustInclude = new[] { last } });
        Assert.Equal(HttpStatusCode.OK, st);
        var p = sug!["points"]!.AsArray().Single(x => x!["place"]!["id"]!.GetValue<string>() == last)!;
        Assert.True(p["preselected"]!.GetValue<bool>());
        Assert.True(p["required"]!.GetValue<bool>());
        var (st2, tooMany) = await app.PostAsync("/api/v1/routes/suggest", new { origin = Origin, profile, mustInclude = Enumerable.Range(1, 41).Select(i => $"osm:node/{i}").ToArray() });
        Assert.Equal(HttpStatusCode.BadRequest, st2);
    }
}
