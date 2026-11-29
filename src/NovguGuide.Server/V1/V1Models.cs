using System.Text.Json.Serialization;

namespace NovguGuide.Server.V1;

// Типы стандарта API v1 (docs/aiguide/API_STANDARD.md). Ровно поля стандарта: нет данных — null или пустой список.

/// <summary>Профиль — 7 полей (§3).</summary>
public sealed class ProfileV1
{
    public List<string>? Interests { get; set; }
    public string? Style { get; set; }
    public string? Depth { get; set; }
    public bool? WithChild { get; set; }
    public string? Transport { get; set; }
    public int? TimeBudgetMinutes { get; set; }
    public string? Language { get; set; }
}

public sealed class SeenV1
{
    public List<string>? ObjectIds { get; set; }
    public List<string>? FactIds { get; set; }
}

public sealed class StoryRequestV1
{
    public string? ObjectId { get; set; }
    public ProfileV1? Profile { get; set; }
    public SeenV1? Seen { get; set; }
}

public sealed class LatLonV1
{
    public double? Lat { get; set; }
    public double? Lon { get; set; }
}

public sealed class RouteRequestV1
{
    public LatLonV1? Origin { get; set; }
    public ProfileV1? Profile { get; set; }
    public SeenV1? Seen { get; set; }
    /// <summary>Выбор пользователя из /routes/suggest: маршрут ровно по этим точкам в оптимальном порядке. Пусто — подбор сервером.</summary>
    public List<string>? Include { get; set; }
}

public sealed class RouteSuggestRequestV1
{
    public LatLonV1? Origin { get; set; }
    public ProfileV1? Profile { get; set; }
    public SeenV1? Seen { get; set; }
}

public sealed record TimeSpanV1(string Open, string Close);

public sealed class HoursV1
{
    /// <summary>mon…sun: список промежутков; [] — выходной; null — нет данных. Весь week = null — разобрать не удалось.</summary>
    public Dictionary<string, List<TimeSpanV1>?>? Week { get; set; }
    public List<string> Exceptions { get; set; } = [];
    public string Text { get; set; } = "";
    /// <summary>openstreetmap | web.</summary>
    public string Source { get; set; } = "openstreetmap";
    public string? Url { get; set; }
    public string? CheckedAt { get; set; }
}

public sealed class PlaceV1
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>temple · museum · monument · building · archaeology · viewpoint · place.</summary>
    public string Kind { get; set; } = "place";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public string? Address { get; set; }
    public string? Photo { get; set; }
    public string? Website { get; set; }
    public HoursV1? Hours { get; set; }
}

public sealed class PhotoV1
{
    public string Url { get; set; } = "";
    public string? Page { get; set; }
    public string? Caption { get; set; }
    public string? Author { get; set; }
    public string? License { get; set; }
    public int? Year { get; set; }
    public bool Verified { get; set; }
}

public sealed class RecognizeResultV1
{
    /// <summary>recognized · ambiguous · not_found.</summary>
    public string Status { get; set; } = "not_found";
    public List<PlaceV1> Candidates { get; set; } = [];
}

public sealed class ObjectsResultV1
{
    public List<PlaceV1> Objects { get; set; } = [];
}

// ---------------- Story ----------------

public sealed class StoryObjectV1
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Type { get; set; }
    public string? Built { get; set; }
    public string? Status { get; set; }
    public string? Address { get; set; }
    public string? Website { get; set; }
    public double? Lat { get; set; }
    public double? Lon { get; set; }
}

public sealed class BlockItemV1
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public string? Date { get; set; }
    public string? Value { get; set; }
    public string? Answer { get; set; }
    /// <summary>fact · tradition · hypothesis.</summary>
    public string Mark { get; set; } = "fact";
    public PhotoV1? Photo { get; set; }
}

/// <summary>Вставка в блок: quote (text, who) · number (value, caption) · compare (left, right, leftTitle, rightTitle) · riddle (text, answer) · then_now (then, now, caption). Лишние поля типа не пишутся.</summary>
public sealed class ExtraV1
{
    public string Type { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Who { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Value { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Caption { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LeftTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Left { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RightTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Right { get; set; }
    /// <summary>У riddle-вопроса ребёнку ответа может не быть — тогда поля нет.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Answer { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PhotoV1? Then { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PhotoV1? Now { get; set; }
}

public sealed class BlockV1
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? ForYou { get; set; }
    /// <summary>text · cards · timeline · glossary · numbers · quote · tasks.</summary>
    public string Form { get; set; } = "text";
    public string Text { get; set; } = "";
    public List<string> Look { get; set; } = [];
    public List<BlockItemV1> Items { get; set; } = [];
    public List<ExtraV1> Extras { get; set; } = [];
    public List<PhotoV1> Photos { get; set; } = [];
}

public sealed class TimelineItemV1
{
    public string Date { get; set; } = "";
    public string Text { get; set; } = "";
    public string Mark { get; set; } = "fact";
    public List<int> Sources { get; set; } = [];
}

public sealed class FactV1
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Mark { get; set; } = "fact";
    public List<int> Sources { get; set; } = [];
}

public sealed class MapPointV1
{
    public PlaceV1 Place { get; set; } = new();
    /// <summary>3 — обязательно, 2 — стоит зайти, 1 — если будет время.</summary>
    public int Level { get; set; } = 1;
    public string Reason { get; set; } = "";
    public string See { get; set; } = "";
    public bool OnRoute { get; set; }
    public int? Order { get; set; }
    public string? Source { get; set; }
}

public sealed class MapV1
{
    public string Title { get; set; } = "";
    public List<MapPointV1> Points { get; set; } = [];
}

public sealed class SourceV1
{
    public int N { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class StoryV1
{
    public StoryObjectV1 Object { get; set; } = new();
    public string? Essence { get; set; }
    public PhotoV1? Cover { get; set; }
    public List<BlockV1> Blocks { get; set; } = [];
    public List<TimelineItemV1> Timeline { get; set; } = [];
    public List<FactV1> Facts { get; set; } = [];
    public List<PhotoV1> Gallery { get; set; } = [];
    public MapV1? Map { get; set; }
    public List<SourceV1> Sources { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

// ---------------- Route ----------------

public sealed class RoutePointV1
{
    public PlaceV1 Place { get; set; } = new();
    public int Level { get; set; } = 1;
    public string Reason { get; set; } = "";
}

public sealed class RouteStopV1
{
    public int Order { get; set; }
    public string Name { get; set; } = "";
    public int VisitMinutes { get; set; }
    /// <summary>Дорога от предыдущей остановки (у первой — от origin), мин; null — геосервис не ответил и оценки нет.</summary>
    public int? LegMinutes { get; set; }
    public int? LegMeters { get; set; }
    public List<RoutePointV1> Points { get; set; } = [];
}

public sealed class RouteV1
{
    public List<RouteStopV1> Stops { get; set; } = [];
    /// <summary>Дорога + осмотр, мин.</summary>
    public int? TotalMinutes { get; set; }
    /// <summary>Вся дорога, м.</summary>
    public int? TotalMeters { get; set; }
    /// <summary>Линия по дорогам (OSRM): [lat, lon]; null — линии нет (рисовать отрезками между точками).</summary>
    public List<double[]>? Geometry { get; set; }
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = [];
}

public sealed class SuggestPointV1
{
    public PlaceV1 Place { get; set; } = new();
    public int Level { get; set; } = 1;
    public string Reason { get; set; } = "";
    public string See { get; set; } = "";
    public int VisitMinutes { get; set; }
    public bool Preselected { get; set; }
}

public sealed class RouteSuggestV1
{
    public List<SuggestPointV1> Points { get; set; } = [];
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = [];
}

public sealed class ErrorV1
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string TraceId { get; set; } = "";
}
