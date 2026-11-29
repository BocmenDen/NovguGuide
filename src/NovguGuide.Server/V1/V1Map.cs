using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services;
using NovguGuide.Guide.Services.Story;

namespace NovguGuide.Server.V1;

/// <summary>
/// Преобразование результатов ядра в схему v1. Содержание не меняется: те же тексты, блоки, фото и точки,
/// убраны только служебные поля (§7 стандарта).
/// </summary>
public static class V1Map
{
    // ---------------- Place и Hours ----------------

    /// <summary>Вид места: подсказка каталога (fortress, monastery), затем общие слова названия, затем категории.</summary>
    public static string Kind(ObjectRef o) => o.Categories.Contains(ObjectCategory.Viewpoint) ? "viewpoint" : o.KindHint ?? KindByName(o.Name) ?? Kind(o.Categories);

    static readonly Regex FortressName = new(@"\b(кремл|крепост|детинц|детинец|острог|kremlin|fortress|citadel)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MonasteryName = new(@"(монастыр|лавра|пустынь|monastery)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Вид по общим словам названия (не по конкретным объектам): «…кремль», «…монастырь»; башня, звонница, ворота — здание,
    /// даже если внутри музей или часовня. Стены и башни кремля — не он сам; храм и музей в названии решают категории.
    /// </summary>
    public static string? KindByName(string name)
    {
        if (Regex.IsMatch(name, @"(собор|церк|храм|часовн|палат|музей)", RegexOptions.IgnoreCase)) return null;
        if (Regex.IsMatch(name, @"(башн|ворот|врат[аы]?\b|звонниц|колоколь|часозвон|стен[аыу]\b)", RegexOptions.IgnoreCase)) return "building";
        if (MonasteryName.IsMatch(name)) return "monastery";
        if (FortressName.IsMatch(name)) return "fortress";
        return null;
    }

    public static string Kind(IReadOnlyList<ObjectCategory> c) => c.Where(x => x != ObjectCategory.Other).Select(x => (ObjectCategory?)x).FirstOrDefault() switch
    {
        ObjectCategory.Temple => "temple", ObjectCategory.Museum => "museum", ObjectCategory.Monument => "monument",
        ObjectCategory.Architecture or ObjectCategory.HistoricBuilding => "building", ObjectCategory.Archaeology => "archaeology",
        ObjectCategory.Viewpoint => "viewpoint", _ => "place",
    };

    /// <summary>Вид точки карты «Куда дальше» (StoryRoutes пишет его по-русски).</summary>
    public static string KindRu(string kind, string name = "") => KindByName(name) ?? kind switch
    {
        "храм" => "temple", "музей" => "museum", "памятник" => "monument", "здание" => "building",
        "археология" => "archaeology", "вид" => "viewpoint", _ => "place",
    };

    public static PlaceV1 Place(ObjectRef o, string language) => new()
    {
        Id = o.Id, Name = o.Name, Kind = Kind(o),
        Lat = o.Location?.Latitude, Lon = o.Location?.Longitude,
        Address = Empty(o.Address), Photo = Empty(o.Thumbnail), Website = Empty(o.Website),
        Hours = OsmHours(o.OpeningHours, o.SourceRefs.FirstOrDefault(r => r.Contains("openstreetmap.org")) ?? OsmUrl(o.Id), o.OpeningHoursChecked, language),
    };

    static string? OsmUrl(string id) => Regex.Match(id, @"^osm:(node|way|relation)/(\d+)$") is { Success: true } m
        ? $"https://www.openstreetmap.org/{m.Groups[1].Value}/{m.Groups[2].Value}" : null;

    public static HoursV1? OsmHours(string? raw, string? url, string? checkedAt, string language)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parsed = HoursWeek.FromOsm(raw, language);
        return new HoursV1
        {
            Week = parsed?.Week, Exceptions = parsed?.Exceptions ?? [],
            Text = language == "en" ? HoursWeek.HumanEn(raw) : StoryHours.Human(raw),
            Source = "openstreetmap", Url = url, CheckedAt = Empty(checkedAt),
        };
    }

    static HoursV1? PointHours(StoryRoutePoint p, string language)
    {
        if (p.HoursRaw is { Length: > 0 } raw) return OsmHours(raw, p.HoursUrl ?? OsmUrl(p.CatalogId), p.HoursChecked, language);
        if (p.Hours.Length == 0) return null;
        // найдено на сайте: дословный фрагмент, «уточняйте»
        var parsed = HoursWeek.FromRussian(p.Hours);
        return new HoursV1 { Week = parsed?.Week, Exceptions = [], Text = p.Hours, Source = "web", Url = p.HoursUrl, CheckedAt = null };
    }

    public static PlaceV1 Place(StoryRoutePoint p, string language) => new()
    {
        Id = p.CatalogId, Name = p.Name, Kind = KindRu(p.Kind, p.Name), Lat = p.Lat, Lon = p.Lon,
        Address = Empty(p.Address), Photo = Empty(p.Photo), Website = Empty(p.Website), Hours = PointHours(p, language),
    };

    // ---------------- Photo ----------------

    public static PhotoV1? Photo(StoryMedia? m)
    {
        if (m is null || string.IsNullOrWhiteSpace(m.Url)) return null;
        return new PhotoV1
        {
            Url = m.Url!, Page = Empty(m.PageUrl), Caption = Empty(m.Caption), Author = Empty(m.Source), License = Empty(m.License),
            Year = Regex.Match(m.Caption ?? "", @"^(1[89]\d\d|20[0-2]\d)\b") is { Success: true } y ? int.Parse(y.Value) : null,
            Verified = m.Match == "verified",
        };
    }

    static List<PhotoV1> Photos(IEnumerable<StoryMedia>? list) => (list ?? []).Select(Photo).OfType<PhotoV1>().DistinctBy(p => p.Url).ToList();

    // ---------------- Story ----------------

    public static string Mark(string? m) => m switch { "tradition" => "tradition", "hypothesis" => "hypothesis", _ => "fact" };

    public static BlockV1 Block(StoryStep s, Profile? profile = null)
    {
        var extras = (s.Extras ?? []).Select(Extra).OfType<ExtraV1>().ToList();
        // вопрос ребёнку по шагу — вставка-загадка без ответа (в стандарте нет отдельного поля)
        if (s.Question is { Length: > 0 } q) extras.Add(new ExtraV1 { Type = "riddle", Text = q });
        return new BlockV1
        {
            Id = s.Block ?? s.Id,
            Title = s.Title ?? "",
            ForYou = profile is not null ? profile.ForYou(s.ForWhom) : ForYou(s.ForWhom),
            Form = s.Form is { Length: > 0 } f ? f : "text",
            Text = s.Text,
            Look = Look(s.Look, profile?.Language),
            Items = (s.Items ?? []).Select(i => new BlockItemV1
            {
                Title = i.Title, Text = i.Text, Date = Empty(i.Date), Value = Empty(i.Value), Answer = Empty(i.Answer),
                Mark = i.Mark == "tradition" ? "tradition" : "fact", Photo = Photo(i.Photo),
            }).ToList(),
            Extras = extras,
            Photos = Photos(s.Media),
        };
    }

    /// <summary>
    /// «Что посмотреть на месте» — на языке профиля. Рассказ пишется по-русски (en — переводом после), поэтому подсказка без кириллицы
    /// («bell tower», «west portal») — это модель сбилась на английский: в русском ответе её не показываем.
    /// </summary>
    public static List<string> Look(IEnumerable<string>? look, string? language) => (look ?? [])
        .Select(x => x.Trim()).Where(x => x.Length > 0 && (language == "en" || Regex.IsMatch(x, "[а-яёА-ЯЁ]"))).Distinct().ToList();

    /// <summary>«вы выбрали интерес «иконы»» → «иконы»; другие причины («вы уже бывали здесь») — как есть; пусто — основной блок.</summary>
    public static string? ForYou(string? forWhom)
    {
        if (string.IsNullOrWhiteSpace(forWhom)) return null;
        var m = Regex.Match(forWhom, "«([^»]+)»");
        return m.Success ? m.Groups[1].Value : forWhom.Trim();
    }

    static ExtraV1? Extra(StoryExtra e) => e.Type switch
    {
        "quote" => new ExtraV1 { Type = "quote", Text = e.Text, Who = e.Who },
        "number" => new ExtraV1 { Type = "number", Value = e.Value, Caption = e.Caption },
        "compare" => new ExtraV1 { Type = "compare", LeftTitle = e.LeftTitle, Left = e.Left, RightTitle = e.RightTitle, Right = e.Right },
        "riddle" => new ExtraV1 { Type = "riddle", Text = e.Text, Answer = Empty(e.Answer) },
        "then_now" when Photo(e.Then) is { } then => new ExtraV1 { Type = "then_now", Caption = e.Caption, Then = then, Now = Photo(e.Now) },
        _ => null,   // мини-хронологии (timeline) в стандарте нет: события есть в общем timeline
    };

    // пользователю — только то, что объясняет ответ; служебные отметки конвейера (проверки, правки, выброшенные элементы) — в лог (§7)
    static readonly string[] UserFacing =
    [
        "Не нашлось источников", "Рассказчик недоступен", "Маршруты не построены", "Режим работы из сети", "Википедия недоступна",
    ];

    public static bool IsInternal(string w) => !UserFacing.Any(p => w.StartsWith(p, StringComparison.Ordinal));

    public static StoryV1 Story(StoryResult r, StoryObject obj, string requestedId, string language, Profile? profile = null, IReadOnlyCollection<string>? seenObjectIds = null)
    {
        var h = r.Header;
        var map = r.Routes?.FirstOrDefault();
        // уже виденные места на карте «Куда дальше» не предлагаем (если без них карта не пустеет); маршрут нумеруется заново
        var points = map?.Points ?? [];
        if (seenObjectIds is { Count: > 0 } seen && points.Any(p => !seen.Contains(p.CatalogId)))
            points = points.Where(p => !seen.Contains(p.CatalogId)).ToList();
        int order = 0;
        var warnings = new List<string>();
        if (r.Note is { Length: > 0 } note) warnings.Add(note);
        warnings.AddRange(r.Warnings.Where(w => !IsInternal(w)));
        return new StoryV1
        {
            Object = new StoryObjectV1
            {
                Id = requestedId, Name = h?.Title is { Length: > 0 } t ? t : obj.Name,
                Type = Empty(h?.Type) ?? StoryPrompts.TypeName(obj.Type), Built = Empty(h?.Date), Status = Empty(h?.Status),
                Address = Empty(h?.Address) ?? Empty(obj.Hint), Website = Empty(h?.Website),
                Lat = h?.Lat ?? obj.Location?.Latitude, Lon = h?.Lon ?? obj.Location?.Longitude,
            },
            Essence = Empty(r.Essence),
            Cover = Photo(r.Cover),
            Blocks = r.Steps.Select(s => Block(s, profile)).ToList(),
            Timeline = r.Timeline.Select(t => new TimelineItemV1 { Date = t.Date, Text = t.Text, Mark = Mark(t.Certainty), Sources = t.SourceIds }).ToList(),
            Facts = r.ExtraFacts.Select(f => new FactV1 { Id = f.Id, Text = f.Text, Mark = Mark(f.Certainty), Sources = f.SourceIds }).ToList(),
            Gallery = Photos(r.Gallery),
            Map = map is null || points.Count == 0 ? null : new MapV1
            {
                Title = map.Title,
                Points = points.OrderBy(p => p.OnRoute ? p.Order : int.MaxValue).Select(p => new MapPointV1
                {
                    Place = Place(p, language), Level = p.Interest, Reason = p.Reason, See = p.See,
                    OnRoute = p.OnRoute, Order = p.OnRoute ? ++order : null, Source = Empty(p.SourceUrl),
                }).ToList(),
            },
            Sources = r.Fragments.Select(f => new SourceV1 { N = f.N, Title = f.Title, Url = f.Url }).ToList(),
            Warnings = warnings.Distinct().ToList(),
        };
    }

    // ---------------- Route ----------------

    public static RouteV1 Route(NovguGuide.Guide.Contracts.Route r, string language)
    {
        // итоги — сумма видимых слагаемых (RouteMetrics): дорога к остановкам + переходы внутри остановок + нога назад + осмотр
        var totals = RouteMetrics.Compute(r);
        var index = new Dictionary<string, int>();
        for (int i = 0; i < r.Points.Count; i++) index[r.Points[i].Object.Id] = i;
        var groups = r.Stops.Count > 0
            ? r.Stops.OrderBy(s => s.Order).Select(s => (s.Order, s.Name, Ids: s.PointIds.Where(index.ContainsKey).ToList())).ToList()
            : r.Points.OrderBy(p => p.Order).Select((p, i) => (Order: i + 1, p.Object.Name, Ids: new List<string> { p.Object.Id })).ToList();
        var stops = new List<RouteStopV1>();
        foreach (var (order, name, ids) in groups)
        {
            var stop = new RouteStopV1 { Order = order, Name = name };
            int walkMin = 0, walkMeters = 0, leg = 0, legMeters = 0;
            foreach (var id in ids)
            {
                var i = index[id];
                var point = Point(r.Points[i], language);
                point.VisitMinutes = r.Points[i].VisitMinutes;
                if (totals is not null)
                {
                    var m = totals.Points[i];
                    if (m.IsLeg) (leg, legMeters) = (m.Minutes, m.Meters);
                    else { point.WalkMinutes = m.Minutes; point.WalkMeters = m.Meters; walkMin += m.Minutes; walkMeters += m.Meters; }
                }
                stop.Places.Add(point);
            }
            stop.Points = stop.Places;
            stop.VisitMinutes = stop.Places.Sum(p => p.VisitMinutes);
            if (totals is not null)
            {
                (stop.LegMinutes, stop.LegMeters) = (leg, legMeters);
                (stop.WalkMinutes, stop.WalkMeters) = (walkMin, walkMeters);
                stop.TotalMinutes = leg + walkMin + stop.VisitMinutes;
            }
            stops.Add(stop);
        }
        return new RouteV1
        {
            Stops = stops,
            ReturnMinutes = totals?.ReturnMinutes ?? 0, ReturnMeters = totals?.ReturnMeters ?? 0,
            WalkMinutes = totals?.TravelMinutes, VisitMinutes = stops.Sum(s => s.VisitMinutes),
            TotalMinutes = totals?.TotalMinutes, TotalMeters = totals?.TotalMeters,
            Geometry = Line(r.Geometry),
            Message = Empty(r.Message), Warnings = r.Warnings,
        };
    }

    public static List<StartV1> Starts(IEnumerable<StartArea> areas) => areas.Select(a => new StartV1
    {
        Center = new LatLonV1 { Lat = Math.Round(a.Center.Latitude, 5), Lon = Math.Round(a.Center.Longitude, 5) },
        Title = a.Main.Object.Name, Count = a.Count, WalkMinutes = a.WalkMinutes, CarMinutes = a.CarMinutes,
        Examples = a.Examples.Select(c => new StartExampleV1 { Id = c.Object.Id, Name = c.Object.Name, Kind = Kind(c.Object) }).ToList(),
    }).ToList();

    /// <summary>Итог по предвыбранным местам предложения: те же правила и слагаемые, что у маршрута.</summary>
    public static EstimateV1? Estimate(NovguGuide.Guide.Contracts.Route? r)
    {
        if (r is null || RouteMetrics.Compute(r) is not { } t) return null;
        return new EstimateV1 { Stops = r.Stops.Count, Places = r.Points.Count, WalkMinutes = t.TravelMinutes, VisitMinutes = t.VisitMinutes, TotalMinutes = t.TotalMinutes, TotalMeters = t.TotalMeters };
    }

    /// <summary>GeoJSON [lon, lat] → [lat, lon], 5 знаков (≈1 м), без повторов подряд.</summary>
    public static List<double[]>? Line(GeoJsonLineString? g)
    {
        if (g is null || g.Coordinates.Count < 2) return null;
        var line = new List<double[]>(g.Coordinates.Count);
        foreach (var c in g.Coordinates)
        {
            if (c.Length < 2) continue;
            var pt = new[] { Math.Round(c[1], 5), Math.Round(c[0], 5) };
            if (line.Count > 0 && line[^1][0] == pt[0] && line[^1][1] == pt[1]) continue;
            line.Add(pt);
        }
        return line.Count >= 2 ? line : null;
    }

    public static RouteSuggestV1 Suggest(RouteSuggestion s, string language, IReadOnlyDictionary<string, string>? see = null) => new()
    {
        Points = s.Points.Select(p => new SuggestPointV1
        {
            Place = Place(p.Object, language), Level = p.InterestLevel, Reason = p.Reason,
            See = see?.GetValueOrDefault(p.Object.Id) ?? "", VisitMinutes = p.VisitMinutes, Preselected = p.Preselected, Required = p.Required,
        }).ToList(),
        Estimate = Estimate(s.Route),
        Message = Empty(s.Message), Warnings = s.Warnings,
    };

    static RoutePointV1 Point(RoutePoint p, string language) => new() { Place = Place(p.Object, language), Level = p.InterestLevel, Reason = p.Reason };

    public static string RecognitionStatus(RecognitionStatus s) => s switch
    {
        Guide.Contracts.RecognitionStatus.Recognized => "recognized",
        Guide.Contracts.RecognitionStatus.Ambiguous => "ambiguous",
        _ => "not_found",
    };

    static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
