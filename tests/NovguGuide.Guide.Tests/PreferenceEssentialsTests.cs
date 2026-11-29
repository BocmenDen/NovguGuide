using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>§1 и §4.2 плана: четыре ключевых вопроса, «Ещё», вывод остальных настроек, совместимость со старыми полями.</summary>
public class PreferenceEssentialsTests
{
    static Preferences FromJson(string json) => InputValidator.Prefs(JsonSerializer.Deserialize<Preferences>(json, GuideJson.Options));

    [Fact]
    public void FourAnswers_DeriveTextStyleAndTopics()
    {
        var p = FromJson("""{"transport":"walk","timeBudgetMinutes":60,"interests":["legends","architecture"],"presentation":"brief"}""");
        Assert.Equal(TextLength.Short, p.TextLength);          // ≤ 1 ч — коротко
        Assert.Equal(NarrativeStyle.Facts, p.NarrativeStyle);   // «коротко по делу»
        Assert.Equal(LegendDensity.High, p.LegendDensity);
        Assert.Equal(5, p.TopicWeights.Legends);
        Assert.Equal(5, p.TopicWeights.Architecture);
        Assert.Contains(ObjectCategory.Temple, p.PreferredCategories);
        Assert.Empty(p.ObjectCategories); // интересы — мягкий бонус, не фильтр

        var longer = FromJson("""{"transport":"car","timeBudgetMinutes":240,"presentation":"story"}""");
        Assert.Equal(TextLength.Medium, longer.TextLength);
        Assert.Equal(NarrativeStyle.Story, longer.NarrativeStyle);
    }

    [Fact]
    public void ExplicitOldFields_AreNotOverridden()
    {
        var p = FromJson("""{"timeBudgetMinutes":60,"presentation":"brief","interests":["legends"],"textLength":"detailed","narrativeStyle":"academic","legendDensity":"none"}""");
        Assert.Equal(TextLength.Detailed, p.TextLength);
        Assert.Equal(NarrativeStyle.Academic, p.NarrativeStyle);
        Assert.Equal(LegendDensity.None, p.LegendDensity);

        // Старый клиент без новых полей получает прежние значения по умолчанию.
        var old = FromJson("""{"routePointCount":3}""");
        Assert.Equal(TextLength.Medium, old.TextLength);
        Assert.Equal(NarrativeStyle.Story, old.NarrativeStyle);
        Assert.Empty(old.PreferredCategories);
    }

    [Fact]
    public void WithKids_KidsStyle_SimpleLanguage()
    {
        var p = FromJson("""{"timeBudgetMinutes":120,"presentation":"brief","withKids":true}""");
        Assert.Equal(NarrativeStyle.Kids, p.NarrativeStyle);
        Assert.Equal(Complexity.Simple, p.Complexity);
        var card = NovguGuide.Guide.Services.Pipeline.StyleCards.For(p.NarrativeStyle, p.Complexity);
        Assert.Equal("kids", card["narrativeStyle"].S());
    }

    [Fact]
    public async Task Interests_MoreThanTwo_Rejected()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (status, body) = await Http.PostJsonAsync(app.Client, "/api/v1/routes/generate", new
        {
            origin = Demo.Center,
            preferences = new { transport = "walk", timeBudgetMinutes = 60, interests = new[] { "legends", "architecture", "viewsPhoto" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("interests", body!.ToJsonString());
    }

    [Fact]
    public async Task Schema_EssentialsFirst_GroupsAndPresets()
    {
        await using var app = await GuideTestApp.StartAsync();
        var schema = JsonNode.Parse(await app.Client.GetStringAsync("/api/v1/preferences/schema"))!;
        Assert.Equal("2.0", schema["version"].S());
        Assert.Equal(["essentials", "more", "advanced"], schema["groups"]!.Arr().Select(g => g["name"].S()).ToList());
        var fields = schema["fields"]!.Arr().ToList();
        Assert.Equal(["transport", "timeBudgetMinutes", "interests", "presentation"],
            fields.Where(f => f["group"].S() == "essentials").Select(f => f["name"].S()).ToList());
        var time = fields.Single(f => f["name"].S() == "timeBudgetMinutes");
        Assert.Equal([30, 60, 120, 240], time["presets"]!.AsArray().Select(x => x!.GetValue<int>()).ToList());
        Assert.Contains("kids", fields.Single(f => f["name"].S() == "narrativeStyle")["values"].Strings());
        Assert.Contains(fields, f => f["name"].S() == "stepFree" && f["group"].S() == "more");
    }

    [Fact]
    public async Task MustVisit_FarPoint_IncludedWithHonestWarning()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new
        {
            origin = new { latitude = 58.5225, longitude = 31.2700 },
            preferences = new { transport = "walk", timeBudgetMinutes = 30 },
            constraints = new { mustVisitObjectIds = new[] { "demo:yuriev" } },
        });
        Assert.Contains(r["points"]!.Arr(), p => p["object"]!["id"].S() == "demo:yuriev");
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("обязательными точками"));
        var checks = r["diagnostics"]!["service"]!["routePlan"]!["checks"]!.Arr().ToList();
        Assert.True(checks.Single(c => c["name"].S() == "mustVisit")["passed"]!.GetValue<bool>());
        Assert.True(r["diagnostics"]!["service"]!["routePlan"]!["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Finish_FixedPlace_PathEndsThere()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new
        {
            origin = new { latitude = 58.5225, longitude = 31.2700 },
            preferences = new { transport = "walk", timeBudgetMinutes = 60 },
            constraints = new { finish = new { latitude = 58.5190, longitude = 31.2890 } },
        });
        Assert.False(r["isLoop"]!.GetValue<bool>());
        var legs = r["diagnostics"]!["service"]!["legs"]!.Arr().ToList();
        Assert.Equal("финиш", legs[^1]["to"].S());
        Assert.True(r["estimatedTotalMinutes"]!.GetValue<int>() <= 60);
        Assert.True(r["diagnostics"]!["service"]!["routePlan"]!["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task StepFree_HonestAboutMissingAccessData()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = new { latitude = 58.5225, longitude = 31.2700 },
            preferences = new { transport = "walk", timeBudgetMinutes = 60, stepFree = true },
        });
        Assert.Contains(r["warnings"].Strings(), w => w.StartsWith("Без лестниц"));
    }

    [Fact]
    public void Planner_StepFreeObjectsExcluded_KidsLegLimit_FinishLegNotBacktrack()
    {
        var origin = new GeoPoint(58.52, 31.27);
        CatalogItem I(string id, double lon) => new(new ObjectRef { Id = id, Name = id, Location = new GeoPoint(58.52, lon), Categories = [ObjectCategory.Temple] }, Significance: 0.5);
        var stops = new[] { I("a", 31.275), I("b", 31.280) }.Select(i => new PlanStop { Members = [i], Score = 1, VisitSeconds = 600 }).ToList();
        var finish = new GeoPoint(58.52, 31.268); // финиш почти у старта: пользователь сам так выбрал
        var pts = new List<GeoPoint> { origin };
        pts.AddRange(stops.Select(s => s.Location));
        pts.Add(finish);
        int n = pts.Count;
        var sec = new double[n, n];
        var met = new double[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++) { met[i, j] = Geo.DistanceMeters(pts[i], pts[j]) * 1.3; sec[i, j] = met[i, j] / RoutePlanner.Speed(Transport.Walk); }
        var input = new PlanInput
        {
            Origin = origin, Stops = stops, Matrix = new TravelMatrix(sec, met, true), Transport = Transport.Walk,
            BudgetSeconds = 3600, Loop = false, Finish = finish, MaxLegSeconds = 15 * 60,
        };
        var plan = RoutePlanner.Plan(input);
        Assert.Equal(2, plan.Order.Count);
        Assert.Equal([0, 1], plan.Order);
        Assert.True(plan.Valid, string.Join("; ", plan.Checks.Select(c => c.Detail)));
        Assert.True(plan.TravelSeconds > sec[0, 1] + sec[1, 2]); // дорога до финиша учтена
        Assert.Contains(plan.Checks, c => c.Name == "walkLeg");
    }
}
