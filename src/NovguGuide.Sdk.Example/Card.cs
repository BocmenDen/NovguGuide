using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NovguGuide.Sdk.Example;

/// <summary>Карточка объекта — то, что показывает приложение.</summary>
public sealed class MonumentCard
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("hook")] public string Hook { get; set; } = "";
    [JsonPropertyName("short_summary")] public string ShortSummary { get; set; } = "";
    [JsonPropertyName("dating")] public string Dating { get; set; } = "";
    [JsonPropertyName("story")] public string Story { get; set; } = "";
    [JsonPropertyName("sections")] public List<CardSection> Sections { get; set; } = [];
    [JsonPropertyName("look_closer")] public List<string> LookCloser { get; set; } = [];
    [JsonPropertyName("eras")] public List<EraPhoto> Eras { get; set; } = [];
    [JsonPropertyName("quiz")] public Quiz? Quiz { get; set; }
    [JsonPropertyName("sources")] public List<SourceLink> Sources { get; set; } = [];
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
}

public sealed class CardSection
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}

public sealed class EraPhoto
{
    [JsonPropertyName("photo_id")] public long PhotoId { get; set; }
    [JsonPropertyName("caption")] public string Caption { get; set; } = "";
    // Заполняет код по списку PastVu (модели не доверяем адреса):
    [JsonPropertyName("year")] public string? Year { get; set; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; set; }
    [JsonPropertyName("page_url")] public string? PageUrl { get; set; }
}

public sealed class Quiz
{
    [JsonPropertyName("question")] public string Question { get; set; } = "";
    [JsonPropertyName("answer")] public string Answer { get; set; } = "";
}

public sealed class SourceLink
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

public sealed class ExtractedFact
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("year")] public string? Year { get; set; }
    [JsonPropertyName("is_legend")] public bool IsLegend { get; set; }

    public override string ToString() =>
        $"{(IsLegend ? "(легенда) " : "")}{Text}{(string.IsNullOrWhiteSpace(Year) ? "" : $" [{Year}]")}";
}

/// <summary>JSON-схемы функций-ответов. Именно по ним SDK проверяет ответы модели.</summary>
public static class Schemas
{
    static JsonObject Str(string? description = null, int? minLength = null)
    {
        var o = new JsonObject { ["type"] = "string" };
        if (description is not null) o["description"] = description;
        if (minLength is not null) o["minLength"] = minLength;
        return o;
    }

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
    };

    /// <summary>submit_queries: 2–3 поисковых запроса.</summary>
    public static JsonObject Queries() => Obj(new JsonObject
    {
        ["queries"] = Arr(Str("Поисковый запрос 3–6 слов", 5), 2, 3),
    }, "queries");

    /// <summary>submit_facts: факты из одного источника.</summary>
    public static JsonObject Facts() => Obj(new JsonObject
    {
        ["facts"] = Arr(Obj(new JsonObject
        {
            ["text"] = Str("Факт одним предложением с конкретикой", 10),
            ["year"] = new JsonObject { ["type"] = new JsonArray("string", "null"), ["description"] = "Год или период, если есть" },
            ["is_legend"] = new JsonObject { ["type"] = "boolean", ["description"] = "Это предание/легенда" },
        }, "text", "is_legend"), 0, 15),
    }, "facts");

    /// <summary>submit_card: карточка объекта.</summary>
    public static JsonObject Card() => Obj(new JsonObject
    {
        ["name"] = Str("Название объекта", 2),
        ["hook"] = Str("1–2 предложения-крючок; только достоверный факт, без легенд", 20),
        ["short_summary"] = Str("Одно предложение: что это"),
        ["dating"] = Str("Датировка"),
        ["story"] = Str("Связный рассказ, абзацы через пустую строку", 200),
        ["sections"] = Arr(Obj(new JsonObject
        {
            ["kind"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("history", "architecture", "people", "war", "legend", "detail", "today"),
            },
            ["title"] = Str(minLength: 3),
            ["text"] = Str(minLength: 40),
        }, "kind", "title", "text"), 0, 5),
        ["look_closer"] = Arr(Str("Что найти глазами", 10), 1, 4),
        ["eras"] = Arr(Obj(new JsonObject
        {
            ["photo_id"] = new JsonObject { ["type"] = "integer", ["description"] = "Только id из списка PastVu" },
            ["caption"] = Str(),
        }, "photo_id", "caption"), 0, 5),
        ["quiz"] = Obj(new JsonObject { ["question"] = Str(minLength: 10), ["answer"] = Str(minLength: 1) }, "question", "answer"),
        ["confidence"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
    }, "name", "hook", "short_summary", "dating", "story", "sections", "look_closer", "eras", "quiz", "confidence");

    /// <summary>submit_checked: результат сверки с фактами.</summary>
    public static JsonObject Checked() => Obj(new JsonObject
    {
        ["hook"] = Str(minLength: 20),
        ["story"] = Str(minLength: 200),
        ["fixes"] = Arr(Str(), 0, 20),
    }, "hook", "story", "fixes");
}
