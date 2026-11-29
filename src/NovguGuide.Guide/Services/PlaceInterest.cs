using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Единый механизм «почему эта точка вам»: и для карты «Куда дальше» в рассказе, и для маршрута /routes/generate.
/// Интерес посетителя → категории мест; совпадение категорий + значимость среди соседних мест → короткая причина
/// и степень интереса ★★★/★★/★. Только по данным каталога, без модели и без привязки к конкретным объектам.
/// </summary>
public static partial class PlaceInterest
{
    /// <summary>Категории мест, подходящие под интерес.</summary>
    public static IReadOnlyList<ObjectCategory> Categories(Interest i) => i switch
    {
        Interest.Architecture => [ObjectCategory.Architecture, ObjectCategory.Temple, ObjectCategory.HistoricBuilding],
        Interest.HistoryPeople => [ObjectCategory.HistoricBuilding, ObjectCategory.Monument, ObjectCategory.Museum, ObjectCategory.Archaeology],
        Interest.Legends => [ObjectCategory.Temple, ObjectCategory.Monument, ObjectCategory.Archaeology],
        Interest.IconsFrescoes => [ObjectCategory.Temple, ObjectCategory.Museum],
        Interest.ViewsPhoto => [ObjectCategory.Viewpoint, ObjectCategory.PublicSpace, ObjectCategory.Architecture],
        Interest.Museums => [ObjectCategory.Museum],
        _ => [],
    };

    /// <summary>Интерес для текста причины (со строчной буквы), ru или en.</summary>
    public static string Label(Interest i, string language) => language == "en" ? i switch
    {
        Interest.Architecture => "architecture",
        Interest.HistoryPeople => "history and people",
        Interest.Legends => "legends",
        Interest.IconsFrescoes => "icons and frescoes",
        Interest.ViewsPhoto => "views and photos",
        Interest.Museums => "museums",
        _ => "",
    } : Label(i);

    /// <summary>Интерес по-русски — для текста причины.</summary>
    public static string Label(Interest i) => i switch
    {
        Interest.Architecture => "архитектура",
        Interest.HistoryPeople => "история и люди",
        Interest.Legends => "легенды",
        Interest.IconsFrescoes => "иконы и фрески",
        Interest.ViewsPhoto => "виды и фото",
        Interest.Museums => "музеи",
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
        "museum" or "museums" => Interest.Museums,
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

    /// <summary>
    /// Короткая причина со строчной буквы — что именно здесь по интересу и насколько место значимо:
    /// «росписи и иконы в храме — одно из главных мест рядом», «раскопки и следы древнего города», «рядом, если будет время».
    /// Только по виду места и интересу (без модели и без привязки к объектам); формулировка «главного» чередуется, чтобы
    /// в списке не повторялась одна фраза.
    /// </summary>
    /// <param name="main">главное место (★★★) — только тогда хвост «одно из главных мест рядом».</param>
    /// <param name="about">начало статьи или описание места (Википедия/Wikidata): подтверждает росписи, предания, виды.
    /// Без подтверждения утверждения по интересу не делаем — нейтрально: вид места, век, охрана.</param>
    public static string Reason(CatalogItem c, IReadOnlyList<Interest> interests, bool main, string language = "ru", string? about = null)
    {
        var en = language == "en";
        var kind = KindOf(c);
        var o = c.Object;
        // что увидите: по самому сильному интересу, которому место отвечает и который подтверждают данные
        var matching = interests.Where(i => PlaceValue.Match(c, [i]) > PlaceValue.NoMatch).OrderByDescending(i => PlaceValue.Match(c, [i])).ToList();
        var what = matching.Select(i => Confirmed(i, kind, about) ? What(i, kind, en) : null).FirstOrDefault(w => w is not null);
        // музей: о чём экспозиция — только по описанию (иконы, живопись, история), иначе просто «музей»
        if (kind == "museum" && matching.Count > 0) what = MuseumWhat(about, en) ?? Noun(kind, en);
        var century = PlaceValue.Century(o.Built, en);
        var subject = what ?? (century is not null && kind == "temple" ? (en ? "a church" : "храм") : Noun(kind, en));
        // век — из данных каталога, если фраза о самом здании
        if (century is not null && BuildingPhrase().IsMatch(subject))
            subject = en ? EnCentury(subject, century) : $"{subject} {century}";
        var n = Variant(o.Id);
        string[] mains = en
            ? ["one of the main sights nearby", "among the most notable places around", "a must-see in this part of town"]
            : ["одно из главных мест рядом", "из самых значимых мест вокруг", "стоит увидеть в этой части города"];
        string? qualifier = (PlaceValue.KnownSitelinks(o) ?? 0) >= 15 ? (en ? "one of the best-known sights of the city" : "одно из самых известных мест города")
            : o.Heritage is 1 or 2 ? (en ? "a heritage site of federal importance" : "памятник федерального значения")
            // «главное место» — только если в причине нет конкретики (века); формулировка чередуется по месту
            : main && century is null ? mains[n % mains.Length]
            : o.Heritage is 3 or 4 ? (en ? "a regional heritage site" : "памятник регионального значения")
            : null;
        if (what is null && qualifier is null && matching.Count == 0)
            return (en ? ["nearby, if you have time", "on the way, if time allows"] : new[] { "рядом, если будет время", "по пути, если останется время" })[n % 2];
        return qualifier is null ? subject : $"{subject} — {qualifier}";
    }

    /// <summary>«an old church» + «11th-century» → «an 11th-century church»; иначе «… (11th-century)».</summary>
    static string EnCentury(string subject, string century)
    {
        var article = century.StartsWith("11") || century.StartsWith("18") || century.StartsWith("8") ? "an" : "a";
        var m = System.Text.RegularExpressions.Regex.Match(subject, @"\ban? (?:old |historic )?(church|building|fortress|monastery|monument)$");
        return m.Success ? subject[..m.Index] + $"{article} {century} {m.Groups[1].Value}" : $"{subject} ({century})";
    }

    static string? MuseumWhat(string? about, bool en)
    {
        if (about is null) return null;
        if (Frescoes().IsMatch(about)) return en ? "a collection of icons" : "собрание икон";
        if (System.Text.RegularExpressions.Regex.IsMatch(about, @"живопис|изобразительн|художествен|картин|painting|fine art|art museum|gallery", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return en ? "an art collection" : "художественное собрание";
        if (System.Text.RegularExpressions.Regex.IsMatch(about, @"истори|археолог|краевед|history|historical|archaeolog", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return en ? "an exhibition on local history" : "экспозиция об истории края";
        return null;
    }

    /// <summary>
    /// Подтверждают ли данные утверждение по интересу: архитектура, история, музей, вид у смотровой — по самому виду места;
    /// росписи и иконы, предания, «фотогеничность» — только если о них говорит описание места.
    /// </summary>
    static bool Confirmed(Interest i, string kind, string? about) => (i, kind) switch
    {
        (Interest.IconsFrescoes, _) => about is not null && Frescoes().IsMatch(about),
        (Interest.Legends, _) => about is not null && Legend().IsMatch(about),
        (Interest.ViewsPhoto, "viewpoint" or "square") => true,
        (Interest.ViewsPhoto, _) => about is not null && View().IsMatch(about),
        _ => true,
    };

    [System.Text.RegularExpressions.GeneratedRegex(@"фреск|роспис|иконостас|икон[аыуе]?\b|fresco|mural|iconostas|\bicons?\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Frescoes();
    [System.Text.RegularExpressions.GeneratedRegex(@"предани|легенд|сказани|чудотвор|legend", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Legend();
    [System.Text.RegularExpressions.GeneratedRegex(@"вид на|видом на|панорам|смотров|живописн|view of|views of|panoram|scenic", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex View();

    [System.Text.RegularExpressions.GeneratedRegex(@"(храма|здания|крепости|монастыря|памятник|храм|church|building|fortress|monastery|ensemble|monument)$")]
    private static partial System.Text.RegularExpressions.Regex BuildingPhrase();

    /// <summary>Вид места для причины: подсказка каталога (fortress, monastery, building), иначе первая значимая категория.</summary>
    public static string KindOf(CatalogItem c) => c.Object.Categories.Contains(ObjectCategory.Viewpoint) ? "viewpoint" : c.Object.KindHint ?? c.Object.Categories.Where(x => x != ObjectCategory.Other).Select(x => x switch
    {
        ObjectCategory.Temple => "temple", ObjectCategory.Museum => "museum", ObjectCategory.Monument => "monument",
        ObjectCategory.Architecture or ObjectCategory.HistoricBuilding => "building", ObjectCategory.Archaeology => "archaeology",
        ObjectCategory.Viewpoint => "viewpoint", ObjectCategory.PublicSpace => "square", _ => "place",
    }).FirstOrDefault() ?? "place";

    static int Variant(string id) { var h = 0; foreach (var ch in id) h = (h * 31 + ch) & 0x7fffffff; return h; }

    public static string Noun(string kind, bool en) => en ? kind switch
    {
        "temple" => "a historic church", "museum" => "a museum", "monument" => "a monument", "building" => "a historic building",
        "archaeology" => "an archaeological site", "viewpoint" => "a viewpoint", "fortress" => "a fortress", "monastery" => "a monastery",
        "square" => "a city square", _ => "a notable place",
    } : kind switch
    {
        "temple" => "старинный храм", "museum" => "музей", "monument" => "памятник", "building" => "историческое здание",
        "archaeology" => "место раскопок", "viewpoint" => "видовое место", "fortress" => "крепость", "monastery" => "монастырь",
        "square" => "городская площадь", _ => "заметное место",
    };

    /// <summary>Что увидите по интересу в месте этого вида.</summary>
    static string What(Interest i, string kind, bool en) => (i, kind) switch
    {
        (Interest.Architecture, "temple") => en ? "the forms and masonry of an old church" : "формы и кладка старинного храма",
        (Interest.Architecture, "fortress") => en ? "fortress walls and towers" : "стены и башни крепости",
        (Interest.Architecture, "monastery") => en ? "a monastery ensemble" : "ансамбль монастыря",
        (Interest.Architecture, _) => en ? "architecture of a historic building" : "архитектура исторического здания",
        (Interest.HistoryPeople, "museum") => en ? "an exhibition on the city's history" : "экспозиция об истории города",
        (Interest.HistoryPeople, "monument") => en ? "a memorial to people and events" : "память о людях и событиях",
        (Interest.HistoryPeople, "archaeology") => en ? "excavations and traces of the old city" : "раскопки и следы древнего города",
        (Interest.HistoryPeople, "fortress") => en ? "where the city's history was made" : "место, где вершилась история города",
        (Interest.HistoryPeople, _) => en ? "a building with a long history" : "здание с долгой историей",
        (Interest.Legends, "temple") => en ? "a church with legends" : "храм, о котором сложены предания",
        (Interest.Legends, "archaeology") => en ? "an ancient site with legends" : "древнее место с преданиями",
        (Interest.Legends, _) => en ? "a place with stories and legends" : "место с историями и преданиями",
        (Interest.IconsFrescoes, "museum") => en ? "a collection of icons" : "собрание икон",
        (Interest.IconsFrescoes, "temple") => en ? "frescoes and icons of the church" : "росписи и иконы храма",
        (Interest.IconsFrescoes, _) => en ? "frescoes and icons inside" : "росписи и иконы внутри",
        (Interest.ViewsPhoto, "viewpoint") => en ? "a view worth photographing" : "вид, который хочется снять",
        (Interest.ViewsPhoto, "square") => en ? "an open space for photos" : "открытое место для снимков",
        (Interest.ViewsPhoto, _) => en ? "a photogenic facade" : "фотогеничный фасад",
        (Interest.Museums, _) => en ? "a museum exhibition" : "музейная экспозиция",
        _ => en ? "matches your interest" : "по вашему интересу",
    };

    /// <summary>Степень интереса по месту в списке, отсортированном по интересу: первые 2–3 — ★★★, следующие 3 — ★★, остальные — ★.</summary>
    public static int Level(int rank, int count)
    {
        var n3 = count >= 6 ? 3 : 2;
        return rank < n3 ? 3 : rank < n3 + 3 ? 2 : 1;
    }
}
