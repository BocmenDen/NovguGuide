using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services;
using NovguGuide.Guide.Services.Story;

namespace NovguGuide.Server.V1;

/// <summary>
/// Минимальная справка вместо «ничего не нашлось»: когда источников о месте нет, рассказ собирается из того, что известно наверняка
/// (название, тип, век, охрана, адрес, другие названия, описание Wikidata) — кодом, без модели и без домыслов — и помечается
/// <c>sparse: true</c>. К ней прилагается карта «Рядом интересно».
/// </summary>
public static class SparseStory
{
    public static string TypeEn(StoryObjectType t) => t switch
    {
        StoryObjectType.Church => "church", StoryObjectType.Museum => "museum", StoryObjectType.Monument => "monument",
        StoryObjectType.Monastery => "monastery", StoryObjectType.Civil => "building", StoryObjectType.Fortress => "fortress",
        StoryObjectType.Archaeology => "archaeological site", _ => "little-known place",
    };

    /// <summary>Текст справки: только известное наверняка. Пустых «сведений» не выдумываем.</summary>
    public static string Text(StoryObject obj, ObjectRef? known, bool en)
    {
        var parts = new List<string>();
        var type = en ? TypeEn(obj.Type) : StoryPrompts.TypeName(obj.Type);
        if (type.Contains('/')) type = type.Split('/')[0].Trim();
        var century = PlaceValue.Century(known?.Built, en);
        var name = en ? PlaceNames.En(obj.Id, obj.Name) : obj.Name;
        parts.Add(en
            ? $"{name} is a {type}{(century is null ? "" : $", {century}")}."
            : $"{name} — {type}{(century is null ? "" : $" {century}")}.");
        if (known?.Heritage is 1 or 2) parts.Add(en ? "It is a heritage site of federal importance." : "Охраняется как памятник федерального значения.");
        else if (known?.Heritage is 3 or 4) parts.Add(en ? "It is a regional heritage site." : "Охраняется как памятник регионального значения.");
        var address = known?.Address ?? obj.Hint;
        if (!string.IsNullOrWhiteSpace(address)) parts.Add(en ? $"Address: {PlaceNames.Translit(address)}." : $"Адрес: {address}.");
        var others = obj.Aliases.Where(a => !string.Equals(a, obj.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (others.Count > 0) parts.Add(en ? $"Also known as: {string.Join("; ", others.Select(PlaceNames.TranslitName))}." : $"Также известен как: {string.Join("; ", others)}.");
        parts.Add(en ? "We could not find detailed sources about this place, so only what is known for sure is shown." : "Подробных сведений о месте найти не удалось — здесь только то, что известно наверняка.");
        return string.Join(' ', parts);
    }

    public static async Task<StoryV1> BuildAsync(IObjectCatalog catalog, PlacePhotos? photos, string requestedId, StoryObject obj, string language, string? essence, PhotoV1? cover,
        IReadOnlyCollection<string> seen, CancellationToken ct)
    {
        var en = language == "en";
        CatalogItem? item = null;
        try { item = await catalog.FindAsync(requestedId, ct); } catch (ProviderException) { }
        var known = item?.Object;
        var story = new StoryV1
        {
            Object = new StoryObjectV1
            {
                Id = requestedId, Name = obj.Name, Type = en ? TypeEn(obj.Type) : StoryPrompts.TypeName(obj.Type),
                Built = PlaceValue.Century(known?.Built, en), Address = known?.Address ?? obj.Hint,
                Status = known?.Heritage is 1 or 2 ? (en ? "federal heritage site" : "памятник федерального значения") : known?.Heritage is 3 or 4 ? (en ? "regional heritage site" : "памятник регионального значения") : null,
                Website = known?.Website, Lat = obj.Location?.Latitude, Lon = obj.Location?.Longitude,
            },
            Essence = string.IsNullOrWhiteSpace(essence) ? null : essence,
            Cover = cover,
            Sparse = true,
            Blocks =
            [
                new BlockV1 { Id = "sparse", Title = en ? "Little is known about this place" : "О месте известно немного", Form = "text", Text = Text(obj, known, en) },
            ],
        };
        // «Рядом интересно»: значимые места в ~700 м (без мелочи и уже виденного)
        if (obj.Location is { } at)
        {
            IReadOnlyList<CatalogItem> nearby = [];
            try { nearby = await catalog.NearbyAsync(at, 700, 200, ct); } catch (ProviderException) { }
            var points = NearbyPlaces.Rank(nearby.Where(c => c.Object.Id != requestedId && !seen.Contains(c.Object.Id)
                                                              && !string.Equals(c.Object.Name, obj.Name, StringComparison.OrdinalIgnoreCase)), at, 700, 5).ToList();
            if (points.Count > 0)
            {
                story.Map = new MapV1
                {
                    Title = en ? "Nearby" : "Рядом интересно",
                    Points = points.Select(c => new MapPointV1
                    {
                        Place = V1Map.Place(c.Object.Plain(), language), Level = PlaceValue.Level(c, []),
                        Reason = Cap(PlaceInterest.Reason(c, [], false, language)),
                    }).ToList(),
                };
                if (photos is not null) await photos.FillPlacesAsync(story.Map.Points.Select(p => p.Place), catalog, V1Endpoints.PhotoWaitSeconds, ct);
            }
        }
        return story;
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..] + (s.EndsWith('.') ? "" : ".");
}
