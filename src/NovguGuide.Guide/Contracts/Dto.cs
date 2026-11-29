using System.Text.Json.Serialization;

namespace NovguGuide.Guide.Contracts;

// Логические структуры из SPEC.md §4. Сериализация: camelCase, enum — строки в camelCase (см. GuideJson).

/// <summary>Точка WGS84.</summary>
public sealed record GeoPoint(double Latitude, double Longitude)
{
    public override string ToString() => FormattableString.Invariant($"{Latitude:F5},{Longitude:F5}");
}

public enum ObjectCategory { Temple, Monument, Museum, Architecture, Archaeology, HistoricBuilding, PublicSpace, Other, Viewpoint }

/// <summary>Ссылка на объект. Для распознавания дополнительно заполняются candidateScore, evidence, distanceMeters.</summary>
public sealed class ObjectRef
{
    /// <summary>Стабильный ID: namespace источника + ID (например <c>osm:way/123</c>, <c>wd:Q123</c>, <c>demo:sofia</c>).</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public List<ObjectCategory> Categories { get; set; } = [];
    public GeoPoint? Location { get; set; }
    public string? Address { get; set; }
    /// <summary>Ссылки на записи каталогов, из которых получен объект (URL или ID).</summary>
    public List<string> SourceRefs { get; set; } = [];
    public string? Thumbnail { get; set; }
    /// <summary>Режим работы как в каталоге (OSM opening_hours), без перевода; null — нет данных.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OpeningHours { get; set; }
    /// <summary>Дата проверки режима работы в каталоге (OSM check_date), если указана.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OpeningHoursChecked { get; set; }
    /// <summary>Режим работы по-русски («пн–пт 10:00–18:00; вс выходной»), из <see cref="OpeningHours"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OpeningHoursText => OpeningHours is null ? null : NovguGuide.Guide.Services.Story.StoryHours.Human(OpeningHours);
    /// <summary>Сайт объекта из каталога.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Website { get; set; }
    /// <summary>Вид по тегам каталога точнее категорий: fortress (кремль, крепость) · monastery · building (башня, звонница, ворота). null — по категориям.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? KindHint { get; set; }
    /// <summary>Охранный статус по каталогу (OSM heritage: 1–2 — федеральный, 3–4 — региональный); в ответ не идёт.</summary>
    [JsonIgnore] public int? Heritage { get; set; }
    /// <summary>Когда построено (OSM start_date как есть: «1557», «1360..1370», «C14»); в ответ не идёт.</summary>
    [JsonIgnore] public string? Built { get; set; }
    /// <summary>Известность: число статей Википедии на разных языках (sitelinks Wikidata); null — не знаем. В ответ не идёт.</summary>
    [JsonIgnore] public int? Sitelinks { get; set; }

    /// <summary>Относительная оценка сопоставления (НЕ вероятность), только в ответе распознавания.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? CandidateScore { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Evidence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? DistanceMeters { get; set; }
    /// <summary>Демонстрационная запись mock-режима.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsDemo { get; set; }

    /// <summary>Копия без полей распознавания — для вложения в карточки, маршруты и рекомендации.</summary>
    public ObjectRef Plain() => new()
    {
        Id = Id, Name = Name, Aliases = [.. Aliases], Categories = [.. Categories], Location = Location, Address = Address,
        SourceRefs = [.. SourceRefs], Thumbnail = Thumbnail, IsDemo = IsDemo, OpeningHours = OpeningHours, OpeningHoursChecked = OpeningHoursChecked, Website = Website,
        KindHint = KindHint, Heritage = Heritage, Built = Built, Sitelinks = Sitelinks,
    };
}

// ------------------------------------------------------------------ история (передаёт клиент)

public sealed class History
{
    public List<ViewedObject> ViewedObjects { get; set; } = [];
    public List<PreviousRoute> PreviousRoutes { get; set; } = [];
}

public sealed class ViewedObject
{
    public string ObjectId { get; set; } = "";
    public DateTimeOffset ViewedAt { get; set; }
    public ObjectRef? Object { get; set; }
}

public sealed class PreviousRoute
{
    public string RouteId { get; set; } = "";
    public List<string> PointIds { get; set; } = [];
    public List<ObjectRef>? Points { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// ------------------------------------------------------------------ источники и факты

public sealed class Source
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Publisher { get; set; }
    public DateTimeOffset RetrievedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? PublishedAt { get; set; }
    /// <summary>Демонстрационный источник mock-режима (не подтверждённый материал).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsDemo { get; set; }
    /// <summary>Надёжность источника: 1 — музей/энциклопедия, 2 — Википедия, 3 — прочее.</summary>
    public int Tier { get; set; } = 3;
}

public enum FactKind { Fact, Legend, Disputed }

/// <summary>Тематика факта — для отбора по topicWeights.</summary>
public enum Topic { History, Legends, Architecture, Culture, Archaeology, People, Curiosities }

public sealed class Fact
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public FactKind Kind { get; set; } = FactKind.Fact;
    public List<string> SourceIds { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DateLabel { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Topic? Topic { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? YearFrom { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? YearTo { get; set; }
    /// <summary>Надёжность: число независимых источников + 1, если среди них есть источник Tier 1 (считает код).</summary>
    public int Reliability { get; set; }
    /// <summary>Видно ли это с места (фасад, главы, портал) — для приёма «сначала показ». null — не определено.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Visible { get; set; }
}

public sealed class TimelineEvent
{
    public string Id { get; set; } = "";
    /// <summary>Подпись даты как в источнике: «1045–1050», «XII век», «около 1100».</summary>
    public string DateLabel { get; set; } = "";
    public int? YearFrom { get; set; }
    public int? YearTo { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> SourceIds { get; set; } = [];
    public ImageAsset? Image { get; set; }
}

public enum ImageStatus { Available, Unavailable }
public enum ImageKind { Archival, Modern, Reconstruction, Mock }

public sealed class ImageAsset
{
    public ImageStatus Status { get; set; }
    public ImageKind Kind { get; set; }
    public string? Url { get; set; }
    public string Caption { get; set; } = "";
    public List<string> SourceIds { get; set; } = [];
    public string? Attribution { get; set; }
    public string? License { get; set; }
    /// <summary>Годы съёмки/датировки изображения, если известны.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? YearFrom { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? YearTo { get; set; }
    /// <summary>Страница изображения у первоисточника (для атрибуции).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PageUrl { get; set; }
    public List<string> Warnings { get; set; } = [];
    /// <summary>Точка съёмки из архива (PastVu geo) — для сравнения «тогда/сейчас».</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public GeoPoint? ShotFrom { get; set; }
    /// <summary>Направление камеры из архива: n, ne, e, se, s, sw, w, nw.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ShotDirection { get; set; }
    /// <summary>Галерея (§4.4): описание кодом — годы, связанное событие, где встать.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Description { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EventId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EventTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StandHint { get; set; }

    public static ImageAsset Unavailable(string reason) => new() { Status = ImageStatus.Unavailable, Kind = ImageKind.Archival, Caption = "", Warnings = [reason] };
}

public sealed class ObjectResearch
{
    public ObjectRef Object { get; set; } = new();
    public List<Fact> Facts { get; set; } = [];
    public List<Source> Sources { get; set; } = [];
    public List<TimelineEvent> Events { get; set; } = [];
    public List<ImageAsset> Images { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

// ------------------------------------------------------------------ карточка

public enum BlockType { History, Facts, Legends, Architecture, Culture, Archaeology, People, Other }

public sealed class CardBlock
{
    public string Id { get; set; } = "";
    public BlockType Type { get; set; }
    public string Heading { get; set; } = "";
    public List<string> Paragraphs { get; set; } = [];
    public List<string> FactIds { get; set; } = [];
    public List<string> SourceIds { get; set; } = [];
    /// <summary>Роль блока при персонализации: focus (акцент), main (главный рассказ), topic (тема без акцента), support (факты, посмотрите…).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Role { get; set; }
    /// <summary>Структурные элементы фокус-блока (главные образы, элементы здания, люди, предания, точки съёмки).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<CardItem>? Items { get; set; }
}

/// <summary>Элемент фокус-блока: название, где увидеть (или кто такой), датировка, текст со ссылками.</summary>
public sealed class CardItem
{
    public string Title { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Where { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Date { get; set; }
    public string Text { get; set; } = "";
    public List<string> SourceIds { get; set; } = [];
}

/// <summary>Акцент карточки: темы фокуса и покрытие тем источниками (high/medium/low).</summary>
public sealed class CardFocus
{
    public List<string> Topics { get; set; } = [];
    public Dictionary<string, string> Coverage { get; set; } = [];
}

public sealed class Recommendation
{
    public ObjectRef Object { get; set; } = new();
    public string Reason { get; set; } = "";
}

public sealed class ObjectCard
{
    public ObjectRef Object { get; set; } = new();
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<CardBlock> Blocks { get; set; } = [];
    public List<Fact> Facts { get; set; } = [];
    public List<Source> Sources { get; set; } = [];
    public Timeline? Timeline { get; set; }
    public List<Recommendation> Recommendations { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    /// <summary>Контроль качества текста (§3): проверки кодом и оценка LLM-судьи. null — карточка без текста.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CardQuality? Quality { get; set; }
    /// <summary>Старые снимки (§4.4): PastVu с описанием, событием хронологии и точкой «тогда/сейчас». null — снимков нет.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<ImageAsset>? Gallery { get; set; }
    /// <summary>Акцент персонализации (быстрая карточка): темы фокуса и покрытие тем.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CardFocus? Focus { get; set; }
}

public sealed class CardQuality
{
    /// <summary>Замечания кодом к итоговому тексту (пусто — всё в порядке).</summary>
    public List<string> Issues { get; set; } = [];
    /// <summary>Оценки судьи 1–5 (null — судья выключен или недоступен).</summary>
    public Dictionary<string, int>? Judge { get; set; }
    /// <summary>Был ли повтор написания по замечаниям (не больше одного).</summary>
    public bool Rewritten { get; set; }
}

public sealed class Timeline
{
    public List<TimelineEvent> Events { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

// ------------------------------------------------------------------ распознавание

public enum RecognitionStatus { Recognized, Ambiguous, NotFound }

public sealed class RecognitionResult
{
    public RecognitionStatus Status { get; set; }
    public List<ObjectRef> Candidates { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

// ------------------------------------------------------------------ маршрут

public enum RoutingStatus { Verified, Approximate, Unavailable }

public sealed class RoutePoint
{
    public int Order { get; set; }
    public ObjectRef Object { get; set; } = new();
    public string Reason { get; set; } = "";
    /// <summary>Степень интереса для этого посетителя: 3 — обязательно, 2 — стоит зайти, 1 — если будет время.</summary>
    public int InterestLevel { get; set; } = 1;
    /// <summary>Оценка интереса кодом (для порядка степени), в ответ не идёт.</summary>
    [JsonIgnore] public double Interest { get; set; }
    public double? DistanceFromPreviousMeters { get; set; }
    public double? DurationFromPreviousSeconds { get; set; }
    /// <summary>Номер остановки (объекты одного комплекса — одна остановка с подпунктами).</summary>
    public int Stop { get; set; }
    /// <summary>Осмотр этого места, мин (по виду места); сумма по остановке — её осмотр. В публичный ответ v0 не идёт.</summary>
    [JsonIgnore] public int VisitMinutes { get; set; }
    /// <summary>Подсказка для плеча, например «пешком ~32 мин — удобнее на автобусе или такси».</summary>
    public string? LegHint { get; set; }
    /// <summary>Переход к точке (§3, приём 6): сколько идти, в какую сторону, к чему. Считает код по геометрии маршрута.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Transition { get; set; }
}

/// <summary>Остановка: один объект или комплекс (подпункты — <see cref="PointIds"/>).</summary>
public sealed class RouteStop
{
    public int Order { get; set; }
    public string Name { get; set; } = "";
    public List<string> PointIds { get; set; } = [];
    public int VisitMinutes { get; set; }
}

/// <summary>Точка-предложение для маршрута в 2 шага: пользователь отмечает, какие взять.</summary>
public sealed class SuggestedPoint
{
    public ObjectRef Object { get; set; } = new();
    public int InterestLevel { get; set; } = 1;
    public string Reason { get; set; } = "";
    public int VisitMinutes { get; set; }
    /// <summary>Входит в маршрут, уложенный в бюджет времени.</summary>
    public bool Preselected { get; set; }
    /// <summary>Место из mustInclude: всегда в предложении, сверх бюджета тоже.</summary>
    public bool Required { get; set; }
}

public sealed class RouteSuggestion
{
    public List<SuggestedPoint> Points { get; set; } = [];
    /// <summary>Маршрут по предвыбранным (для итогов estimate); в публичный ответ не идёт.</summary>
    [JsonIgnore] public Route? Route { get; set; }
    /// <summary>Нужно ли предложить другие районы старта (рядом мало).</summary>
    [JsonIgnore] public bool SparseHere { get; set; }
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = [];
}

/// <summary>Вариант на другом транспорте, если выбранным в бюджет помещается меньше двух остановок.</summary>
public sealed class RouteAlternative
{
    public Transport Transport { get; set; }
    public List<string> PointNames { get; set; } = [];
    public int EstimatedMinutes { get; set; }
}

/// <summary>GeoJSON LineString: coordinates — массив [longitude, latitude].</summary>
public sealed class GeoJsonLineString
{
    public string Type { get; set; } = "LineString";
    public List<double[]> Coordinates { get; set; } = [];
}

public sealed class Route
{
    public string Id { get; set; } = "";
    public GeoPoint Origin { get; set; } = new(0, 0);
    public List<RoutePoint> Points { get; set; } = [];
    public GeoJsonLineString? Geometry { get; set; }
    public double? TotalDistanceMeters { get; set; }
    public double? TotalDurationSeconds { get; set; }
    /// <summary>Нога назад к старту у кольцевого маршрута (иначе 0); входит в итоги.</summary>
    [JsonIgnore] public double? ReturnSeconds { get; set; }
    [JsonIgnore] public double? ReturnMeters { get; set; }
    public RoutingStatus RoutingStatus { get; set; }
    /// <summary>Предупреждения для пользователя (служебные подробности — в diagnostics).</summary>
    public List<string> Warnings { get; set; } = [];
    public Transport Transport { get; set; }
    public int? TimeBudgetMinutes { get; set; }
    /// <summary>Кольцо (финиш у старта) или путь в сторону центра.</summary>
    public bool IsLoop { get; set; }
    public List<RouteStop> Stops { get; set; } = [];
    public double? TotalVisitSeconds { get; set; }
    /// <summary>Дорога + осмотр, мин.</summary>
    public int? EstimatedTotalMinutes { get; set; }
    /// <summary>Честный ответ для разреженного района: что есть рядом и что даст другой транспорт.</summary>
    public string? Message { get; set; }
    public RouteAlternative? Alternative { get; set; }
    /// <summary>Язык сообщений и предупреждений (ru | en), из предпочтений; в ответ не идёт.</summary>
    [JsonIgnore] public string Language { get; set; } = "ru";
}

// ------------------------------------------------------------------ тест

public sealed class QuizOption
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class QuizQuestion
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public List<QuizOption> Options { get; set; } = [];
    public string CorrectOptionId { get; set; } = "";
    public string Explanation { get; set; } = "";
    /// <summary>ID материалов и фактов клиента, на которых основан вопрос.</summary>
    public List<string> MaterialRefs { get; set; } = [];
    public List<string> SourceIds { get; set; } = [];
}

public sealed class Quiz
{
    public List<QuizQuestion> Questions { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}
