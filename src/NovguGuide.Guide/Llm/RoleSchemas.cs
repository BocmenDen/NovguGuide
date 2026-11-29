using System.Text.Json.Nodes;

namespace NovguGuide.Guide.Llm;

/// <summary>JSON-схемы ответов ролей (версия <see cref="Prompts.Version"/>). Это же — parameters функций-ответов.</summary>
public static class RoleSchemas
{
    static JsonObject Str(int? minLength = null, int? maxLength = null, string? description = null)
    {
        var o = new JsonObject { ["type"] = "string" };
        if (minLength is not null) o["minLength"] = minLength;
        if (maxLength is not null) o["maxLength"] = maxLength;
        if (description is not null) o["description"] = description;
        return o;
    }

    static JsonObject NullableStr() => new() { ["type"] = new JsonArray("string", "null") };
    static JsonObject NullableInt() => new() { ["type"] = new JsonArray("integer", "null") };
    static JsonObject Enum(params string[] values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };

    static JsonObject Arr(JsonObject items, int? min = null, int? max = null)
    {
        var o = new JsonObject { ["type"] = "array", ["items"] = items };
        if (min is not null) o["minItems"] = min;
        if (max is not null) o["maxItems"] = max;
        return o;
    }

    static JsonObject Obj(JsonObject props, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = props,
        ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        ["additionalProperties"] = false,
    };

    static JsonObject Warnings() => Arr(Str(maxLength: 300), 0, 10);

    public static JsonObject RecognitionResolver() => Obj(new JsonObject
    {
        ["candidates"] = Arr(Obj(new JsonObject
        {
            ["id"] = Str(1, 200, "Только ID из списка кандидатов"),
            ["rationale"] = Str(1, 400),
        }, "id", "rationale"), 0, 5),
        ["ambiguous"] = new JsonObject { ["type"] = "boolean" },
        ["warnings"] = Warnings(),
    }, "candidates", "ambiguous", "warnings");

    public static readonly string[] FactKinds = ["fact", "legend", "disputed"];
    public static readonly string[] Topics = ["history", "legends", "architecture", "culture", "archaeology", "people", "curiosities"];

    /// <summary>
    /// 3.1 Выписка из ОДНОГО куска ОДНОГО документа. Источник задан запросом, поэтому sourceIds не нужны; quote — точная
    /// цитата, по которой код проверяет, что факт действительно есть в тексте.
    /// </summary>
    public static JsonObject ResearchExtractor() => Obj(new JsonObject
    {
        ["facts"] = Arr(Obj(new JsonObject
        {
            ["text"] = Str(10, 600, "Законченное утверждение"),
            ["kind"] = Enum(FactKinds),
            ["topic"] = Enum(Topics),
            ["dateLabel"] = NullableStr(),
            ["yearFrom"] = NullableInt(),
            ["yearTo"] = NullableInt(),
            ["quote"] = Str(8, 1000, "Точная цитата из текста документа"),
            ["eventTitle"] = NullableStr(),
            ["visible"] = new JsonObject { ["type"] = "boolean", ["description"] = "Это видно глазами с места: фасад, главы, двери, роспись внутри" },
        }, "text", "kind", "topic", "dateLabel", "yearFrom", "yearTo", "quote", "eventTitle"), 0, 40),
        ["warnings"] = Warnings(),
    }, "facts", "warnings");

    /// <summary>3.2 Разбор только тех групп, где код нашёл противоречие (годы, числа).</summary>
    public static JsonObject FactConsolidator() => Obj(new JsonObject
    {
        ["groups"] = Arr(Obj(new JsonObject
        {
            ["groupId"] = Str(1, 20),
            ["conflict"] = new JsonObject { ["type"] = "boolean" },
            ["text"] = Str(10, 800, "Формулировка kind=disputed с обеими версиями"),
            ["dateLabel"] = NullableStr(),
        }, "groupId", "conflict", "text", "dateLabel"), 0, 30),
        ["warnings"] = Warnings(),
    }, "groups", "warnings");

    public static readonly string[] BlockTypes = ["history", "facts", "legends", "architecture", "culture", "archaeology", "people", "other"];

    /// <summary>3.5 План карточки: блоки, их факты и целевой объём.</summary>
    public static JsonObject CardOutliner() => Obj(new JsonObject
    {
        ["title"] = Str(2, 160),
        ["summary"] = Str(10, 600, "1–2 предложения с метками фактов [fN]"),
        ["blocks"] = Arr(Obj(new JsonObject
        {
            ["type"] = Enum(BlockTypes),
            ["heading"] = Str(2, 160),
            ["factIds"] = Arr(Str(1, 20), 1, 30),
            ["targetWords"] = new JsonObject { ["type"] = "integer", ["minimum"] = 10, ["maximum"] = 1000 },
        }, "type", "heading", "factIds", "targetWords"), 1, 8),
        ["warnings"] = Warnings(),
    }, "title", "summary", "blocks", "warnings");

    /// <summary>3.6 Тексты блоков; каждое предложение заканчивается меткой факта [fN].</summary>
    public static JsonObject PersonalizedNarrator() => Obj(new JsonObject
    {
        ["blocks"] = Arr(Obj(new JsonObject
        {
            ["blockId"] = Str(1, 20),
            ["paragraphs"] = Arr(Str(10, 3000), 1, 10),
        }, "blockId", "paragraphs"), 1, 8),
        ["warnings"] = Warnings(),
    }, "blocks", "warnings");

    /// <summary>3.7 Проверка подозрительных предложений по фактам.</summary>
    public static JsonObject FactVerifier() => Obj(new JsonObject
    {
        ["results"] = Arr(Obj(new JsonObject
        {
            ["id"] = Str(1, 20),
            ["verdict"] = Enum("supported", "contradicted", "notFound"),
            ["factIds"] = Arr(Str(1, 20), 0, 10),
            ["note"] = Str(0, 300),
        }, "id", "verdict", "factIds", "note"), 0, 60),
        ["warnings"] = Warnings(),
    }, "results", "warnings");

    /// <summary>§3: LLM-судья — рубрика 1–5 и замечания по блокам.</summary>
    public static JsonObject TextJudge()
    {
        JsonObject Score() => new() { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 5 };
        return Obj(new JsonObject
        {
            ["scores"] = Obj(new JsonObject
            {
                ["engaging"] = Score(), ["whereToLook"] = Score(), ["styleMatch"] = Score(), ["noFluff"] = Score(),
            }, "engaging", "whereToLook", "styleMatch", "noFluff"),
            ["remarks"] = Arr(Obj(new JsonObject
            {
                ["blockId"] = Str(0, 40),
                ["text"] = Str(3, 300, "Что исправить, конкретно"),
            }, "blockId", "text"), 0, 8),
            ["warnings"] = Warnings(),
        }, "scores", "remarks", "warnings");
    }

    public static JsonObject TimelineCurator() => Obj(new JsonObject
    {
        ["events"] = Arr(Obj(new JsonObject
        {
            ["eventId"] = Str(1, 80),
            ["reconstructionDescription"] = NullableStr(),
        }, "eventId", "reconstructionDescription"), 0, 12),
        ["warnings"] = Warnings(),
    }, "events", "warnings");

    public static JsonObject RouteRanker() => Obj(new JsonObject
    {
        ["ranked"] = Arr(Obj(new JsonObject
        {
            ["id"] = Str(1, 200),
            ["reason"] = Str(5, 300),
        }, "id", "reason"), 0, 40),
        ["warnings"] = Warnings(),
    }, "ranked", "warnings");

    public static JsonObject QuizAuthor() => Obj(new JsonObject
    {
        ["questions"] = Arr(Obj(new JsonObject
        {
            ["text"] = Str(5, 400),
            ["options"] = Arr(Str(1, 200), 2, 5),
            ["correctIndex"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 4 },
            ["explanation"] = Str(5, 600),
            ["factIds"] = Arr(Str(1, 80), 1, 5),
        }, "text", "options", "correctIndex", "explanation", "factIds"), 0, 20),
        ["warnings"] = Warnings(),
    }, "questions", "warnings");
}
