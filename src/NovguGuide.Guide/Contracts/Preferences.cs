using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Contracts;

/// <summary>Стиль: Story — «как экскурсовод», Facts — «коротко по делу», Academic — «как в книге», Kids — «для детей».</summary>
public enum NarrativeStyle { Story, Facts, Academic, Kids }
public enum TextLength { Short, Medium, Detailed }
public enum Complexity { Simple, Standard, Advanced }
public enum DateDensity { Minimal, Key, Detailed }
public enum LegendDensity { None, Low, Medium, High }
public enum TimelineImageMode { None, ArchivalOnly, ArchivalOrReconstruction }
public enum Popularity { Any, Popular, HiddenGems }
public enum QuizDifficulty { Easy, Medium, Hard }
/// <summary>Как передвигается пользователь: профиль геосервиса, радиус поиска, допустимое плечо.</summary>
public enum Transport { Walk, Bike, Car }
/// <summary>«Что интереснее» — 1–2 чипа вместо весов тем и категорий.</summary>
public enum Interest { Architecture, HistoryPeople, Legends, IconsFrescoes, ViewsPhoto, Museums }
/// <summary>«Подача»: рассказ экскурсовода или коротко по делу.</summary>
public enum Presentation { Story, Brief }

/// <summary>Относительные акценты тем текста, 0..5 (0 — по возможности исключить).</summary>
public sealed class TopicWeights
{
    public double History { get; set; } = 3;
    public double Legends { get; set; } = 3;
    public double Architecture { get; set; } = 3;
    public double Culture { get; set; } = 3;
    public double Archaeology { get; set; } = 3;
    public double People { get; set; } = 3;
    public double Curiosities { get; set; } = 3;

    public double Get(Topic t) => t switch
    {
        Topic.History => History, Topic.Legends => Legends, Topic.Architecture => Architecture, Topic.Culture => Culture,
        Topic.Archaeology => Archaeology, Topic.People => People, Topic.Curiosities => Curiosities, _ => 3,
    };

    public IEnumerable<(string Name, double Value)> All() =>
    [
        ("history", History), ("legends", Legends), ("architecture", Architecture), ("culture", Culture),
        ("archaeology", Archaeology), ("people", People), ("curiosities", Curiosities),
    ];
}

/// <summary>
/// Профиль предпочтений (SPEC §3). Клиент передаёт его в каждом запросе целиком; пропущенные поля получают значения
/// по умолчанию из инициализаторов. Ограничения — в <see cref="PreferenceRules"/>, схема для UI — <see cref="PreferencesSchema"/>.
/// </summary>
public sealed class Preferences
{
    public string Language { get; set; } = "ru";
    public List<ObjectCategory> ObjectCategories { get; set; } = [];
    // Поля, которые выводятся из ключевых настроек, помнят, задал ли их клиент явно: явное значение не переопределяется.
    TopicWeights _topicWeights = new();
    NarrativeStyle _narrativeStyle = NarrativeStyle.Story;
    TextLength _textLength = TextLength.Medium;
    Complexity _complexity = Complexity.Standard;
    LegendDensity _legendDensity = LegendDensity.Medium;
    public TopicWeights TopicWeights { get => _topicWeights; set { _topicWeights = value; Explicit.Add(nameof(TopicWeights)); } }
    public NarrativeStyle NarrativeStyle { get => _narrativeStyle; set { _narrativeStyle = value; Explicit.Add(nameof(NarrativeStyle)); } }
    public TextLength TextLength { get => _textLength; set { _textLength = value; Explicit.Add(nameof(TextLength)); } }
    public Complexity Complexity { get => _complexity; set { _complexity = value; Explicit.Add(nameof(Complexity)); } }
    public DateDensity DateDensity { get; set; } = DateDensity.Key;
    public LegendDensity LegendDensity { get => _legendDensity; set { _legendDensity = value; Explicit.Add(nameof(LegendDensity)); } }
    public bool IncludeTimeline { get; set; } = true;
    public TimelineImageMode TimelineImageMode { get; set; } = TimelineImageMode.ArchivalOnly;
    public int TimelineMaxEvents { get; set; } = 5;
    public Popularity Popularity { get; set; } = Popularity.Any;
    public int RoutePointCount { get; set; } = 5;
    public bool AvoidViewed { get; set; } = true;
    public bool AvoidPreviousRoutePoints { get; set; } = true;
    public int WalkingRadiusMeters { get; set; } = 3000;
    public int? MaxWalkingMinutes { get; set; }
    /// <summary>Как передвигаетесь. null — пешком с радиусом <see cref="WalkingRadiusMeters"/> (старое поведение).</summary>
    public Transport? Transport { get; set; }
    /// <summary>Сколько времени на маршрут (дорога + осмотр), мин. null — набирается <see cref="RoutePointCount"/> точек.</summary>
    public int? TimeBudgetMinutes { get; set; }
    /// <summary>«Что интереснее»: 1–2 чипа. Задают акценты тем и предпочтительные категории мест (мягко, не фильтр).</summary>
    public List<Interest> Interests { get; set; } = [];
    /// <summary>«Подача». null — по <see cref="NarrativeStyle"/>.</summary>
    public Presentation? Presentation { get; set; }
    /// <summary>«Ещё»: с детьми — стиль «для детей», проще язык, плечо пешком не длиннее 15 мин.</summary>
    public bool WithKids { get; set; }
    /// <summary>«Ещё»: без лестниц / для коляски — исключаются места с отметкой «нет доступа».</summary>
    public bool StepFree { get; set; }
    public QuizDifficulty QuizDifficulty { get; set; } = QuizDifficulty.Medium;

    // Установка выводимого значения без пометки «задано явно».
    internal void TextLengthDerived(TextLength v) => _textLength = v;
    internal void NarrativeStyleDerived(NarrativeStyle v) => _narrativeStyle = v;
    internal void ComplexityDerived(Complexity v) => _complexity = v;
    internal void LegendDensityDerived(LegendDensity v) => _legendDensity = v;
    internal void TopicWeightsDerived(TopicWeights v) => _topicWeights = v;

    /// <summary>Какие выводимые поля клиент задал явно (не сериализуется).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<string> Explicit { get; } = [];

    /// <summary>Предпочтительные категории мест из <see cref="Interests"/> (мягкий бонус при отборе, не сериализуется).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ObjectCategory> PreferredCategories { get; set; } = [];

    /// <summary>Копия профиля (для расчёта варианта на другом транспорте).</summary>
    public Preferences Clone()
    {
        var c = (Preferences)MemberwiseClone();
        c.PreferredCategories = [.. PreferredCategories];
        return c;
    }

    /// <summary>Ориентир числа слов для всей карточки (SPEC: 100–180 / 200–400 / 450–800).</summary>
    public (int Min, int Max) WordBudget => TextLength switch
    {
        TextLength.Short => (100, 180),
        TextLength.Detailed => (450, 800),
        _ => (200, 400),
    };
}

/// <summary>Допустимые диапазоны и проверка профиля. Те же константы публикует <see cref="PreferencesSchema"/>.</summary>
public static partial class PreferenceRules
{
    public const double TopicWeightMin = 0, TopicWeightMax = 5;
    public const int TimelineMaxEventsMin = 1, TimelineMaxEventsMax = 12;
    public const int RoutePointCountMin = 1, RoutePointCountMax = 20;
    public const int WalkingRadiusMin = 100, WalkingRadiusMax = 20000;
    public const int MaxWalkingMinutesMin = 5, MaxWalkingMinutesMax = 480;
    public const int TimeBudgetMin = 15, TimeBudgetMax = 600;

    /// <summary>Ошибки в виде «поле → сообщения» (для Problem Details 400).</summary>
    public static Dictionary<string, string[]> Validate(Preferences? p, string prefix = "preferences")
    {
        var errors = new Dictionary<string, string[]>();
        if (p is null) return errors;
        void Add(string field, string message) => errors[$"{prefix}.{field}"] = [message];

        if (string.IsNullOrWhiteSpace(p.Language) || !Bcp47Re().IsMatch(p.Language)) Add("language", "Ожидается тег BCP 47, например ru или en-US.");
        if (p.TopicWeights is null) Add("topicWeights", "Поле не может быть null.");
        else
            foreach (var (name, value) in p.TopicWeights.All())
                if (double.IsNaN(value) || value < TopicWeightMin || value > TopicWeightMax)
                    Add($"topicWeights.{name}", $"Допустимо {TopicWeightMin}..{TopicWeightMax}.");
        if (p.ObjectCategories is null) Add("objectCategories", "Поле не может быть null.");
        else if (p.ObjectCategories.Distinct().Count() != p.ObjectCategories.Count) Add("objectCategories", "Категории не должны повторяться.");
        if (p.TimelineMaxEvents is < TimelineMaxEventsMin or > TimelineMaxEventsMax) Add("timelineMaxEvents", $"Допустимо {TimelineMaxEventsMin}..{TimelineMaxEventsMax}.");
        if (p.RoutePointCount is < RoutePointCountMin or > RoutePointCountMax) Add("routePointCount", $"Допустимо {RoutePointCountMin}..{RoutePointCountMax}.");
        if (p.WalkingRadiusMeters is < WalkingRadiusMin or > WalkingRadiusMax) Add("walkingRadiusMeters", $"Допустимо {WalkingRadiusMin}..{WalkingRadiusMax}.");
        if (p.MaxWalkingMinutes is { } m && m is < MaxWalkingMinutesMin or > MaxWalkingMinutesMax) Add("maxWalkingMinutes", $"Допустимо {MaxWalkingMinutesMin}..{MaxWalkingMinutesMax} или null.");
        if (p.TimeBudgetMinutes is { } tb && tb is < TimeBudgetMin or > TimeBudgetMax) Add("timeBudgetMinutes", $"Допустимо {TimeBudgetMin}..{TimeBudgetMax} или null.");
        if (p.Interests is null) Add("interests", "Поле не может быть null.");
        else if (p.Interests.Count > 2 || p.Interests.Distinct().Count() != p.Interests.Count) Add("interests", "Выберите 1–2 разных интереса.");
        return errors;
    }

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex Bcp47Re();
}

/// <summary>Описание профиля для GET /api/v1/preferences/schema: строится из DTO, enum и <see cref="PreferenceRules"/>.</summary>
public static class PreferencesSchema
{
    public const string Version = "2.0";

    private static string Camel(string s) => JsonNamingPolicy.CamelCase.ConvertName(s);
    private static JsonArray Values<T>() where T : struct, Enum => new(Enum.GetNames<T>().Select(n => (JsonNode)Camel(n)).ToArray());

    private static JsonObject Labels(params (string Value, string Label)[] items) =>
        new(items.Select(i => new KeyValuePair<string, JsonNode?>(i.Value, i.Label)));

    public static JsonObject Build()
    {
        var d = new Preferences();
        // §1 плана: четыре ключевых вопроса — всё, что нужно для первого маршрута; остальное выводится из них.
        var essentials = new JsonArray
        {
            Field("transport", "enum", "Как передвигаетесь", "walk", Values<Transport>(),
                labels: Labels(("walk", "Пешком"), ("bike", "Велосипед / самокат"), ("car", "Машина / такси")), nullable: true,
                description: "Задаёт радиус поиска и профиль маршрута. null — старый режим по routePointCount."),
            Field("timeBudgetMinutes", "integer", "Сколько есть времени, мин", 60, min: PreferenceRules.TimeBudgetMin, max: PreferenceRules.TimeBudgetMax, nullable: true,
                presets: new JsonArray(30, 60, 120, 240), presetLabels: Labels(("30", "30 минут"), ("60", "1 час"), ("120", "2 часа"), ("240", "Полдня")),
                description: "Дорога + осмотр. Определяет число точек и длину текста (≤ 1 ч — коротко)."),
            Field("interests", "array", "Что интереснее (1–2)", new JsonArray(), items: Values<Interest>(),
                labels: Labels(("architecture", "Архитектура"), ("historyPeople", "История и люди"), ("legends", "Легенды"),
                    ("iconsFrescoes", "Иконы и фрески"), ("viewsPhoto", "Виды и фото")),
                description: "Мягкий приоритет мест и акценты тем; не фильтр."),
            Field("presentation", "enum", "Подача", "story", Values<Presentation>(),
                labels: Labels(("story", "Рассказ"), ("brief", "Коротко")), nullable: true),
        };
        var more = new JsonArray
        {
            Field("stepFree", "boolean", "Без лестниц / с коляской", d.StepFree, description: "Исключаются места, отмеченные как недоступные."),
            Field("withKids", "boolean", "С детьми", d.WithKids, description: "Стиль «для детей», короче переходы пешком."),
        };
        var fields = new JsonArray
        {
            Field("language", "string", "Язык ответа", d.Language, format: "bcp47"),
            Field("objectCategories", "array", "Категории мест", new JsonArray(), items: Values<ObjectCategory>(),
                labels: Labels(("temple", "Храмы"), ("monument", "Памятники"), ("museum", "Музеи"), ("architecture", "Архитектура"),
                    ("archaeology", "Археология"), ("historicBuilding", "Исторические здания"), ("publicSpace", "Общественные пространства"), ("other", "Другое"),
                    ("viewpoint", "Смотровые площадки")),
                description: "Пустой массив — любые категории."),
            TopicWeightsField(d.TopicWeights),
            Field("narrativeStyle", "enum", "Стиль рассказа", Camel(d.NarrativeStyle.ToString()), Values<NarrativeStyle>(),
                labels: Labels(("story", "Как экскурсовод"), ("facts", "Коротко по делу"), ("academic", "Как в книге"), ("kids", "Для детей"))),
            Field("textLength", "enum", "Объём текста", Camel(d.TextLength.ToString()), Values<TextLength>(),
                labels: Labels(("short", "Кратко (100–180 слов)"), ("medium", "Средне (200–400)"), ("detailed", "Подробно (450–800)")),
                description: "Ориентир для всей карточки, не жёсткая гарантия."),
            Field("complexity", "enum", "Сложность языка", Camel(d.Complexity.ToString()), Values<Complexity>(),
                labels: Labels(("simple", "Просто"), ("standard", "Обычно"), ("advanced", "Сложно"))),
            Field("dateDensity", "enum", "Количество дат", Camel(d.DateDensity.ToString()), Values<DateDensity>(),
                labels: Labels(("minimal", "Минимум"), ("key", "Ключевые"), ("detailed", "Подробно"))),
            Field("legendDensity", "enum", "Легенды и предания", Camel(d.LegendDensity.ToString()), Values<LegendDensity>(),
                labels: Labels(("none", "Без легенд"), ("low", "Немного"), ("medium", "Умеренно"), ("high", "Много")),
                description: "Только подтверждённые источниками предания; новые не придумываются."),
            Field("includeTimeline", "boolean", "Показывать хронологию", d.IncludeTimeline),
            Field("timelineImageMode", "enum", "Изображения хронологии", Camel(d.TimelineImageMode.ToString()), Values<TimelineImageMode>(),
                labels: Labels(("none", "Без изображений"), ("archivalOnly", "Только архивные"), ("archivalOrReconstruction", "Архивные или реконструкция")),
                description: "Реконструкция всегда помечается как гипотетическая."),
            Field("timelineMaxEvents", "integer", "Событий в хронологии (макс.)", d.TimelineMaxEvents, min: PreferenceRules.TimelineMaxEventsMin, max: PreferenceRules.TimelineMaxEventsMax),
            Field("popularity", "enum", "Популярность мест", Camel(d.Popularity.ToString()), Values<Popularity>(),
                labels: Labels(("any", "Любые"), ("popular", "Популярные"), ("hiddenGems", "Малоизвестные")),
                description: "Если у провайдера нет данных о популярности, ответ содержит предупреждение."),
            Field("routePointCount", "integer", "Точек в маршруте", d.RoutePointCount, min: PreferenceRules.RoutePointCountMin, max: PreferenceRules.RoutePointCountMax),
            Field("avoidViewed", "boolean", "Не предлагать просмотренное", d.AvoidViewed),
            Field("avoidPreviousRoutePoints", "boolean", "Не повторять точки прошлых маршрутов", d.AvoidPreviousRoutePoints),
            Field("walkingRadiusMeters", "integer", "Радиус прогулки, м", d.WalkingRadiusMeters, min: PreferenceRules.WalkingRadiusMin, max: PreferenceRules.WalkingRadiusMax),
            Field("maxWalkingMinutes", "integer", "Максимум минут пешком", null, min: PreferenceRules.MaxWalkingMinutesMin, max: PreferenceRules.MaxWalkingMinutesMax, nullable: true,
                description: "null — без ограничения."),
            Field("quizDifficulty", "enum", "Сложность теста", Camel(d.QuizDifficulty.ToString()), Values<QuizDifficulty>(),
                labels: Labels(("easy", "Легко"), ("medium", "Средне"), ("hard", "Сложно"))),
        };
        foreach (var f in essentials) f!["group"] = "essentials";
        foreach (var f in more) f!["group"] = "more";
        foreach (var f in fields) f!["group"] = "advanced";
        var all = new JsonArray([.. essentials.Select(f => f!.DeepClone()), .. more.Select(f => f!.DeepClone()), .. fields.Select(f => f!.DeepClone())]);
        return new JsonObject
        {
            ["version"] = Version,
            ["groups"] = new JsonArray(
                new JsonObject { ["name"] = "essentials", ["labelRu"] = "Главное", ["description"] = "Четыре вопроса перед маршрутом." },
                new JsonObject { ["name"] = "more", ["labelRu"] = "Ещё", ["description"] = "Доступность, дети; обязательная точка и финиш задаются в запросе маршрута (constraints)." },
                new JsonObject { ["name"] = "advanced", ["labelRu"] = "Тонкая настройка", ["description"] = "Явное значение заменяет выведенное из главного." }),
            ["fields"] = all,
            ["defaults"] = JsonSerializer.SerializeToNode(d, GuideJson.Options),
        };
    }

    private static JsonObject TopicWeightsField(TopicWeights w)
    {
        var labels = Labels(("history", "История"), ("legends", "Легенды"), ("architecture", "Архитектура"), ("culture", "Культура"),
            ("archaeology", "Археология"), ("people", "Люди"), ("curiosities", "Любопытное"));
        var keys = new JsonArray(w.All().Select(x => (JsonNode)new JsonObject
        {
            ["name"] = x.Name, ["type"] = "number", ["min"] = PreferenceRules.TopicWeightMin, ["max"] = PreferenceRules.TopicWeightMax,
            ["default"] = x.Value, ["labelRu"] = labels[x.Name]!.GetValue<string>(),
        }).ToArray());
        return new JsonObject
        {
            ["name"] = "topicWeights", ["type"] = "object", ["labelRu"] = "Акценты тем", ["keys"] = keys,
            ["description"] = "Относительный акцент 0..5; 0 — по возможности исключить тему.",
        };
    }

    private static JsonObject Field(string name, string type, string label, object? def, JsonArray? values = null,
        JsonArray? items = null, JsonObject? labels = null, int? min = null, int? max = null, bool nullable = false,
        string? format = null, string? description = null, JsonArray? presets = null, JsonObject? presetLabels = null)
    {
        var f = new JsonObject { ["name"] = name, ["type"] = type, ["labelRu"] = label, ["nullable"] = nullable };
        f["default"] = def switch
        {
            null => null,
            JsonNode n => n,
            string s => JsonValue.Create(s),
            int i => JsonValue.Create(i),
            bool b => JsonValue.Create(b),
            _ => throw new ArgumentException("Неподдерживаемый тип значения по умолчанию"),
        };
        if (values is not null) f["values"] = values;
        if (items is not null) f["items"] = new JsonObject { ["type"] = "enum", ["values"] = items };
        if (labels is not null) f["valueLabelsRu"] = labels;
        if (min is not null) f["min"] = min;
        if (max is not null) f["max"] = max;
        if (format is not null) f["format"] = format;
        if (description is not null) f["description"] = description;
        if (presets is not null) f["presets"] = presets;
        if (presetLabels is not null) f["presetLabelsRu"] = presetLabels;
        return f;
    }
}
