using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace NovguGuide.Guide.Contracts;

/// <summary>Единые настройки JSON: camelCase, enum строками, кириллица без экранирования.</summary>
public static class GuideJson
{
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        o.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        return o;
    }
}

/// <summary>Документированные лимиты входа. История не обрезается молча: превышение — ошибка 422.</summary>
public static class InputLimits
{
    public const int MaxViewedObjects = 1000;
    public const int MaxPreviousRoutes = 200;
    public const int MaxPointsPerRoute = 50;
    public const int MaxQueryLength = 200;
    public const int MaxSearchLimit = 50;
    public const int MaxNearbyLimit = 50;
    public const int MaxNearbyRadius = 20000;
    public const int MaxMaterials = 100;
    public const int MaxFactsPerMaterial = 200;
    public const int MaxTextLength = 20000;
    public const int MaxQuestions = 20;
    public const int MaxResearchFacts = 300;
    public const int MaxResearchSources = 100;
}

public sealed class RecognizeContext
{
    public GeoPoint? Location { get; set; }
    /// <summary>Точность GPS в метрах, если известна.</summary>
    public double? AccuracyMeters { get; set; }
    public string? Locale { get; set; }
    public string? City { get; set; }
}

public sealed class SearchRequest
{
    public string Query { get; set; } = "";
    public GeoPoint? Location { get; set; }
    public string? City { get; set; }
    public int Limit { get; set; } = 10;
}

public sealed class SearchResult
{
    public List<ObjectRef> Items { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public sealed class NearbyRequest
{
    public GeoPoint? Location { get; set; }
    public int RadiusMeters { get; set; } = 1000;
    public int Limit { get; set; } = 10;
    public Preferences? Preferences { get; set; }
    public History? History { get; set; }
}

public sealed class NearbyItem
{
    public ObjectRef Object { get; set; } = new();
    public double DistanceMeters { get; set; }
    public List<string> Reasons { get; set; } = [];
    public bool Viewed { get; set; }
}

public sealed class NearbyResult
{
    public List<NearbyItem> Items { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public sealed class ResearchRequest
{
    public ObjectRef? Object { get; set; }
    public Preferences? Preferences { get; set; }
}

public sealed class CardRequest
{
    public ObjectRef? Object { get; set; }
    public Preferences? Preferences { get; set; }
    public History? History { get; set; }
    public ObjectResearch? Research { get; set; }
    /// <summary>
    /// Акцент карточки (быстрая карточка): темы history, architecture, icons, legends, views; порядок важен (зацепка — по первой).
    /// Пусто — сбалансированная карточка; не передано — берётся из preferences.interests.
    /// </summary>
    public List<string>? Focus { get; set; }
}

public sealed class TimelineRequest
{
    public ObjectRef? Object { get; set; }
    public Preferences? Preferences { get; set; }
    public ObjectResearch? Research { get; set; }
}

public sealed class TimelineImageRequest
{
    public ObjectRef? Object { get; set; }
    public TimelineEvent? Event { get; set; }
    public ObjectResearch? Research { get; set; }
    /// <summary>Режим изображений; по умолчанию archivalOnly (реконструкция только при явном разрешении).</summary>
    public TimelineImageMode? Mode { get; set; }
    public Preferences? Preferences { get; set; }
}

public sealed class RouteConstraints
{
    /// <summary>ID объекта старта (исключается из маршрута).</summary>
    public string? StartObjectId { get; set; }
    /// <summary>Дополнительно исключить эти объекты.</summary>
    public List<string> ExcludeObjectIds { get; set; } = [];
    /// <summary>Явно разрешить повтор просмотренных/прошлых точек, если подходящих мало.</summary>
    public bool AllowRepeats { get; set; }
    /// <summary>«Ещё»: обязательные точки (ID каталога) — войдут в маршрут даже сверх бюджета (с предупреждением).</summary>
    public List<string> MustVisitObjectIds { get; set; } = [];
    /// <summary>Маршрут ровно по <see cref="MustVisitObjectIds"/> (выбор пользователя): другие места не добавляются, порядок — оптимальный, без кольца.</summary>
    public bool OnlyMustVisit { get; set; }
    /// <summary>«Ещё»: финиш в конкретном месте (вокзал, гостиница). null — кольцо или «в сторону центра».</summary>
    public GeoPoint? Finish { get; set; }
}

public sealed class RouteRequest
{
    public GeoPoint? Origin { get; set; }
    public Preferences? Preferences { get; set; }
    public History? History { get; set; }
    public RouteConstraints? Constraints { get; set; }
}

public sealed class MaterialFact
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public FactKind Kind { get; set; } = FactKind.Fact;
    public List<string> SourceIds { get; set; } = [];
    public string? DateLabel { get; set; }
}

/// <summary>Сохранённый клиентом материал: карточка или набор фактов с ID и источниками.</summary>
public sealed class QuizMaterial
{
    public string Id { get; set; } = "";
    public string? Title { get; set; }
    public string? ObjectId { get; set; }
    public DateTimeOffset? StudiedAt { get; set; }
    public List<MaterialFact> Facts { get; set; } = [];
    public List<Source> Sources { get; set; } = [];
}

public sealed class QuizPeriod
{
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
}

public sealed class QuizRequest
{
    public List<QuizMaterial>? Materials { get; set; }
    public Preferences? Preferences { get; set; }
    public int QuestionCount { get; set; } = 5;
    public QuizPeriod? Period { get; set; }
}
