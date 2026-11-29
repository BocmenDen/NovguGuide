using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Providers.Real;

namespace NovguGuide.Guide.Tests;

/// <summary>
/// Разбор ответов реальных бесплатных API на записанных образцах формата (сеть не используется).
/// Сами сервисы (PastVu, OSRM, Overpass, Википедия) проверяются отдельно — см. README, раздел «Проверка реальных адаптеров».
/// </summary>
public class RealAdapterTests
{
    internal sealed class Canned(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    static ObjectRef Sofia => new() { Id = "osm:way/1", Name = "Софийский собор", Location = Demo.Sofia, Aliases = ["Собор Святой Софии"] };

    [Fact]
    public async Task PastVu_FiltersByTitle_ReadsYears_AndBuildsUrls()
    {
        // Формат ответа photo.giveNearestPhotos (структура проверена на реальном API, значения — тестовые).
        const string body = """
            {"result":{"photos":[
              {"s":5,"cid":101,"file":"a/b/c/abc.jpg","title":"Софийский собор. Вид с юга","year":1910,"year2":1915,"geo":[58.5216,31.2756]},
              {"s":5,"cid":102,"file":"d/e/f/def.jpg","title":"Памятник 1000-летию России","year":1963,"geo":[58.5215,31.2755]},
              {"s":5,"cid":103,"file":"g/h/i/ghi.jpg","title":"Софийский собор","year":1975,"geo":[58.5216,31.2756]}
            ]},"rid":"x"}
            """;
        var handler = new Canned(_ => (HttpStatusCode.OK, body));
        var p = new PastVuImages(new HttpClient(handler), new GuideOptions());
        var all = await p.FindAsync(Sofia, null, null, 10, CancellationToken.None);
        Assert.Equal(2, all.Count);
        var first = all[0];
        Assert.Equal(ImageKind.Archival, first.Kind);
        Assert.Equal("https://pastvu.com/_p/d/a/b/c/abc.jpg", first.Url);
        Assert.Equal("https://pastvu.com/p/101", first.PageUrl);
        Assert.Equal((1910, 1915), (first.YearFrom!.Value, first.YearTo!.Value));
        Assert.Contains("PastVu", first.Attribution);
        Assert.NotEmpty(first.Warnings);

        var window = await p.FindAsync(Sofia, 1960, 1990, 10, CancellationToken.None);
        Assert.Equal(103, int.Parse(window.Single().PageUrl!.Split('/').Last()));
        Assert.Contains("method=photo.giveNearestPhotos", handler.Seen[0].RequestUri!.Query);
    }

    [Fact]
    public async Task PastVu_ErrorWithHttp200_IsDetected()
    {
        var handler = new Canned(_ => (HttpStatusCode.OK, """{"type":"BadParamsError","code":"BAD_PARAMS","message":"Invalid request parameters"}"""));
        var p = new PastVuImages(new HttpClient(handler), new GuideOptions());
        var ex = await Assert.ThrowsAsync<ProviderException>(() => p.FindAsync(Sofia, null, null, 5, CancellationToken.None));
        Assert.Equal("provider_bad_response", ex.Code);
    }

    [Fact]
    public async Task Osrm_ParsesLegsAndGeometry_NoRouteIsNull()
    {
        const string ok = """
            {"code":"Ok","routes":[{"legs":[{"duration":201.8,"distance":251.9},{"duration":100,"distance":120}],
              "geometry":{"type":"LineString","coordinates":[[31.2755,58.5215],[31.2770,58.5209],[31.2771,58.5200]]},"duration":301.8,"distance":371.9}]}
            """;
        var handler = new Canned(r => r.RequestUri!.AbsolutePath.Contains("31.9") ? (HttpStatusCode.OK, """{"code":"NoRoute","message":"x"}""") : (HttpStatusCode.OK, ok));
        var osrm = new OsrmRouting(new HttpClient(handler), new GuideOptions());
        var route = await osrm.WalkAsync([new GeoPoint(58.5215, 31.2755), new GeoPoint(58.5209, 31.2770), new GeoPoint(58.52, 31.2771)], CancellationToken.None);
        Assert.NotNull(route);
        Assert.Equal(2, route!.Legs.Count);
        Assert.Equal(251.9, route.Legs[0].DistanceMeters);
        Assert.Equal(31.2755, route.Geometry.Coordinates[0][0]);
        Assert.Contains("/route/v1/foot/31.2755,58.5215;", handler.Seen[0].RequestUri!.AbsolutePath);
        Assert.Null(await osrm.WalkAsync([new GeoPoint(58.5, 31.9), new GeoPoint(58.6, 31.95)], CancellationToken.None));
    }

    [Fact]
    public async Task Overpass_ObjectsInsideOnePolygon_ShareComplex_AndMirrorRetried()
    {
        const string objects = """
            {"elements":[
              {"type":"way","id":11,"center":{"lat":58.52218,"lon":31.27598},"tags":{"name":"Софийский собор","amenity":"place_of_worship","heritage":"2"}},
              {"type":"node","id":12,"lat":58.52121,"lon":31.27525,"tags":{"name":"Тысячелетие России","historic":"monument"}},
              {"type":"node","id":15,"lat":58.5187,"lon":31.2847,"tags":{"name":"Ярославово дворище","historic":"archaeological_site"}},
              {"type":"node","id":16,"lat":58.522,"lon":31.276,"tags":{"name":"Памятная доска","historic":"memorial","memorial":"plaque"}}
            ]}
            """;
        // Контур кремля (упрощённый прямоугольник).
        const string polygons = """
            {"elements":[{"type":"way","id":99,"tags":{"name":"Новгородский кремль","historic":"citadel"},
              "geometry":[{"lat":58.5195,"lon":31.2725},{"lat":58.5245,"lon":31.2725},{"lat":58.5245,"lon":31.2790},{"lat":58.5195,"lon":31.2790},{"lat":58.5195,"lon":31.2725}]}]}
            """;
        int calls = 0;
        var handler = new Canned(r =>
        {
            calls++;
            if (calls == 1) return (HttpStatusCode.GatewayTimeout, "{}"); // основной сервер перегружен — повтор на зеркале
            var q = r.Content!.ReadAsStringAsync().Result;
            return (HttpStatusCode.OK, q.Contains("geom") ? polygons : objects);
        });
        var catalog = new OsmCatalog(new HttpClient(handler), new GuideOptions(), new MemoryCache(new MemoryCacheOptions()));
        var items = await catalog.NearbyAsync(Demo.Sofia, 2000, 10, CancellationToken.None);
        Assert.Equal("Новгородский кремль", items.Single(i => i.Object.Id == "osm:way/11").Complex);
        Assert.Equal("Новгородский кремль", items.Single(i => i.Object.Id == "osm:node/12").Complex);
        Assert.Null(items.Single(i => i.Object.Id == "osm:node/15").Complex);
        Assert.DoesNotContain(items, i => i.Object.Id == "osm:node/16"); // табличка — не объект маршрута
        Assert.True(items.Single(i => i.Object.Id == "osm:way/11").Significance > items.Single(i => i.Object.Id == "osm:node/15").Significance);
        Assert.NotEqual(handler.Seen[0].RequestUri, handler.Seen[1].RequestUri);
    }

    [Fact]
    public async Task Overpass_IsInDown_StartComplexFromPolygons_CityNodeSkipped_FailedPolygonsNotCached()
    {
        const string objects = """
            {"elements":[
              {"type":"way","id":99,"center":{"lat":58.5210,"lon":31.2755},"tags":{"name":"Новгородский кремль","historic":"citadel","heritage":"1"}},
              {"type":"node","id":27017589,"lat":58.52099,"lon":31.27579,"tags":{"name":"Великий Новгород","place":"city","heritage":"1","admin_level":"4"}},
              {"type":"node","id":15,"lat":58.5187,"lon":31.2847,"tags":{"name":"Ярославово дворище","historic":"archaeological_site"}}
            ]}
            """;
        const string polygons = """
            {"elements":[{"type":"way","id":99,"tags":{"name":"Новгородский кремль","historic":"citadel"},
              "geometry":[{"lat":58.5195,"lon":31.2725},{"lat":58.5245,"lon":31.2725},{"lat":58.5245,"lon":31.2790},{"lat":58.5195,"lon":31.2790},{"lat":58.5195,"lon":31.2725}]}]}
            """;
        bool polygonsUp = false;
        var handler = new Canned(r =>
        {
            var q = r.Content!.ReadAsStringAsync().Result;
            if (q.Contains("is_in")) return (HttpStatusCode.GatewayTimeout, "{}");
            if (q.Contains("geom")) return polygonsUp ? (HttpStatusCode.OK, polygons) : (HttpStatusCode.GatewayTimeout, "{}");
            return (HttpStatusCode.OK, objects);
        });
        var catalog = new OsmCatalog(new HttpClient(handler), new GuideOptions(), new MemoryCache(new MemoryCacheOptions()));
        // Контуры недоступны: объекты отдаются без комплекса, но не кешируются — следующий запрос пробует снова.
        var first = await catalog.NearbyAsync(Demo.Sofia, 2000, 10, CancellationToken.None);
        Assert.All(first, i => Assert.Null(i.Complex));
        Assert.DoesNotContain(first, i => i.Object.Id == "osm:node/27017589"); // узел города — не точка маршрута
        polygonsUp = true;
        var second = await catalog.NearbyAsync(Demo.Sofia, 2000, 10, CancellationToken.None);
        Assert.Equal("Новгородский кремль", second.Single(i => i.Object.Id == "osm:way/99").Complex);
        // is_in отвечает 504 — старт в кремле определяется по уже загруженному контуру.
        Assert.Contains("osm:way/99", await catalog.ContainingAsync(Demo.Sofia, CancellationToken.None));
    }

    [Fact]
    public async Task Overpass_MuseumContourDown_OpenAirFallback_AndDedicationPlaqueSkipped()
    {
        // Сценарий C: контур Витославлиц (тяжёлый запрос музеев) не загрузился — объекты музея всё равно одна остановка.
        const string objects = """
            {"elements":[
              {"type":"relation","id":2907704,"center":{"lat":58.4920,"lon":31.2740},"tags":{"name":"Музей деревянного зодчества «Витославлицы»","tourism":"museum","landuse":"recreation_ground"}},
              {"type":"node","id":21,"lat":58.4945,"lon":31.2740,"tags":{"name":"Амбар","historic":"building"}},
              {"type":"node","id":22,"lat":58.4920,"lon":31.2795,"tags":{"name":"Мельница начала XX века","historic":"building"}},
              {"type":"node","id":23,"lat":58.5000,"lon":31.2740,"tags":{"name":"Далёкая церковь","amenity":"place_of_worship"}},
              {"type":"way","id":24,"center":{"lat":58.5010,"lon":31.2700},"tags":{"name":"Краеведческий музей","tourism":"museum","building":"yes"}},
              {"type":"node","id":25,"lat":58.5011,"lon":31.2703,"tags":{"name":"Экспонат у здания музея","historic":"memorial","memorial":"statue"}},
              {"type":"node","id":26,"lat":58.4930,"lon":31.2760,"tags":{"name":"Кочетову В. А.","historic":"memorial"}}
            ]}
            """;
        var handler = new Canned(r =>
        {
            var q = r.Content!.ReadAsStringAsync().Result;
            if (q.Contains("citadel")) return (HttpStatusCode.OK, """{"elements":[]}""");
            if (q.Contains("geom")) return (HttpStatusCode.GatewayTimeout, "{}");
            return (HttpStatusCode.OK, objects);
        });
        var catalog = new OsmCatalog(new HttpClient(handler), new GuideOptions(), new MemoryCache(new MemoryCacheOptions()));
        var items = await catalog.NearbyAsync(new GeoPoint(58.4935, 31.2850), 3000, 20, CancellationToken.None);
        const string museum = "Музей деревянного зодчества «Витославлицы»";
        Assert.Equal(museum, items.Single(i => i.Object.Id == "osm:relation/2907704").Complex);
        Assert.Equal(museum, items.Single(i => i.Object.Id == "osm:node/21").Complex);
        Assert.Equal(museum, items.Single(i => i.Object.Id == "osm:node/22").Complex);
        Assert.Null(items.Single(i => i.Object.Id == "osm:node/23").Complex); // дальше 400 м — своя остановка
        Assert.Null(items.Single(i => i.Object.Id == "osm:node/25").Complex); // музей-здание — не территория
        Assert.DoesNotContain(items, i => i.Object.Id == "osm:node/26");      // посвящение «Кочетову В. А.» — доска, не остановка
    }

    [Fact]
    public async Task Overpass_CityCatalog_LoadedOnce_ThenNearbyAndContainingFromMemory()
    {
        // Каталог города целиком: один запрос объектов + контуры, дальше «рядом» и «где старт» без сети.
        const string objects = """
            {"elements":[
              {"type":"way","id":11,"center":{"lat":58.52218,"lon":31.27598},"tags":{"name":"Софийский собор","amenity":"place_of_worship","heritage":"1"}},
              {"type":"node","id":15,"lat":58.5187,"lon":31.2847,"tags":{"name":"Ярославово дворище","historic":"archaeological_site"}},
              {"type":"way","id":31,"center":{"lat":58.4672,"lon":31.2830},"tags":{"name":"церковь Спаса на Нередице","amenity":"place_of_worship","wikidata":"Q1964607"}}
            ]}
            """;
        const string polygons = """
            {"elements":[{"type":"way","id":99,"tags":{"name":"Новгородский кремль","historic":"citadel"},
              "geometry":[{"lat":58.5195,"lon":31.2725},{"lat":58.5245,"lon":31.2725},{"lat":58.5245,"lon":31.2790},{"lat":58.5195,"lon":31.2790},{"lat":58.5195,"lon":31.2725}]}]}
            """;
        var handler = new Canned(r =>
        {
            var q = r.Content!.ReadAsStringAsync().Result;
            if (q.Contains("citadel")) return (HttpStatusCode.OK, polygons);
            if (q.Contains("geom")) return (HttpStatusCode.OK, """{"elements":[]}""");
            return (HttpStatusCode.OK, objects);
        });
        var o = new GuideOptions();
        o.Catalog.CityRadiusMeters = 25000;
        var catalog = new OsmCatalog(new HttpClient(handler), o, new MemoryCache(new MemoryCacheOptions()));
        var walk = await catalog.NearbyAsync(Demo.Sofia, 2500, 50, CancellationToken.None);
        int afterLoad = handler.Seen.Count;
        Assert.Equal(3, afterLoad); // объекты + контуры комплексов + контуры музеев
        Assert.Equal("Новгородский кремль", walk.Single(i => i.Object.Id == "osm:way/11").Complex);
        Assert.DoesNotContain(walk, i => i.Object.Id == "osm:way/31"); // Нередица дальше 2,5 км
        var car = await catalog.NearbyAsync(new GeoPoint(58.4867, 31.2842), 25000, 50, CancellationToken.None);
        Assert.Contains(car, i => i.Object.Id == "osm:way/31");
        Assert.Contains("osm:way/99", await catalog.ContainingAsync(Demo.Sofia, CancellationToken.None));
        Assert.Equal(afterLoad, handler.Seen.Count); // ни одного нового запроса: ни «рядом», ни is_in
    }

    [Fact]
    public async Task Overpass_MapsTagsToObjectRefs()
    {
        const string body = """
            {"elements":[
              {"type":"way","id":11,"center":{"lat":58.52218,"lon":31.27598},"tags":{"name":"Софийский собор","amenity":"place_of_worship","building":"cathedral","wikidata":"Q1","wikipedia":"ru:Софийский собор (Великий Новгород)","heritage":"2","alt_name":"Собор Святой Софии"}},
              {"type":"node","id":12,"lat":58.52121,"lon":31.27525,"tags":{"name":"Тысячелетие России","historic":"monument"}},
              {"type":"node","id":13,"lat":58.6,"lon":31.3,"tags":{"name":"Далёкий объект","historic":"memorial"}},
              {"type":"node","id":14,"lat":58.522,"lon":31.276,"tags":{"historic":"memorial"}}
            ]}
            """;
        var handler = new Canned(_ => (HttpStatusCode.OK, body));
        var catalog = new OsmCatalog(new HttpClient(handler), new GuideOptions(), new MemoryCache(new MemoryCacheOptions()));
        var items = await catalog.NearbyAsync(Demo.Sofia, 500, 10, CancellationToken.None);
        Assert.Equal(["osm:way/11", "osm:node/12"], items.Select(i => i.Object.Id));
        var sofia = items[0].Object;
        Assert.Contains(ObjectCategory.Temple, sofia.Categories);
        Assert.Contains(ObjectCategory.HistoricBuilding, sofia.Categories);
        Assert.Contains("Собор Святой Софии", sofia.Aliases);
        Assert.Contains("wikidata:Q1", sofia.SourceRefs);
        Assert.Contains(ObjectCategory.Monument, items[1].Object.Categories);
        Assert.Equal(HttpMethod.Post, handler.Seen[0].Method);
        // Найденный объект запоминается — повторный запрос по ID не идёт в сеть (3 запроса: объекты, контуры комплексов и музеев).
        Assert.NotNull(await catalog.FindAsync("osm:way/11", CancellationToken.None));
        Assert.Equal(3, handler.Seen.Count); // объекты + контуры комплексов + контуры музеев
        Assert.Null(await catalog.FindAsync("demo:sofia", CancellationToken.None));
    }

    [Fact]
    public async Task Wikipedia_UsesTaggedArticle_AndReturnsRealUrl()
    {
        var handler = new Canned(_ => (HttpStatusCode.OK, """
            {"query":{"pages":[{"pageid":1,"title":"Софийский собор (Великий Новгород)","fullurl":"https://ru.wikipedia.org/wiki/X","extract":"Софийский собор — православный храм в Новгородском детинце, построенный в 1045—1050 годах."}]}}
            """));
        var wiki = new WikipediaSource(new HttpClient(handler), new GuideOptions());
        var obj = Sofia;
        obj.SourceRefs = ["wikipedia:ru:Софийский собор (Великий Новгород)"];
        var docs = await wiki.FindAsync(obj, "ru", CancellationToken.None);
        Assert.Equal("https://ru.wikipedia.org/wiki/X", docs.Single().Source.Url);
        Assert.Contains("CC BY-SA", docs[0].Source.Publisher);
        Assert.Single(handler.Seen); // без поиска — статья из тега
    }

    [Fact]
    public async Task Wikidata_WithoutQid_DoesNotGuess()
    {
        var handler = new Canned(_ => throw new InvalidOperationException("не должно быть запросов"));
        var wd = new WikidataSource(new HttpClient(handler), new GuideOptions());
        Assert.Empty(await wd.FindAsync(Sofia, "ru", CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "provider_rate_limited")]
    [InlineData(HttpStatusCode.BadGateway, "provider_unavailable")]
    [InlineData(HttpStatusCode.BadRequest, "provider_bad_response")]
    public async Task HttpErrors_AreMapped(HttpStatusCode status, string code)
    {
        var osrm = new OsrmRouting(new HttpClient(new Canned(_ => (status, "{}"))), new GuideOptions());
        var ex = await Assert.ThrowsAsync<ProviderException>(() => osrm.WalkAsync([new GeoPoint(58.5, 31.2), new GeoPoint(58.51, 31.21)], CancellationToken.None));
        Assert.Equal(code, ex.Code);
    }
}
