using Microsoft.Extensions.Logging.Abstractions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>
/// Подбор /routes/suggest по ценности (значимость × интерес) на синтетическом каталоге, без сети и модели:
/// ★3 по интересу берётся раньше ★1 без интереса, время ≤ бюджета, бюджет добран или честное сообщение, осмотр по виду.
/// </summary>
public class RouteValueTests
{
    static readonly GeoPoint Origin = new(58.5200, 31.2800);

    /// <summary>Точка в dx, dy метрах от старта (на восток, на север).</summary>
    static GeoPoint At(double east, double north) => new(Origin.Latitude + north / 111_320.0, Origin.Longitude + east / (111_320.0 * Math.Cos(Origin.Latitude * Math.PI / 180)));

    static CatalogItem P(string id, string name, ObjectCategory cat, double sig, double east, double north, int? heritage = null, int? sitelinks = null, string? hint = null, string? built = null) =>
        new(new ObjectRef { Id = id, Name = name, Categories = [cat], Location = At(east, north), KindHint = hint, Heritage = heritage, Sitelinks = sitelinks, Built = built,
            SourceRefs = ["wikidata:Q" + Math.Abs(id.GetHashCode() % 100000)] }, Significance: sig);

    // Рядом со стартом — значимое «просто место» без интереса и мелкий памятник; чуть дальше — храмы и музей по интересам.
    static readonly List<CatalogItem> City =
    [
        P("t:scales", "Весы", ObjectCategory.Other, 0.95, 180, 0, heritage: 2),
        P("t:dig", "Раскоп", ObjectCategory.Archaeology, 0.6, 0, 220),
        P("t:bust", "Бюст", ObjectCategory.Monument, 0.4, -200, 0),
        P("t:church1", "Церковь Спаса", ObjectCategory.Temple, 0.95, 600, 300, heritage: 2, sitelinks: 25, built: "1374"),
        P("t:church2", "Церковь Фёдора", ObjectCategory.Temple, 0.9, 700, -200, heritage: 2, sitelinks: 12, built: "1360..1361"),
        P("t:cathedral", "Собор Николы", ObjectCategory.Temple, 0.95, -500, 500, heritage: 2, sitelinks: 18, built: "1113"),
        P("t:small", "Церковь Прокопия", ObjectCategory.Temple, 0.5, 300, -450, sitelinks: 2),
        P("t:museum", "Музей икон", ObjectCategory.Museum, 0.9, -400, -300, sitelinks: 10),
        P("t:fort", "Крепость", ObjectCategory.HistoricBuilding, 0.9, -800, 0, hint: "fortress", sitelinks: 30),
    ];

    sealed class Catalog(List<CatalogItem> items, params string[] containing) : IObjectCatalog
    {
        public Task<IReadOnlySet<string>> ContainingAsync(GeoPoint p, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(containing.ToHashSet());
        public string Name => "synthetic";
        public bool HasPopularity => false;
        public Task<IReadOnlyList<CatalogItem>> SearchAsync(string q, GeoPoint? n, string? c, int l, CancellationToken ct) => Task.FromResult<IReadOnlyList<CatalogItem>>([]);
        public Task<IReadOnlyList<CatalogItem>> NearbyAsync(GeoPoint c, int r, int l, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CatalogItem>>(items.Where(i => Geo.DistanceMeters(c, i.Object.Location!) <= r).ToList());
        public Task<CatalogItem?> FindAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Object.Id == id));
    }

    static async Task<RouteSuggestion> Suggest(Interest[] interests, int minutes, bool kids = false, IObjectCatalog? catalog = null, Transport transport = Transport.Walk)
    {
        var options = new GuideOptions { Mode = GuideMode.Mock };
        options.Routing.CenterLatitude = Origin.Latitude; options.Routing.CenterLongitude = Origin.Longitude;
        // модель не нужна: с бюджетом времени интерес и порядок считает код
        var svc = new RouteService(options, catalog ?? new Catalog(City), routing: null, llm: null!, NullLogger<RouteService>.Instance);
        return await svc.SuggestAsync(new RouteRequest
        {
            Origin = Origin,
            Preferences = new Preferences { Interests = [.. interests], TimeBudgetMinutes = minutes, Transport = transport, WithKids = kids },
        }, CancellationToken.None);
    }

    static void AssertValueFirst(RouteSuggestion s, Interest[] interests, int minutes)
    {
        // точка не по интересу отмечена, только если ни одна неотмеченная ★3 по интересу уже не влезла бы даже вместо неё
        var byId = City.ToDictionary(c => c.Object.Id);
        var weak = s.Points.Where(p => p.Preselected && PlaceValue.Match(byId[p.Object.Id], interests) <= PlaceValue.NoMatch).ToList();
        if (weak.Count == 0) return;
        var cap = Math.Max(5, minutes / (minutes <= 45 ? 4 : 2));
        var free = minutes - s.Points.Where(p => p.Preselected && !weak.Contains(p)).Sum(p => Math.Min(cap, p.VisitMinutes));
        var fits = s.Points.Where(p => !p.Preselected && p.InterestLevel == 3 && PlaceValue.Match(byId[p.Object.Id], interests) >= 0.8 && Math.Min(cap, p.VisitMinutes) + 5 <= free / 2.0).Select(p => p.Object.Name).ToList();
        Assert.True(fits.Count == 0, $"не отмечены ★3, хотя влезли бы: {string.Join(", ", fits)}; отмечены без интереса: {string.Join(", ", weak.Select(w => w.Object.Name))}");
    }

    [Fact]
    public async Task IconsFrescoes_StrongTemplesBeforeUnrelatedNearby()
    {
        Interest[] i = [Interest.IconsFrescoes, Interest.Architecture];
        var s = await Suggest(i, 120);
        var picked = s.Points.Where(p => p.Preselected).Select(p => p.Object.Id).ToList();
        Assert.Contains("t:church1", picked);
        Assert.Contains("t:cathedral", picked);
        Assert.DoesNotContain("t:scales", picked);
        AssertValueFirst(s, i, 120);
        Assert.Equal(3, s.Points.Single(p => p.Object.Id == "t:church1").InterestLevel);
        Assert.Equal(1, s.Points.Single(p => p.Object.Id == "t:scales").InterestLevel is 1 or 2 ? 1 : 0);
        // причины разные и из данных объекта (век, охрана, известность)
        var templeReasons = s.Points.Where(p => p.Object.Id.Contains("church") || p.Object.Id.Contains("cathedral")).Select(p => p.Reason).ToList();
        Assert.Equal(templeReasons.Count, templeReasons.Distinct().Count());
        Assert.Contains(templeReasons, r => r.Contains("XIV века"));
    }

    [Fact]
    public async Task Museums_MuseumPickedFirst_VisitByKind()
    {
        Interest[] i = [Interest.Museums];
        var s = await Suggest(i, 60);
        var museum = s.Points.Single(p => p.Object.Id == "t:museum");
        Assert.True(museum.Preselected);
        Assert.Equal(3, museum.InterestLevel);
        Assert.InRange(museum.VisitMinutes, 40, 60);
        AssertValueFirst(s, i, 60);
        // с ребёнком музей короче
        var kids = await Suggest(i, 60, kids: true);
        Assert.True(kids.Points.Single(p => p.Object.Id == "t:museum").VisitMinutes < museum.VisitMinutes);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(240)]
    public async Task Architecture_WithinBudget_AndFilledOrHonest(int minutes)
    {
        Interest[] i = [Interest.Architecture];
        var options = new GuideOptions { Mode = GuideMode.Mock };
        options.Routing.CenterLatitude = Origin.Latitude; options.Routing.CenterLongitude = Origin.Longitude;
        var svc = new RouteService(options, new Catalog(City), routing: null, llm: null!, NullLogger<RouteService>.Instance);
        var route = await svc.GenerateAsync(new RouteRequest
        {
            Origin = Origin, Preferences = new Preferences { Interests = [.. i], TimeBudgetMinutes = minutes, Transport = Transport.Walk },
        }, CancellationToken.None);
        Assert.NotNull(route.EstimatedTotalMinutes);
        Assert.True(route.EstimatedTotalMinutes <= minutes, $"{route.EstimatedTotalMinutes} > {minutes}");
        // бюджет добран на 85–100 % или честно сказано, сколько вышло
        Assert.True(route.EstimatedTotalMinutes >= 0.85 * minutes || route.Message is { Length: > 0 }, $"{route.EstimatedTotalMinutes} из {minutes}, message {route.Message}");
        if (minutes >= 240) Assert.Contains(route.Points, p => p.Object.Id == "t:fort");   // на полдня главное по интересу — в маршруте
        var s = await Suggest(i, minutes);
        AssertValueFirst(s, i, minutes);
    }

    [Fact]
    public async Task StartInsideComplex_MainSightStillCandidateAndPicked()
    {
        // старт во дворе комплекса (кремль): сам комплекс — место старта, но его собор и музей — остановки
        var inner = new List<CatalogItem>(City)
        {
            new(new ObjectRef { Id = "t:kremlin", Name = "Кремль", Categories = [ObjectCategory.HistoricBuilding], KindHint = "fortress", Location = At(-50, 50), Sitelinks = 40, Heritage = 1 }, Significance: 0.95, Complex: "Кремль"),
            new(new ObjectRef { Id = "t:sofia", Name = "Собор Софии", Categories = [ObjectCategory.Temple], Location = At(0, 300), Sitelinks = 45, Heritage = 1, Built = "1050" }, Significance: 1, Complex: "Кремль"),
            new(new ObjectRef { Id = "t:reserve", Name = "Музей-заповедник", Categories = [ObjectCategory.Museum], Location = At(60, 250), Sitelinks = 20 }, Significance: 0.9, Complex: "Кремль"),
        };
        var s = await Suggest([Interest.IconsFrescoes, Interest.Architecture], 120, catalog: new Catalog(inner, "t:kremlin"));
        var sofia = s.Points.Single(p => p.Object.Id == "t:sofia");
        Assert.True(sofia.Preselected);
        Assert.InRange(sofia.VisitMinutes, 15, 20);
        Assert.Equal(3, sofia.InterestLevel);
        Assert.DoesNotContain(s.Points, p => p.Object.Id == "t:kremlin");
        // музеи: главный музей комплекса — ★3; архив, хоть и отмечен музеем, не по интересу
        var m = await Suggest([Interest.Museums], 120, catalog: new Catalog(inner, "t:kremlin"));
        Assert.Equal(3, m.Points.Single(p => p.Object.Id == "t:reserve").InterestLevel);
        var archive = new CatalogItem(new ObjectRef { Id = "a", Name = "Государственный архив области", Categories = [ObjectCategory.Museum] });
        Assert.Equal(PlaceValue.NoMatch, PlaceValue.Match(archive, [Interest.Museums]));
    }

    [Fact]
    public async Task SameObject_SameVisit_InEveryScenario_AndKinds()
    {
        var inner = new List<CatalogItem>(City)
        {
            new(new ObjectRef { Id = "t:sofia2", Name = "Собор Софии", Categories = [ObjectCategory.Temple], Location = At(100, 600), Sitelinks = 45, Heritage = 1 }, Significance: 1, Complex: "Кремль"),
            new(new ObjectRef { Id = "t:reserve2", Name = "Музей-заповедник", Categories = [ObjectCategory.Museum], Location = At(150, 650), Sitelinks = 20 }, Significance: 0.9, Complex: "Кремль"),
        };
        int? VisitOf(RouteSuggestion s, string id) => s.Points.FirstOrDefault(p => p.Object.Id == id)?.VisitMinutes;
        var a = await Suggest([Interest.IconsFrescoes, Interest.Architecture], 120, catalog: new Catalog(inner));
        var m = await Suggest([Interest.Museums], 120, catalog: new Catalog(inner));
        Assert.NotNull(VisitOf(m, "t:reserve2"));
        if (VisitOf(a, "t:reserve2") is { } va) Assert.Equal(VisitOf(m, "t:reserve2"), va);
        Assert.True(VisitOf(a, "t:fort") is null or >= 30);
        // видовая точка с «монастырь» в подписи — viewpoint; без Wikidata — не ★★★
        var view = new CatalogItem(new ObjectRef { Id = "t:v", Name = "Вид на монастырь", Categories = [ObjectCategory.Viewpoint], KindHint = "monastery" });
        Assert.Equal("viewpoint", PlaceInterest.KindOf(view));
        Assert.True(PlaceValue.MinorView(view));
        // музей: о чём экспозиция — из описания, без него — просто «музей»
        var museum = City.Single(c => c.Object.Id == "t:museum");
        Assert.StartsWith("собрание икон", PlaceInterest.Reason(museum, [Interest.Museums], false, about: "Собрание древнерусских икон XII–XVII веков."));
        Assert.StartsWith("художественное собрание", PlaceInterest.Reason(museum, [Interest.Museums], false, about: "Музей русской живописи."));
        Assert.StartsWith("музей", PlaceInterest.Reason(museum, [Interest.Museums], false));
    }

    // ---------- Б2: маршрут от любого старта ----------

    /// <summary>Окраина: центр города в ~4,5 км, рядом (2,5 км) только мелочь и один храм.</summary>
    static readonly List<CatalogItem> EdgeCity =
    [
        P("e:junk1", "Уточки", ObjectCategory.Monument, 0.1, 100, 100),
        P("e:junk2", "Стул", ObjectCategory.Monument, 0.1, -200, 150),
        P("e:near", "Храм у дома", ObjectCategory.Temple, 0.5, 400, 300, sitelinks: 2),
        P("e:sofia", "Собор Софии", ObjectCategory.Temple, 1.0, 3800, 2500, heritage: 1, sitelinks: 45, built: "1050"),
        P("e:church", "Церковь в центре", ObjectCategory.Temple, 0.9, 3900, 2400, heritage: 2, sitelinks: 15, built: "1360"),
        P("e:museum", "Музей в центре", ObjectCategory.Museum, 0.9, 3700, 2600, sitelinks: 12),
    ];

    [Fact]
    public void WalkRadius_GrowsWithBudget()
    {
        Assert.Equal(2500, RouteService.RadiusFor(Transport.Walk));
        Assert.Equal(2500, RouteService.RadiusFor(Transport.Walk, 60));
        Assert.InRange(RouteService.RadiusFor(Transport.Walk, 120), 3500, 5000);
        Assert.InRange(RouteService.RadiusFor(Transport.Walk, 495), 15000, 20000);
        Assert.Equal(25000, RouteService.RadiusFor(Transport.Walk, 600 * 4));   // потолок
        Assert.Equal(25000, RouteService.RadiusFor(Transport.Car, 30));
    }

    [Fact]
    public async Task EdgeStart_LongWalk_ReachesTheCentre_NotJunk()
    {
        var s = await Suggest([Interest.IconsFrescoes, Interest.Architecture], 495, catalog: new Catalog(EdgeCity));
        var picked = s.Points.Where(p => p.Preselected).Select(p => p.Object.Id).ToList();
        Assert.Contains("e:sofia", picked);
        Assert.DoesNotContain("e:junk1", picked);   // мелочь не по интересам не предвыбирается
        Assert.DoesNotContain("e:junk2", picked);
        Assert.DoesNotContain(s.Points, p => p.Object.Id is "e:junk1" or "e:junk2");
        Assert.True(s.Route!.EstimatedTotalMinutes is > 0, "в итог входит дорога до центра");
    }

    [Fact]
    public async Task MustInclude_IsAlwaysThere_Preselected_AndSaysOverBudgetInOnePhrase()
    {
        var req = new RouteRequest
        {
            Origin = Origin,
            Preferences = new Preferences { Interests = [Interest.Architecture], TimeBudgetMinutes = 30, Transport = Transport.Walk },
            Constraints = new RouteConstraints { MustVisitObjectIds = ["t:fort", "t:museum"] },
        };
        var options = new GuideOptions { Mode = GuideMode.Mock };
        options.Routing.CenterLatitude = Origin.Latitude; options.Routing.CenterLongitude = Origin.Longitude;
        var svc = new RouteService(options, new Catalog(City), routing: null, llm: null!, NullLogger<RouteService>.Instance);
        var s = await svc.SuggestAsync(req, CancellationToken.None);
        foreach (var id in new[] { "t:fort", "t:museum" })
        {
            var p = s.Points.Single(x => x.Object.Id == id);
            Assert.True(p.Preselected);
            Assert.True(p.Required);
        }
        Assert.Contains(s.Points, p => !p.Required);   // остальное — обычные предложения
        Assert.Matches(@"^С выбранными местами выходит ≈ \d+ мин — больше времени, чем вы указали\.$", s.Message);
        Assert.DoesNotContain(s.Warnings, w => w.StartsWith("С обязательными"));
        Assert.DoesNotContain("Крепость", s.Message);   // без перечня названий
    }

    // ---------- Б3: откуда начать ----------

    static readonly List<CatalogItem> TwoDistricts =
    [
        // восток: плотный район из четырёх значимых мест
        P("s:e1", "Собор Востока", ObjectCategory.Temple, 0.95, 3000, 0, heritage: 1, sitelinks: 30),
        P("s:e2", "Церковь Востока", ObjectCategory.Temple, 0.8, 3100, 100, heritage: 2, sitelinks: 10),
        P("s:e3", "Музей Востока", ObjectCategory.Museum, 0.8, 2900, -150, sitelinks: 9),
        P("s:e4", "Башня Востока", ObjectCategory.HistoricBuilding, 0.7, 3050, 200, hint: "fortress", sitelinks: 8),
        // север: два места
        P("s:n1", "Церковь Севера", ObjectCategory.Temple, 0.85, 0, 4000, heritage: 2, sitelinks: 12),
        P("s:n2", "Часовня Севера", ObjectCategory.Temple, 0.6, 50, 4100, sitelinks: 4),
        // мелочь, которой не должно быть ни в счёте, ни в примерах
        P("s:junk", "Уточки", ObjectCategory.Monument, 0.1, 3000, 50),
    ];

    [Fact]
    public void Starts_RankByValueDensity_NoJunk_NoSeen_WithMinutes()
    {
        var found = RouteStarts.Find(TwoDistricts, [Interest.IconsFrescoes, Interest.Architecture], Origin);
        Assert.Equal(2, found.Count);
        Assert.Equal("Собор Востока", found[0].Main.Object.Name);
        Assert.Equal(4, found[0].Count);   // уточки не считаются
        Assert.Equal(["s:e1", "s:e2", "s:e3"], found[0].Examples.Select(e => e.Object.Id).Order());   // ≤ 3, самые ценные
        Assert.DoesNotContain(found.SelectMany(f => f.Examples), e => e.Object.Id == "s:junk");
        Assert.Equal("Церковь Севера", found[1].Main.Object.Name);
        Assert.InRange(found[0].WalkMinutes, 40, 60);   // ≈ 3 км × 1,3 / 1,25 м/с ≈ 52 мин
        Assert.InRange(found[0].CarMinutes, 5, 12);
        Assert.True(found[0].WalkMinutes > found[0].CarMinutes);
        // уже виденное (seen) в районы не идёт: тот, что без собора, всё равно районом остаётся
        var unseen = RouteStarts.Find(TwoDistricts.Where(c => c.Object.Id != "s:e1"), [Interest.IconsFrescoes, Interest.Architecture], Origin);
        Assert.Equal(3, unseen[0].Count);
        // «рядом мало»: районы ближе 600 м к старту не предлагаем
        var near = new List<CatalogItem>(TwoDistricts) { P("s:o1", "Храм у старта", ObjectCategory.Temple, 0.9, 100, 0, heritage: 2, sitelinks: 20), P("s:o2", "Храм у старта 2", ObjectCategory.Temple, 0.9, 150, 0, heritage: 2, sitelinks: 20) };
        Assert.DoesNotContain(RouteStarts.Find(near, [Interest.Architecture], Origin, 3, excludeNearMeters: 600), f => f.Examples.Any(e => e.Object.Id == "s:o1"));
        Assert.Equal(3, RouteStarts.Find(near, [Interest.Architecture], Origin).Count);
    }

    [Fact]
    public async Task StartsAsync_FromTheCatalog_AndSparseFlagInSuggest()
    {
        var options = new GuideOptions { Mode = GuideMode.Mock };
        options.Routing.CenterLatitude = Origin.Latitude; options.Routing.CenterLongitude = Origin.Longitude;
        var svc = new RouteService(options, new Catalog(TwoDistricts), routing: null, llm: null!, NullLogger<RouteService>.Instance);
        var req = new RouteRequest { Origin = Origin, Preferences = new Preferences { Interests = [Interest.Architecture], TimeBudgetMinutes = 60, Transport = Transport.Walk } };
        var starts = await svc.StartsAsync(req, CancellationToken.None);
        Assert.InRange(starts.Count, 1, 3);
        Assert.Equal("Собор Востока", starts[0].Main.Object.Name);
        // seen
        req.History = new History { ViewedObjects = [new ViewedObject { ObjectId = "s:e1", ViewedAt = DateTimeOffset.UtcNow }] };
        Assert.DoesNotContain((await svc.StartsAsync(req, CancellationToken.None)).SelectMany(a => a.Examples), e => e.Object.Id == "s:e1");
        // за час пешком рядом (2,5 км) ничего нет — предложение просит районы
        req.History = null;
        var s = await svc.SuggestAsync(req, CancellationToken.None);
        Assert.True(s.SparseHere);
    }

    // ---------- Б5: просмотры статей, мелочь ----------

    [Fact]
    public void Trifle_FunnyMonumentWithoutHeritageAndArticles()
    {
        Assert.True(PlaceValue.IsTrifle(P("f:chair", "Стул", ObjectCategory.Monument, 0.4, 0, 0, sitelinks: 1)));
        Assert.False(PlaceValue.IsTrifle(P("f:her", "Памятник", ObjectCategory.Monument, 0.4, 0, 0, heritage: 3, sitelinks: 1)));   // охраняется
        Assert.False(PlaceValue.IsTrifle(P("f:wide", "Памятник известный", ObjectCategory.Monument, 0.4, 0, 0, sitelinks: 12)));      // о нём много статей
        Assert.False(PlaceValue.IsTrifle(P("f:temple", "Храм", ObjectCategory.Temple, 0.4, 0, 0, sitelinks: 1)));                      // храм не мелочь
        Assert.True(PlaceValue.IsTrifle(P("f:low", "Табличка", ObjectCategory.Monument, 0.2, 0, 0)));                                   // слабая значимость и так мелочь
    }

    [Fact]
    public void Views_RaiseSignificance_OnlyForThatPlace()
    {
        var a = P("v:a", "Храм А", ObjectCategory.Temple, 0.5, 0, 0, sitelinks: 10);
        var b = P("v:b", "Храм Б", ObjectCategory.Temple, 0.5, 0, 0, sitelinks: 10);
        var before = PlaceValue.Significance(a);
        var saved = PlaceValue.ViewsLookup;
        PlaceValue.ViewsLookup = o => o.Id == "v:a" ? 30000 : null;
        try
        {
            Assert.True(PlaceValue.Significance(a) > before + 0.05);
            Assert.Equal(before, PlaceValue.Significance(b));   // у остальных просмотров нет — значимость прежняя
        }
        finally { PlaceValue.ViewsLookup = saved; }
    }

    [Fact]
    public async Task Trifle_NeverPreselected_StarOne_OnTheWayLabel()
    {
        var city = new List<CatalogItem>(City) { P("f:duck", "Уточки", ObjectCategory.Monument, 0.45, 650, 350, sitelinks: 1) };
        var s = await Suggest([Interest.IconsFrescoes, Interest.Architecture], 240, catalog: new Catalog(city));
        var duck = s.Points.SingleOrDefault(p => p.Object.Id == "f:duck");
        Assert.NotNull(duck);                       // рядом с выбранным — как добор «по пути»
        Assert.False(duck!.Preselected);
        Assert.Equal(1, duck.InterestLevel);
        Assert.Equal("Памятник по пути.", duck.Reason);
        Assert.DoesNotContain(s.Route!.Points, p => p.Object.Id == "f:duck");
        Assert.True(s.Points.Count(p => !p.Preselected && p.Reason.EndsWith("по пути.")) <= 2);
    }

    [Fact]
    public async Task Museums_OneHour_HonestOneMuseumMessage()
    {
        // два музея по 40–60 мин в час не влезают: «успеете 1 музей (…); для двух — от N ч»
        List<CatalogItem> two =
        [
            P("t:m1", "Музей икон", ObjectCategory.Museum, 0.9, -300, 0, sitelinks: 10),
            P("t:m2", "Музей города", ObjectCategory.Museum, 0.85, 400, 200, sitelinks: 8),
        ];
        var s = await Suggest([Interest.Museums], 60, catalog: new Catalog(two));
        Assert.Single(s.Points, p => p.Preselected);
        Assert.Matches(@"^За 1 час пешком успеете 1 музей \(\d+ мин\); для двух — от \d(,5)? ч\.$", s.Message);   // одна фраза, без названий
    }

    [Fact]
    public async Task ViewsPhoto_ViewpointsBeforeTemples()
    {
        var city = new List<CatalogItem>(City)
        {
            P("t:vp", "Вид на реку", ObjectCategory.Viewpoint, 0.3, 300, 300),
            P("t:emb", "Набережная", ObjectCategory.Viewpoint, 0.3, -300, 300),
        };
        var s = await Suggest([Interest.ViewsPhoto], 120, kids: true, catalog: new Catalog(city), transport: Transport.Car);
        var picked = s.Points.Where(p => p.Preselected).Select(p => p.Object.Id).ToList();
        Assert.Contains("t:vp", picked);
        Assert.Contains("t:emb", picked);
        Assert.StartsWith("Вид, который хочется снять", s.Points.Single(p => p.Object.Id == "t:vp").Reason);
    }

    [Fact]
    public void Value_StrongMatchBeatsUnrelated_VisitMinutesByKind()
    {
        var byId = City.ToDictionary(c => c.Object.Id);
        Interest[] icons = [Interest.IconsFrescoes];
        Assert.True(PlaceValue.Value(byId["t:church1"], icons) > 3 * PlaceValue.Value(byId["t:scales"], icons));
        Assert.Equal(3, PlaceValue.Level(byId["t:church1"], icons));
        Assert.Equal(1, PlaceValue.Level(byId["t:small"], [Interest.Museums]));
        Assert.Equal(5, PlaceValue.VisitMinutes(byId["t:bust"]));
        Assert.Equal(10, PlaceValue.VisitMinutes(byId["t:small"]));
        Assert.InRange(PlaceValue.VisitMinutes(byId["t:cathedral"]), 15, 20);
        Assert.InRange(PlaceValue.VisitMinutes(byId["t:museum"]), 40, 60);
        Assert.True(PlaceValue.VisitMinutes(byId["t:fort"]) >= 30);
        Assert.Equal("XIV века", PlaceValue.Century("1360..1361"));
        Assert.Equal("XII века", PlaceValue.Century("1113"));
        Assert.Equal("XIV века", PlaceValue.Century("C14"));
        Assert.Null(PlaceValue.Century("yes"));
    }
}
