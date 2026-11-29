using System.Net;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers.Real;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>§4.4 плана: галерея старых снимков с описанием кодом, событием хронологии и точкой «тогда/сейчас».</summary>
public class GalleryTests
{
    static readonly ObjectRef Sofia = new() { Id = "osm:way/1", Name = "Софийский собор", Location = new GeoPoint(58.52218, 31.27598) };

    [Fact]
    public async Task PastVu_ShotPointAndDirection_ToStandHint_AndEvent()
    {
        const string body = """
            {"result":{"photos":[
              {"s":5,"cid":101,"file":"a/b/c/abc.jpg","title":"Софийский собор. Вид с юга","year":1910,"year2":1915,"geo":[58.5212,31.2760],"dir":"n"},
              {"s":5,"cid":103,"file":"g/h/i/ghi.jpg","title":"Софийский собор","year":1944,"geo":[58.5222,31.2760]},
              {"s":5,"cid":104,"file":"j/k/l/jkl.jpg","title":"Софийский собор издалека","year":1970,"geo":[58.60,31.40],"dir":"s"}
            ]},"rid":"x"}
            """;
        var p = new PastVuImages(new HttpClient(new RealAdapterTests.Canned(_ => (HttpStatusCode.OK, body))), new GuideOptions());
        var images = await p.FindAsync(Sofia, null, null, 10, CancellationToken.None);
        Assert.Equal("n", images[0].ShotDirection);
        Assert.NotNull(images[0].ShotFrom);

        var events = new List<TimelineEvent>
        {
            new() { Id = "e1", DateLabel = "1045–1050", YearFrom = 1045, YearTo = 1050, Title = "Строительство собора" },
            new() { Id = "e2", DateLabel = "1941–1944", YearFrom = 1941, YearTo = 1944, Title = "Повреждения в годы войны" },
        };
        var gallery = Gallery.Build(Sofia, images, events)!;
        Assert.Equal(3, gallery.Count);
        Assert.Equal([1910, 1944, 1970], gallery.Select(g => g.YearFrom!.Value));

        // ≈ 110 м к югу, камера на север — где встать для «тогда/сейчас».
        Assert.StartsWith("Тогда/сейчас: встаньте примерно в 110 м к югу от объекта, камера смотрит на север", gallery[0].StandHint);
        Assert.Contains("Снимок 1910–1915 гг.", gallery[0].Description);
        Assert.Null(gallery[0].EventId);                // нет события того же периода — не притягиваем
        Assert.Equal("e2", gallery[1].EventId);         // снимок 1944 — к событию 1941–1944
        Assert.Contains("Повреждения в годы войны", gallery[1].Description);
        Assert.Contains("почти от самого объекта", gallery[1].StandHint);
        Assert.Null(gallery[2].StandHint);              // точка съёмки за 10 км — ошибка привязки, туда не ведём
        Assert.All(gallery, g => Assert.Equal(ImageKind.Archival, g.Kind));
    }

    [Fact]
    public void NoImages_NoGallery()
    {
        Assert.Null(Gallery.Build(Sofia, [ImageAsset.Unavailable("нет")], []));
    }

    [Fact]
    public async Task Card_HasGallery_FromArchive_WithoutExtraLlmCalls()
    {
        await using var app = await GuideTestApp.StartAsync();
        var card = await app.OkAsync("/api/v1/objects/card", new
        {
            @object = new { id = "demo:sofia" },
            preferences = new { textLength = "short", legendDensity = "none", narrativeStyle = "story" },
        });
        var gallery = card["gallery"]!.Arr().ToList();
        Assert.NotEmpty(gallery);
        Assert.All(gallery, g => Assert.False(string.IsNullOrWhiteSpace(g["description"].S())));
        Assert.Contains(gallery, g => g["description"].S().Contains("Снимок 1944"));
    }
}
