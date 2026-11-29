using System.Text.Json.Serialization;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Services.Story;

/// <summary>Тип объекта для базового минимума (09 §Q2).</summary>
public enum StoryObjectType { Church, Museum, Monument, Monastery, Civil, Fortress, Archaeology, Minor }

/// <summary>Объект рассказа: единый ID (<c>wd:Q…</c>, <c>osm:way/…</c>, <c>geo:&lt;geohash8&gt;</c>), название, тип.</summary>
public sealed class StoryObject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public StoryObjectType Type { get; set; } = StoryObjectType.Minor;
    public string City { get; set; } = "Великий Новгород";
    /// <summary>Заголовок статьи Википедии, если известен (иначе поиск по названию).</summary>
    public string? WikipediaTitle { get; set; }
    public GeoPoint? Location { get; set; }
    /// <summary>Подсказка для поиска (адрес, уточнение), не обязательна.</summary>
    public string? Hint { get; set; }

    public ObjectRef ToRef() => new()
    {
        Id = Id, Name = Name, Aliases = [.. Aliases], Location = Location,
        SourceRefs = WikipediaTitle is null ? [] : [$"wikipedia:ru:{WikipediaTitle}"],
    };
}

/// <summary>Профиль рассказа (07 §Параметры, 09 §Q4). Все поля необязательные.</summary>
public sealed class StoryProfile
{
    /// <summary>Темы по важности, до 3: creation, architecture, architecture_details, frescoes, icons, people, war, restoration, legends, religion, curiosities, city…</summary>
    public List<string> Interests { get; set; } = [];
    public string? Wish { get; set; }
    /// <summary>guide (живо), facts (по делу), academic (научно), kids (для детей).</summary>
    public string Style { get; set; } = "guide";
    /// <summary>short / medium / detailed — глубина раскрытия, а не число слов.</summary>
    public string Depth { get; set; } = "medium";
    /// <summary>novice / familiar / expert.</summary>
    public string Knowledge { get; set; } = "novice";
    /// <summary>none / some / more.</summary>
    public string Legends { get; set; } = "some";
    public bool WithChild { get; set; }
    public int? ChildAge { get; set; }
    public string Language { get; set; } = "ru";
    public List<string> SeenFactIds { get; set; } = [];

    public string Key() => $"{string.Join("+", Interests)}|{Wish}|{Style}|{Depth}|{Knowledge}|{Legends}|{WithChild}|{ChildAge}|{Language}";
}

/// <summary>Страница источника в кэше (по нормализованному URL).</summary>
public sealed class CachedPage
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string Query { get; set; } = "";
    public double SearchScore { get; set; }
    public bool IsWikipedia { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    /// <summary>Окна текста ~900 символов (уже очищенные).</summary>
    public List<string> Windows { get; set; } = [];
}

/// <summary>Кэш источников объекта: не зависит от профиля, дополняется запросами под новые интересы.</summary>
public sealed class ObjectSourceCache
{
    public string ObjectId { get; set; } = "";
    public List<string> Queries { get; set; } = [];
    /// <summary>Интересы, под которые уже искали (пустая строка — общий обзор).</summary>
    public List<string> CoveredInterests { get; set; } = [];
    public List<CachedPage> Pages { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>
    /// Интересы, поиск под которые упал (сеть, 4xx/5xx Tavily или Википедии): покрыты только до этого момента, потом ищем заново.
    /// Без отметки — поиск прошёл, результат окончательный.
    /// </summary>
    public Dictionary<string, DateTimeOffset> RetryAt { get; set; } = [];
}

/// <summary>Фрагмент, переданный рассказчику, с номером [n].</summary>
public sealed record StoryFragment(int N, string Url, string Title, string Text);

// ---------- знания (второй вызов, кэшируются) ----------

public sealed class KnowledgeSubject
{
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    /// <summary>icon, fresco, building_part, person, event, artifact, building, other.</summary>
    public string Type { get; set; } = "other";
    /// <summary>preserved / destroyed / lost / moved / restored / unknown.</summary>
    public string Preservation { get; set; } = "unknown";
    /// <summary>Где находится сейчас (если сказано в источнике).</summary>
    public string Location { get; set; } = "";
    public string Date { get; set; } = "";
    public List<int> SourceIds { get; set; } = [];
}

public sealed class KnowledgeFact
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>fact / hypothesis / tradition.</summary>
    public string Certainty { get; set; } = "fact";
    public List<int> SourceIds { get; set; } = [];
}

public sealed class KnowledgeEvent
{
    public string Date { get; set; } = "";
    public int? Year { get; set; }
    public string Text { get; set; } = "";
    /// <summary>fact / hypothesis / tradition (проверка кодом).</summary>
    public string Certainty { get; set; } = "fact";
    public List<int> SourceIds { get; set; } = [];
}

public sealed class KnowledgeConflict
{
    public string Topic { get; set; } = "";
    public string Description { get; set; } = "";
    public List<int> SourceIds { get; set; } = [];
}

public sealed class KnowledgeConcept
{
    /// <summary>identity, origin, purpose, significance, present_state, founder, dedication…</summary>
    public string Concept { get; set; } = "";
    /// <summary>known / unknown.</summary>
    public string Status { get; set; } = "unknown";
    public string Value { get; set; } = "";
    public List<int> SourceIds { get; set; } = [];
}

/// <summary>Знания об объекте (профиля не знают). Номера источников — по URL из <see cref="SourceUrls"/>.</summary>
public sealed class ObjectKnowledge
{
    public string ObjectId { get; set; } = "";
    /// <summary>URL источников, номера которых использованы в sourceIds (sourceIds = индекс + 1).</summary>
    public List<string> SourceUrls { get; set; } = [];
    public List<KnowledgeSubject> Subjects { get; set; } = [];
    public List<KnowledgeFact> Facts { get; set; } = [];
    public List<KnowledgeEvent> Events { get; set; } = [];
    public List<KnowledgeFact> Traditions { get; set; } = [];
    public List<KnowledgeConflict> Conflicts { get; set; } = [];
    public List<KnowledgeConcept> Basics { get; set; } = [];
    /// <summary>Тексты фрагментов, из которых извлечены знания (нумерация = sourceIds): нужны, чтобы хронология и доп. факты показывали проверяемый источник.</summary>
    public List<StoryFragment> Sources { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

// ---------- результат рассказа ----------

public sealed class StoryStep
{
    public string Id { get; set; } = "";
    /// <summary>Заголовок‑шаг истории (только в варианте steps).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Title { get; set; }
    /// <summary>Строка‑суть (план).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Gist { get; set; }
    /// <summary>Опоры из плана.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Anchors { get; set; }
    public string Text { get; set; } = "";
    public List<string> Topics { get; set; } = [];
    /// <summary>Какой интерес раскрывает шаг (ключ интереса, basics или legend) — вариант flow.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Focus { get; set; }
    /// <summary>На что обратить внимание с места посетителя (0–2) — вариант flow.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Look { get; set; }
    /// <summary>Вопрос или задание ребёнку — вариант flow, детский режим.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Question { get; set; }
    /// <summary>provisional → validated / withheld (по проверкам кода).</summary>
    public string Status { get; set; } = "provisional";
    public List<StoryMedia> Media { get; set; } = [];
    /// <summary>Наглядные элементы шага (вариант flowx): цитата, цифра, сравнение, мини-хронология, загадка, «тогда и сейчас».</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<StoryExtra>? Extras { get; set; }
    /// <summary>Вариант blocks: id блока персонализации (пусто — шаг главной истории).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Block { get; set; }
    /// <summary>Форма блока: text | cards | timeline | numbers | tasks | glossary | quote.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Form { get; set; }
    /// <summary>Метка «для вас»: почему блок показан.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ForWhom { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<StoryBlockItem>? Items { get; set; }
}

public sealed class StoryIssue
{
    public string StepId { get; set; } = "";
    public string Sentence { get; set; } = "";
    /// <summary>bad_ref, no_ref, unsupported, lost_as_existing, legend_as_fact, cliche, verbatim, invented_location.</summary>
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public bool Critical { get; set; }
    /// <summary>Предложение как в тексте (со ссылками) — для правки редактором.</summary>
    [JsonIgnore] public string Original { get; set; } = "";
    /// <summary>Исправлено редактором: было → стало (пусто — предложение убрано).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FixedTo { get; set; }
}

public sealed class StoryRepair
{
    public string StepId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
}

public sealed class StoryMedia
{
    public string Subject { get; set; } = "";
    public string? Url { get; set; }
    public string? PageUrl { get; set; }
    public string Caption { get; set; } = "";
    public string Source { get; set; } = "";
    /// <summary>verified / probable.</summary>
    public string Match { get; set; } = "probable";
    public string? License { get; set; }
}

public sealed class StoryTimelineItem
{
    public string Date { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>fact / hypothesis / tradition — показывается пометкой «по преданию», «предположительно».</summary>
    public string Certainty { get; set; } = "fact";
    public List<int> SourceIds { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StoryMedia? OldPhoto { get; set; }
}

public sealed class StoryResult
{
    public string ObjectId { get; set; } = "";
    public string ObjectName { get; set; } = "";
    public string Variant { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public StoryProfile Profile { get; set; } = new();
    public List<StoryStep> Steps { get; set; } = [];
    public List<StoryFragment> Fragments { get; set; } = [];
    public List<StoryIssue> Issues { get; set; } = [];
    /// <summary>Правки редактора (было → стало) — для владельца, в карточку не идут.</summary>
    public List<StoryRepair> Repairs { get; set; } = [];
    public List<StoryTimelineItem> Timeline { get; set; } = [];
    public List<KnowledgeFact> ExtraFacts { get; set; } = [];
    public List<StoryMedia> Gallery { get; set; } = [];
    /// <summary>«Куда дальше»: маршруты от места посетителя (если включены).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<StoryRoute>? Routes { get; set; }
    /// <summary>Общее фото объекта — место, откуда ведётся рассказ.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StoryMedia? Cover { get; set; }
    public List<string> Warnings { get; set; } = [];
    public List<string> Queries { get; set; } = [];
    public Dictionary<string, double> Timings { get; set; } = [];
    public int LlmCalls { get; set; }
    public int TavilyCredits { get; set; }
    public bool SourcesFromCache { get; set; }
    public bool KnowledgeFromCache { get; set; }
    public string Model { get; set; } = "";
    public int Words { get; set; }
    /// <summary>Шапка карточки (код, Wikidata/знания): название, тип, дата, статус охраны, адрес.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StoryHeader? Header { get; set; }
    /// <summary>Суть: чем объект известен и почему важен (1–2 предложения модели).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Essence { get; set; }
    /// <summary>Рядом: 2–3 ближайших объекта с расстоянием (код, из каталога маршрутов).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<StoryNearby>? Nearby { get; set; }
    /// <summary>Вариант blocks: план карточки от кода (блоки, бюджет, интересы без материала).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StoryBlockPlan? BlockPlan { get; set; }
    /// <summary>Заметка в конце рассказа (например, по интересу не нашлось источников).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Note { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Raw { get; set; }
}

public sealed class StoryHeader
{
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    /// <summary>Дата создания (как в источнике); пусто — поле не показывается.</summary>
    public string Date { get; set; } = "";
    /// <summary>Статус охраны (Wikidata P1435); пусто — не показывается.</summary>
    public string Status { get; set; } = "";
    public string Address { get; set; } = "";
    public string Website { get; set; } = "";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    /// <summary>Откуда поля шапки: wikidata / knowledge.</summary>
    public string Source { get; set; } = "";
}

public sealed class StoryNearby
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Meters { get; set; }
    public string See { get; set; } = "";
    public string? SourceUrl { get; set; }
    public string? Photo { get; set; }
}

public sealed class StoryExtra
{
    /// <summary>quote | number | compare | timeline | riddle | then_now.</summary>
    public string Type { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Who { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Value { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Caption { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LeftTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Left { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RightTitle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Right { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<StoryExtraItem>? Items { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Answer { get; set; }
    public List<int> SourceIds { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StoryMedia? Then { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StoryMedia? Now { get; set; }
}

public sealed class StoryExtraItem
{
    public string Date { get; set; } = "";
    public string Text { get; set; } = "";
}
