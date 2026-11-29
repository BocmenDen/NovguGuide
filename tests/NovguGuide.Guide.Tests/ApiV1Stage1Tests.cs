using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Providers.Real;
using NovguGuide.Guide.Services;
using NovguGuide.Guide.Services.Story;
using NovguGuide.Server.V1;

namespace NovguGuide.Guide.Tests;

/// <summary>Этап 1: «рядом» (radius, отсев мелочи, порядок, фото), kind fortress/monastery, быстрая суть, маршрут на en. Без сети.</summary>
public class ApiV1Stage1Tests
{
    static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    static CatalogItem Item(string id, string name, ObjectCategory[] cats, double sig, double lat = 58.52, double lon = 31.28, string? hint = null) =>
        new(new ObjectRef { Id = id, Name = name, Categories = [.. cats], Location = new GeoPoint(lat, lon), KindHint = hint }, Significance: sig);

    [Fact]
    public void KindHint_FromOsmTags()
    {
        Assert.Equal("fortress", OsmCatalog.KindHint(new() { ["historic"] = "citadel" }));
        Assert.Equal("fortress", OsmCatalog.KindHint(new() { ["historic"] = "castle", ["castle_type"] = "kremlin" }));
        Assert.Equal("monastery", OsmCatalog.KindHint(new() { ["amenity"] = "monastery" }));
        Assert.Equal("monastery", OsmCatalog.KindHint(new() { ["historic"] = "monastery" }));
        Assert.Null(OsmCatalog.KindHint(new() { ["amenity"] = "place_of_worship" }));
        Assert.Equal("building", OsmCatalog.KindHint(new() { ["man_made"] = "tower", ["tower:type"] = "defensive" }));
        Assert.Equal("building", OsmCatalog.KindHint(new() { ["historic"] = "yes", ["man_made"] = "tower", ["tower:type"] = "bell_tower" }));
        Assert.Equal("building", OsmCatalog.KindHint(new() { ["amenity"] = "place_of_worship", ["building"] = "tower", ["historic"] = "tower" }));
    }

    [Theory]
    [InlineData("Новгородский кремль", "fortress")]
    [InlineData("Юрьев монастырь", "monastery")]
    [InlineData("Свято-Юрьев мужской монастырь", "monastery")]
    [InlineData("Собор Юрьева монастыря", null)]
    [InlineData("Спасская башня кремля", "building")]
    [InlineData("Златоустовская башня", "building")]
    [InlineData("Софийская звонница", "building")]
    [InlineData("Магдебургские врата", "building")]
    [InlineData("Часозвоня", "building")]
    [InlineData("Колокольня Знаменского собора", null)]
    [InlineData("Софийский собор", null)]
    public void KindByName_GenericWordsOnly(string name, string? expected) => Assert.Equal(expected, V1Map.KindByName(name));

    [Fact]
    public void Place_KindUsesHintThenNameThenCategories()
    {
        Assert.Equal("fortress", V1Map.Place(new ObjectRef { Id = "a", Name = "Детинец", Categories = [ObjectCategory.HistoricBuilding], KindHint = "fortress" }, "ru").Kind);
        Assert.Equal("monastery", V1Map.Place(new ObjectRef { Id = "b", Name = "Хутынский монастырь", Categories = [ObjectCategory.Temple] }, "ru").Kind);
        Assert.Equal("temple", V1Map.Place(new ObjectRef { Id = "c", Name = "Церковь", Categories = [ObjectCategory.Temple] }, "ru").Kind);
        // KindHint переживает Plain()
        Assert.Equal("fortress", new ObjectRef { KindHint = "fortress" }.Plain().KindHint);
    }

    [Fact]
    public void CommonsImage_FromTags_OnlyCommons()
    {
        Assert.Equal("https://commons.wikimedia.org/wiki/Special:FilePath/A_b.jpg?width=480", OsmCatalog.CommonsImage(new() { ["wikimedia_commons"] = "File:A b.jpg" }));
        Assert.Equal("https://commons.wikimedia.org/wiki/Special:FilePath/X.jpg?width=480", OsmCatalog.CommonsImage(new() { ["image"] = "https://commons.wikimedia.org/wiki/File:X.jpg" }));
        Assert.Null(OsmCatalog.CommonsImage(new() { ["image"] = "https://example.invalid/x.jpg" }));
        Assert.Null(OsmCatalog.CommonsImage(new() { ["wikimedia_commons"] = "Category:Kremlin" }));
    }

    [Fact]
    public void Nearby_DropsMinor_SignificantFirst()
    {
        var at = new GeoPoint(58.52, 31.28);
        var items = new[]
        {
            Item("statue", "Скульптура «Птица»", [ObjectCategory.Monument], 0.1, 58.5201, 31.2801),        // мелочь, ближе всех
            Item("place", "Сквер", [ObjectCategory.Other], 0.2, 58.5202, 31.2802),                         // мелочь
            Item("memorial", "Памятник с Википедией", [ObjectCategory.Monument], 0.55, 58.5205, 31.2805),
            Item("church", "Церковь без охраны", [ObjectCategory.Temple], 0.2, 58.5203, 31.2803),
            Item("kremlin", "Кремль", [ObjectCategory.HistoricBuilding], 0.9, 58.523, 31.276, "fortress"),
            Item("far", "Собор далеко", [ObjectCategory.Temple], 1, 58.6, 31.4),                           // вне радиуса
        };
        var ranked = NearbyPlaces.Rank(items, at, 1000, 10).Select(c => c.Object.Id).ToList();
        Assert.Equal(["kremlin", "memorial", "church"], ranked);
        Assert.Equal(["kremlin"], NearbyPlaces.Rank(items, at, 1000, 1).Select(c => c.Object.Id));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(5001)]
    public async Task Objects_RadiusOutOfRange_Is400(int radius)
    {
        await using var app = await GuideTestApp.StartAsync();
        using var resp = await app.Client.GetAsync(FormattableString.Invariant($"/api/v1/objects?lat={Demo.Sofia.Latitude}&lon={Demo.Sofia.Longitude}&radius={radius}"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("bad_request", (await Http.ReadAsync(resp))!["code"].S());
    }

    [Fact]
    public async Task Objects_RadiusLimitsCircle()
    {
        await using var app = await GuideTestApp.StartAsync();
        async Task<List<string>> Ids(int radius) => JsonNode.Parse(await app.Client.GetStringAsync(
            FormattableString.Invariant($"/api/v1/objects?lat={Demo.Sofia.Latitude}&lon={Demo.Sofia.Longitude}&radius={radius}&limit=50")))!["objects"].Arr().Select(o => o["id"].S()).ToList();
        var near = await Ids(300);
        var wide = await Ids(5000);
        Assert.NotEmpty(near);
        Assert.True(wide.Count > near.Count);
        Assert.DoesNotContain("demo:yuriev", near);   // ≈ 4 км от Софии
        Assert.Contains("demo:yuriev", wide);
    }

    [Fact]
    public void FirstSentence_KeepsAbbreviations()
    {
        Assert.Equal("Церковь построена в XII в. на месте деревянной.", PlaceDescriber.FirstSentence("Церковь построена в XII в. на месте деревянной. Её перестраивали."));
        Assert.Equal("Важня — историческое здание на Сенной площади Великого Новгорода.", PlaceDescriber.FirstSentence("Важня (XVIII век) — историческое здание на Сенной площади Великого Новгорода. Построена в 1770-х."));
    }

    [Fact]
    public async Task Stream_ObjectEvent_HasEssenceAndCover()
    {
        await using var app = await GuideTestApp.StartAsync(
            new Dictionary<string, string?> { ["Guide:Story:ApiKey"] = "test-not-a-key" },
            (services, guide) =>
            {
                services.RemoveAll<StoryEngine>();
                services.AddSingleton(sp => new StoryEngine(sp.GetRequiredService<StoryServerOptions>(), guide, sp.GetRequiredService<NovguGuide.Server.ProviderSet>().Catalog,
                    NullLogger<StoryEngine>.Instance, _ => Task.FromResult(new StoryResult()), sp.GetRequiredService<PlaceDescriber>()));
            });
        using var resp = await app.Client.PostAsync("/api/v1/story?stream=true", new StringContent("{\"objectId\":\"demo:sofia\"}", Encoding.UTF8, "application/json"));
        var lines = (await resp.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        var obj = lines.First(l => l["type"].S() == "object");
        Assert.Equal(["type", "object", "essence", "cover"], obj.AsObject().Select(kv => kv.Key));
        Assert.Null(obj["essence"]);   // mock: без сети
        Assert.Equal("done", lines[^1]["type"].S());
    }

    [Fact]
    public async Task Route_En_MessagesAndWarningsInEnglish()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, b) = await app.PostAsync("/api/v1/routes", new { origin = new { lat = Demo.Center.Latitude, lon = Demo.Center.Longitude }, profile = new { language = "en", timeBudgetMinutes = 60 }, include = new[] { "demo:sofia", "osm:node/1" } });
        Assert.Equal(HttpStatusCode.OK, s);
        var texts = b!["warnings"].Strings().Append(b["message"]?.GetValue<string>() ?? "").ToList();
        Assert.Contains(texts, t => t.Contains("osm:node/1"));
        Assert.All(texts, t => Assert.DoesNotMatch("[а-яё]", t));
    }

    // ---------- правки по живой проверке этапа 1 ----------

    [Fact]
    public void Sentences_DoNotSplitInitialsAndTitles()
    {
        var text = "В 1969 году под руководством профессора М. К. Каргера произведены исследования [1]. Храм освятил архиеп. Евфимий. Его перестраивали в XVII в. Позже — в XIX в.";
        var s = StoryChecks.Sentences(text);
        Assert.Equal(4, s.Count);
        Assert.StartsWith("В 1969 году под руководством профессора М. К. Каргера", s[0]);
        Assert.Equal("Храм освятил архиеп. Евфимий.", s[1]);
        Assert.Equal(2, StoryChecks.Sentences("Построен при Петре I. Затем перестроен.").Count);   // римская цифра — конец предложения
    }

    [Fact]
    public void BlockItems_JsonKeysAreNotTitles()
    {
        Assert.True(StoryBlocks.IsKeyLike("style"));
        Assert.True(StoryBlocks.IsKeyLike("main_feature"));
        Assert.True(StoryBlocks.IsKeyLike("cards"));
        Assert.False(StoryBlocks.IsKeyLike("Звонница"));
        Assert.False(StoryBlocks.IsKeyLike("Pskov school"));
        var items = StoryBlocks.ParseItems(System.Text.Json.Nodes.JsonNode.Parse("{\"style\":\"Псковско-новгородская школа [1].\",\"Главка\":\"Небольшой купол [1].\"}"))!;
        Assert.Equal(["", "Главка"], items.Select(i => i.Title));
    }

    [Fact]
    public void Look_OnlyProfileLanguage()
    {
        Assert.Equal(["западный портал"], V1Map.Look(["bell tower", "западный портал", " ", "west portal"], "ru"));
        Assert.Equal(["bell tower", "западный портал"], V1Map.Look(["bell tower", "западный портал"], "en"));
    }

    [Fact]
    public void Reason_ConcreteAndVaried()
    {
        CatalogItem P(string id, ObjectCategory c, string? hint = null) => new(new ObjectRef { Id = id, Name = id, Categories = [c], KindHint = hint });
        Assert.Equal("формы и кладка старинного храма", PlaceInterest.Reason(P("a", ObjectCategory.Temple), [Interest.Architecture], false));
        // росписи, предания, «фотогеничность» — только если о них говорит описание; без данных — нейтрально
        Assert.Equal("старинный храм", PlaceInterest.Reason(P("b", ObjectCategory.Temple), [Interest.IconsFrescoes], false));
        Assert.Equal("росписи и иконы храма", PlaceInterest.Reason(P("b", ObjectCategory.Temple), [Interest.IconsFrescoes], false, about: "Сохранились фрески XII века."));
        Assert.Equal("старинный храм", PlaceInterest.Reason(P("b", ObjectCategory.Temple), [Interest.Legends], false));
        Assert.Equal("храм, о котором сложены предания", PlaceInterest.Reason(P("b", ObjectCategory.Temple), [Interest.Legends], false, about: "По преданию, храм построен за одну ночь."));
        Assert.Equal("старинный храм", PlaceInterest.Reason(P("b", ObjectCategory.Temple), [Interest.ViewsPhoto], false));
        var t14 = new CatalogItem(new ObjectRef { Id = "e", Name = "e", Categories = [ObjectCategory.Temple], Built = "1374", Heritage = 1 });
        Assert.Equal("храм XIV века — памятник федерального значения", PlaceInterest.Reason(t14, [Interest.IconsFrescoes], false));
        Assert.Equal("стены и башни крепости", PlaceInterest.Reason(P("c", ObjectCategory.HistoricBuilding, "fortress"), [Interest.Architecture], false));
        var mains = Enumerable.Range(0, 20).Select(n => PlaceInterest.Reason(P("osm:way/" + n, ObjectCategory.Temple), [Interest.Architecture], true)).Distinct().ToList();
        Assert.True(mains.Count >= 2, string.Join(" | ", mains));
        Assert.All(mains, m => Assert.StartsWith("формы и кладка старинного храма — ", m));
        Assert.DoesNotMatch("[а-яё]", PlaceInterest.Reason(P("d", ObjectCategory.Museum), [Interest.Museums], true, "en"));
    }

    [Fact]
    public void Progress_EveryStageHasCapBelowNext()
    {
        var stages = StoryProgress.Stages;
        for (var i = 0; i + 1 < stages.Length; i++)
            Assert.True(StoryProgress.Cap(stages[i]) < StoryProgress.Percent(stages[i + 1]), stages[i]);
        Assert.True(StoryProgress.Cap("search") > StoryProgress.Percent("search"));
        Assert.True(StoryProgress.Cap("read") > StoryProgress.Percent("read"));
    }

    [Fact]
    public async Task Stream_SearchStagePulses()
    {
        await using var app = await GuideTestApp.StartAsync(
            new Dictionary<string, string?> { ["Guide:Story:ApiKey"] = "test-not-a-key", ["Guide:Story:PulseSeconds"] = "0.02" },
            (services, guide) =>
            {
                services.RemoveAll<StoryEngine>();
                services.AddSingleton(sp => new StoryEngine(sp.GetRequiredService<StoryServerOptions>(), guide, sp.GetRequiredService<NovguGuide.Server.ProviderSet>().Catalog,
                    NullLogger<StoryEngine>.Instance, async call =>
                    {
                        await call.OnStage!("search");
                        await Task.Delay(400);   // долгий поиск источников
                        await call.OnStage!("read");
                        return new StoryResult();
                    }));
            });
        using var resp = await app.Client.PostAsync("/api/v1/story?stream=true", new StringContent("{\"objectId\":\"demo:sofia\"}", Encoding.UTF8, "application/json"));
        var lines = (await resp.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        var search = lines.Where(l => l["type"].S() == "progress" && l["stage"].S() == "search").Select(l => l["percent"]!.GetValue<int>()).ToList();
        Assert.True(search.Count >= 4, string.Join(",", search));
        Assert.All(search, p => Assert.InRange(p, 0, StoryProgress.Cap("search")));
        var all = lines.Where(l => l["type"].S() == "progress").Select(l => l["percent"]!.GetValue<int>()).ToList();
        Assert.Equal(all.Order(), all);
        Assert.Equal(all.Distinct().Count(), all.Count);
    }

    [Fact]
    public void SourceCache_FailedSearchIsTemporary()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var c = new ObjectSourceCache { ObjectId = "osm:way/1" };
        // поиск упал (Tavily 403 / сеть): покрыто, но только на TransientCacheMinutes
        StorySources.MarkCovered(c, ["", "architecture"], failed: true, now);
        c.UpdatedAt = now;
        StorySources.ExpireTransient(c, now.AddMinutes(1));
        Assert.Equal(["", "architecture"], c.CoveredInterests);
        StorySources.ExpireTransient(c, now.AddMinutes(StorySources.TransientCacheMinutes + 1));
        Assert.Empty(c.CoveredInterests);
        Assert.Empty(c.RetryAt);

        // поиск прошёл и нашёл страницы — окончательно, снятие отметки при повторе
        c.Pages.Add(new CachedPage { Url = "https://ru.wikipedia.org/wiki/X", Title = "X" });
        StorySources.MarkCovered(c, ["architecture"], failed: true, now);
        StorySources.MarkCovered(c, ["architecture"], failed: false, now);
        StorySources.ExpireTransient(c, now.AddDays(30));
        Assert.Equal(["architecture"], c.CoveredInterests);

        // «нет источников» без отметки (старый кэш) окончательным не считается
        var empty = new ObjectSourceCache { ObjectId = "osm:way/2", CoveredInterests = [""], UpdatedAt = now };
        StorySources.ExpireTransient(empty, now.AddMinutes(StorySources.TransientCacheMinutes + 1));
        Assert.Empty(empty.CoveredInterests);
    }
}
