using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using SkiaSharp;

namespace NovguGuide.Guide.Mock;

// Mock-провайдеры внешних зависимостей. Все результаты помечены как демонстрационные.

public sealed class MockCatalog(DemoData data) : IObjectCatalog
{
    public string Name => "mock-catalog";
    public bool HasPopularity => true;

    public Task<IReadOnlyList<CatalogItem>> SearchAsync(string query, GeoPoint? near, string? city, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = data.Objects
            .Select(o => (o, score: new[] { o.Name }.Concat(o.Aliases).Max(n => TextNorm.MatchScore(query, n))))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenBy(x => near is null || x.o.Location is null ? 0 : Geo.DistanceMeters(near, x.o.Location))
            .Take(limit)
            .Select(x => new CatalogItem(x.o.ToRef(), x.o.Popularity, x.o.Popularity, x.o.Complex))
            .ToList();
        return Task.FromResult<IReadOnlyList<CatalogItem>>(items);
    }

    public Task<IReadOnlyList<CatalogItem>> NearbyAsync(GeoPoint center, int radiusMeters, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = data.Objects.Where(o => o.Location is not null)
            .Select(o => (o, d: Geo.DistanceMeters(center, o.Location!)))
            .Where(x => x.d <= radiusMeters)
            .OrderBy(x => x.d)
            .Take(limit)
            .Select(x => new CatalogItem(x.o.ToRef(), x.o.Popularity, x.o.Popularity, x.o.Complex))
            .ToList();
        return Task.FromResult<IReadOnlyList<CatalogItem>>(items);
    }

    public Task<CatalogItem?> FindAsync(string id, CancellationToken ct) =>
        Task.FromResult(data.Find(id) is { } o ? new CatalogItem(o.ToRef(), o.Popularity) : null);
}

/// <summary>
/// Mock визуального поиска. Демонстрационное правило: средний цвет фото сравнивается с demoPhotoColor объектов
/// (тестовые «фото» — однотонные изображения). Результат имитирует выдачу Yandex: заголовки страниц с названием
/// объекта, без ID — дальше работает то же сопоставление по названиям, что и для реального провайдера.
/// </summary>
public sealed class MockVisualSearch(DemoData data) : IVisualSearchProvider
{
    public string Name => "mock-visual";
    public bool IsPaid => false;

    public Task<IReadOnlyList<VisualHit>> SearchAsync(byte[] jpeg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var avg = AverageColor(jpeg);
        var hits = new List<VisualHit>();
        if (Near(avg, Parse(data.AmbiguousPhotoColor)))
        {
            foreach (var id in data.AmbiguousObjectIds)
                if (data.Find(id) is { } o)
                    hits.Add(new VisualHit(Name, o.Name + " — фото (DEMO)", $"https://demo.novguguide.invalid/pages/{id}", "Демонстрационная выдача визуального поиска"));
            return Task.FromResult<IReadOnlyList<VisualHit>>(hits);
        }
        foreach (var o in data.Objects.Where(o => Near(avg, Parse(o.DemoPhotoColor))))
        {
            hits.Add(new VisualHit(Name, o.Name + " — фото (DEMO)", $"https://demo.novguguide.invalid/pages/{o.Id}", "Демонстрационная выдача визуального поиска"));
            hits.Add(new VisualHit(Name, o.Aliases.FirstOrDefault() ?? o.Name, $"https://demo.novguguide.invalid/pages/{o.Id}/2", null));
        }
        return Task.FromResult<IReadOnlyList<VisualHit>>(hits);
    }

    static (int R, int G, int B) Parse(string hex)
    {
        var h = hex.TrimStart('#');
        return (Convert.ToInt32(h[..2], 16), Convert.ToInt32(h[2..4], 16), Convert.ToInt32(h[4..6], 16));
    }

    static bool Near((int R, int G, int B) a, (int R, int G, int B) b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) <= 45;

    static (int R, int G, int B) AverageColor(byte[] image)
    {
        using var bmp = SKBitmap.Decode(image);
        if (bmp is null) return (0, 0, 0);
        long r = 0, g = 0, b = 0, n = 0;
        for (int y = 0; y < bmp.Height; y += 4)
            for (int x = 0; x < bmp.Width; x += 4)
            {
                var c = bmp.GetPixel(x, y);
                r += c.Red; g += c.Green; b += c.Blue; n++;
            }
        return n == 0 ? (0, 0, 0) : ((int)(r / n), (int)(g / n), (int)(b / n));
    }
}

public sealed class MockSources(DemoData data) : ISourceProvider
{
    public string Name => "mock-sources";
    public bool IsPaid => false;

    public Task<IReadOnlyList<SourceDocument>> FindAsync(ObjectRef obj, string language, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var o = data.Find(obj.Id);
        IReadOnlyList<SourceDocument> docs = o is null ? [] : o.Sources.Select(s => new SourceDocument(new Source
        {
            Id = s.Id, Url = s.Url, Title = s.Title, Publisher = s.Publisher, RetrievedAt = DemoData.RetrievedAt, IsDemo = true, Tier = s.Tier,
        }, s.Text, s.Tier)).ToList();
        return Task.FromResult(docs);
    }
}

/// <summary>Сервис текста сайтов в mock-режиме: демо-тексты источников по их URL.</summary>
public sealed class MockSourceTextProvider(DemoData data) : ISourceTextProvider
{
    public string Name => "mock-site-text";

    public Task<SourceDocument> GetTextAsync(Uri url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var s = data.Objects.SelectMany(o => o.Sources).FirstOrDefault(x => x.Url == url.ToString())
            ?? throw ProviderException.Unavailable(Name, "Страница не найдена в демо-данных.");
        return Task.FromResult(new SourceDocument(new Source
        {
            Id = s.Id, Url = s.Url, Title = s.Title, Publisher = s.Publisher, RetrievedAt = DemoData.RetrievedAt, IsDemo = true, Tier = s.Tier,
        }, s.Text, s.Tier));
    }
}

public sealed class MockHistoricalImages(DemoData data) : IHistoricalImageProvider
{
    public string Name => "mock-archive";

    public Task<IReadOnlyList<ImageAsset>> FindAsync(ObjectRef obj, int? yearFrom, int? yearTo, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var o = data.Find(obj.Id);
        IReadOnlyList<ImageAsset> list = o is null ? [] : o.Images
            .Where(i => yearFrom is null || i.YearTo is null || i.YearTo >= yearFrom)
            .Where(i => yearTo is null || i.YearFrom is null || i.YearFrom <= yearTo)
            .Take(limit)
            .Select(i => new ImageAsset
            {
                Status = ImageStatus.Available, Kind = ImageKind.Mock, Url = i.Url, Caption = i.Caption,
                Attribution = i.Attribution, License = i.License, YearFrom = i.YearFrom, YearTo = i.YearTo,
                Warnings = ["DEMO: демонстрационное изображение mock-архива, не архивный снимок."],
            }).ToList();
        return Task.FromResult(list);
    }
}

public sealed class MockReconstruction : IReconstructionProvider
{
    public string Name => "mock-reconstruction";

    public Task<ImageAsset> GenerateAsync(ObjectRef obj, TimelineEvent ev, string description, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ImageAsset
        {
            Status = ImageStatus.Available,
            Kind = ImageKind.Reconstruction,
            Url = $"https://demo.novguguide.invalid/reconstructions/{Ids.Stable("r-", obj.Id, ev.Id)}.png",
            Caption = $"Гипотетическая реконструкция: {ev.Title} ({ev.DateLabel})",
            SourceIds = [.. ev.SourceIds],
            Attribution = "Сгенерировано mock-генератором (DEMO)",
            License = "демонстрационное изображение",
            Warnings =
            [
                "Гипотетическая реконструкция по текстовому описанию — не архивное изображение и не облик объекта в указанный год.",
                "DEMO: изображение-заглушка mock-генератора.",
            ],
        });
    }
}

/// <summary>Mock геосервиса: участки = прямая × 1,3; скорость пешком 4,5 км/ч, велосипед 14, машина 30. Можно «выключить» (unavailable).</summary>
public sealed class MockRouting(bool available = true) : IRoutingProvider
{
    public string Name => "mock-routing";

    public Task<WalkingRoute?> WalkAsync(IReadOnlyList<GeoPoint> points, CancellationToken ct) => RouteAsync(points, Transport.Walk, ct);

    public Task<Services.TravelMatrix?> TableAsync(IReadOnlyList<GeoPoint> points, Transport mode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!available) return Task.FromResult<Services.TravelMatrix?>(null);
        int n = points.Count;
        var sec = new double[n, n];
        var met = new double[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                met[i, j] = Math.Round(Geo.DistanceMeters(points[i], points[j]) * Geo.DetourFactor);
                sec[i, j] = Math.Round(met[i, j] / Services.RoutePlanner.Speed(mode));
            }
        return Task.FromResult<Services.TravelMatrix?>(new Services.TravelMatrix(sec, met, FromRoutingService: true));
    }

    public Task<WalkingRoute?> RouteAsync(IReadOnlyList<GeoPoint> points, Transport mode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!available || points.Count < 2) return Task.FromResult<WalkingRoute?>(null);
        var legs = points.Zip(points.Skip(1), (a, b) =>
        {
            var d = Math.Round(Geo.DistanceMeters(a, b) * Geo.DetourFactor);
            return new RouteLeg(d, Math.Round(d / Services.RoutePlanner.Speed(mode)));
        }).ToList();
        var geometry = new GeoJsonLineString { Coordinates = points.Select(p => new[] { p.Longitude, p.Latitude }).ToList() };
        return Task.FromResult<WalkingRoute?>(new WalkingRoute(legs, geometry, IsDemo: true));
    }
}
