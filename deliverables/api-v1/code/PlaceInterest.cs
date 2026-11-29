using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Единый механизм «почему эта точка вам»: и для карты «Куда дальше» в рассказе, и для маршрута /routes/generate.
/// Интерес посетителя → категории мест; совпадение категорий + значимость среди соседних мест → короткая причина
/// и степень интереса ★★★/★★/★. Только по данным каталога, без модели и без привязки к конкретным объектам.
/// </summary>
public static class PlaceInterest
{
    /// <summary>Категории мест, подходящие под интерес.</summary>
    public static IReadOnlyList<ObjectCategory> Categories(Interest i) => i switch
    {
        Interest.Architecture => [ObjectCategory.Architecture, ObjectCategory.Temple, ObjectCategory.HistoricBuilding],
        Interest.HistoryPeople => [ObjectCategory.HistoricBuilding, ObjectCategory.Monument, ObjectCategory.Museum, ObjectCategory.Archaeology],
        Interest.Legends => [ObjectCategory.Temple, ObjectCategory.Monument, ObjectCategory.Archaeology],
        Interest.IconsFrescoes => [ObjectCategory.Temple, ObjectCategory.Museum],
        Interest.ViewsPhoto => [ObjectCategory.Viewpoint, ObjectCategory.PublicSpace, ObjectCategory.Architecture],
        _ => [],
    };

    /// <summary>Интерес по-русски — для текста причины.</summary>
    public static string Label(Interest i) => i switch
    {
        Interest.Architecture => "архитектура",
        Interest.HistoryPeople => "история и люди",
        Interest.Legends => "легенды",
        Interest.IconsFrescoes => "иконы и фрески",
        Interest.ViewsPhoto => "виды и фото",
        _ => "",
    };

    /// <summary>Ключи интересов рассказа (StoryLab: icons, war, …) → интересы API.</summary>
    public static Interest? FromKey(string key) => key.ToLowerInvariant() switch
    {
        "architecture" or "architecture_details" => Interest.Architecture,
        "history" or "people" or "war" or "curiosities" or "historypeople" => Interest.HistoryPeople,
        "legends" => Interest.Legends,
        "icons" or "frescoes" or "religion" or "iconsfrescoes" => Interest.IconsFrescoes,
        "views" or "nature" or "viewsphoto" => Interest.ViewsPhoto,
        _ => null,
    };

    public static List<Interest> FromKeys(IEnumerable<string> keys) => keys.Select(FromKey).OfType<Interest>().Distinct().ToList();

    /// <summary>Первый интерес посетителя, под который подходит место; null — не подходит ни под один.</summary>
    public static Interest? Match(CatalogItem c, IReadOnlyList<Interest> interests)
    {
        foreach (var i in interests)
            if (c.Object.Categories.Intersect(Categories(i)).Any()) return i;
        return null;
    }

    /// <summary>Подходит ли место: под интерес, а без интересов — храмы и памятники (главное в историческом городе).</summary>
    public static bool Fits(CatalogItem c, IReadOnlyList<Interest> interests) => interests.Count == 0
        ? c.Object.Categories.Contains(ObjectCategory.Temple) || c.Object.Categories.Contains(ObjectCategory.Monument)
        : Match(c, interests) is not null;

    /// <summary>«Одно из главных мест рядом»: в верхней пятой части соседних мест по значимости (не меньше трёх мест).</summary>
    public static HashSet<CatalogItem> Main(IReadOnlyCollection<CatalogItem> pool)
    {
        var take = Math.Max(3, pool.Count / 5);
        return pool.OrderByDescending(c => c.Significance ?? c.Popularity ?? 0).Take(take).ToHashSet();
    }

    /// <summary>Короткая причина со строчной буквы: «по вашему интересу (архитектура) и одно из главных мест рядом».</summary>
    public static string Reason(CatalogItem c, IReadOnlyList<Interest> interests, bool main)
    {
        var m = Match(c, interests);
        var mine = m is { } i ? $"по вашему интересу ({Label(i)})" : null;
        return (mine, main) switch
        {
            ({ } x, true) => x + " и одно из главных мест рядом",
            ({ } x, false) => x,
            (null, true) => "одно из главных мест рядом",
            _ => "рядом, если будет время",
        };
    }

    /// <summary>Степень интереса по месту в списке, отсортированном по интересу: первые 2–3 — ★★★, следующие 3 — ★★, остальные — ★.</summary>
    public static int Level(int rank, int count)
    {
        var n3 = count >= 6 ? 3 : 2;
        return rank < n3 ? 3 : rank < n3 + 3 ? 2 : 1;
    }
}
