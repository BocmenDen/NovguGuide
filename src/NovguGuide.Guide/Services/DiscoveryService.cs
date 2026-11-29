using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>Поиск объекта по названию и объекты рядом — только записи каталога, без модели.</summary>
public sealed class DiscoveryService(IObjectCatalog catalog, ILogger<DiscoveryService> log)
{
    public async Task<SearchResult> SearchAsync(SearchRequest req, CancellationToken ct)
    {
        var query = (req.Query ?? "").Trim();
        var errors = new Dictionary<string, string[]>();
        if (query.Length is < 2 or > InputLimits.MaxQueryLength) errors["query"] = [$"Длина запроса 2..{InputLimits.MaxQueryLength} символов."];
        if (req.Limit is < 1 or > InputLimits.MaxSearchLimit) errors["limit"] = [$"Допустимо 1..{InputLimits.MaxSearchLimit}."];
        if (req.City is { Length: > 100 }) errors["city"] = ["Не длиннее 100 символов."];
        if (errors.Count > 0) throw new GuideValidationException("Некорректный запрос поиска.", errors);
        InputValidator.Location(req.Location, "location", required: false);

        var items = await catalog.SearchAsync(query, req.Location, req.City, req.Limit, ct);
        var result = new SearchResult
        {
            Items = items.Select(i =>
            {
                var o = i.Object.Plain();
                if (req.Location is not null && o.Location is not null) o.DistanceMeters = Math.Round(Geo.DistanceMeters(req.Location, o.Location));
                return o;
            }).ToList(),
        };
        if (result.Items.Count == 0) result.Warnings.Add("Ничего не найдено — уточните название или город.");
        if (result.Items.Any(o => o.IsDemo)) result.Warnings.Add("DEMO: демонстрационный каталог mock-режима.");
        log.LogInformation("Search: {Count} items", result.Items.Count);
        return result;
    }

    public async Task<NearbyResult> NearbyAsync(NearbyRequest req, CancellationToken ct)
    {
        InputValidator.Location(req.Location, "location", required: true);
        var errors = new Dictionary<string, string[]>();
        if (req.RadiusMeters is < 50 or > InputLimits.MaxNearbyRadius) errors["radiusMeters"] = [$"Допустимо 50..{InputLimits.MaxNearbyRadius}."];
        if (req.Limit is < 1 or > InputLimits.MaxNearbyLimit) errors["limit"] = [$"Допустимо 1..{InputLimits.MaxNearbyLimit}."];
        if (errors.Count > 0) throw new GuideValidationException("Некорректный запрос «рядом».", errors);
        var prefs = InputValidator.Prefs(req.Preferences);
        var history = InputValidator.History(req.History);
        var viewed = history.ViewedObjects.Select(v => v.ObjectId).ToHashSet();

        var items = await catalog.NearbyAsync(req.Location!, req.RadiusMeters, Math.Min(100, req.Limit * 3), ct);
        var result = new NearbyResult();
        foreach (var i in items)
        {
            if (i.Object.Location is null) continue;
            bool isViewed = viewed.Contains(i.Object.Id);
            var match = i.Object.Categories.Intersect(prefs.ObjectCategories).ToList();
            var reasons = new List<string>();
            if (match.Count > 0) reasons.Add("Совпадает с выбранными категориями.");
            if (isViewed) reasons.Add("Уже просмотрено.");
            result.Items.Add(new NearbyItem
            {
                Object = i.Object.Plain(),
                DistanceMeters = Math.Round(Geo.DistanceMeters(req.Location!, i.Object.Location)),
                Reasons = reasons,
                Viewed = isViewed,
            });
        }
        // Сначала интересное и непросмотренное, затем ближе.
        result.Items = result.Items
            .OrderBy(x => prefs.AvoidViewed && x.Viewed)
            .ThenByDescending(x => prefs.ObjectCategories.Count == 0 || x.Object.Categories.Intersect(prefs.ObjectCategories).Any())
            .ThenBy(x => x.DistanceMeters).ThenBy(x => x.Object.Id, StringComparer.Ordinal)
            .Take(req.Limit).ToList();
        if (result.Items.Count == 0) result.Warnings.Add("В радиусе не найдено объектов каталога.");
        if (result.Items.Any(x => x.Object.IsDemo)) result.Warnings.Add("DEMO: демонстрационный каталог mock-режима.");
        return result;
    }
}
