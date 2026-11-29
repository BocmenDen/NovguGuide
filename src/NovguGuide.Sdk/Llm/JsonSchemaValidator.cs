using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovguGuide.Sdk.Llm;

/// <summary>
/// Проверка JSON по схеме — подмножество JSON Schema, которого достаточно для ответов моделей:
/// <c>type</c> (в т. ч. массив типов), <c>properties</c>, <c>required</c>, <c>additionalProperties: false</c>,
/// <c>items</c>, <c>enum</c>, <c>minItems</c>/<c>maxItems</c>, <c>minLength</c>/<c>maxLength</c>,
/// <c>minimum</c>/<c>maximum</c>. Неизвестные ключевые слова игнорируются.
/// </summary>
public static class JsonSchemaValidator
{
    /// <summary>Проверить значение по схеме.</summary>
    /// <param name="value">Проверяемый JSON (может быть null).</param>
    /// <param name="schema">JSON-схема.</param>
    /// <returns>Список ошибок вида <c>$.sections[2].kind: значение не из enum</c>; пустой — значение валидно.</returns>
    public static IReadOnlyList<string> Validate(JsonNode? value, JsonObject schema)
    {
        var errors = new List<string>();
        Check(value, schema, "$", errors);
        return errors;
    }

    private static void Check(JsonNode? value, JsonObject schema, string path, List<string> errors)
    {
        if (schema["type"] is { } typeNode)
        {
            var types = typeNode is JsonArray arr ? arr.Select(t => t!.GetValue<string>()).ToArray() : [typeNode.GetValue<string>()];
            if (!types.Any(t => IsType(value, t)))
            {
                errors.Add($"{path}: ожидался тип {string.Join("|", types)}, получено {Describe(value)}");
                return; // дальше проверять бессмысленно
            }
        }

        if (schema["enum"] is JsonArray allowed && !allowed.Any(a => JsonNode.DeepEquals(a, value)))
            errors.Add($"{path}: значение {value?.ToJsonString()} не из списка {allowed.ToJsonString()}");

        switch (value)
        {
            case JsonObject obj:
                var props = schema["properties"] as JsonObject;
                if (schema["required"] is JsonArray required)
                    foreach (var r in required.Select(x => x!.GetValue<string>()))
                        if (!obj.ContainsKey(r) || obj[r] is null && !AllowsNull(props?[r] as JsonObject))
                            errors.Add($"{path}: нет обязательного поля «{r}»");
                if (props is not null)
                    foreach (var (name, sub) in props)
                        if (obj.ContainsKey(name) && sub is JsonObject subSchema)
                            Check(obj[name], subSchema, $"{path}.{name}", errors);
                if (schema["additionalProperties"] is JsonValue ap && ap.TryGetValue<bool>(out var allowExtra) && !allowExtra)
                    foreach (var extra in obj.Select(p => p.Key).Where(k => props is null || !props.ContainsKey(k)))
                        errors.Add($"{path}: лишнее поле «{extra}»");
                break;

            case JsonArray array:
                if (Num(schema, "minItems") is { } min && array.Count < min) errors.Add($"{path}: элементов {array.Count}, нужно не меньше {min}");
                if (Num(schema, "maxItems") is { } max && array.Count > max) errors.Add($"{path}: элементов {array.Count}, нужно не больше {max}");
                if (schema["items"] is JsonObject itemSchema)
                    for (int i = 0; i < array.Count; i++) Check(array[i], itemSchema, $"{path}[{i}]", errors);
                break;

            case JsonValue v when v.TryGetValue<string>(out var s):
                if (Num(schema, "minLength") is { } minL && s.Length < minL) errors.Add($"{path}: строка короче {minL} символов");
                if (Num(schema, "maxLength") is { } maxL && s.Length > maxL) errors.Add($"{path}: строка длиннее {maxL} символов");
                break;

            case JsonValue v when v.GetValueKind() == JsonValueKind.Number:
                var d = Dbl(v);
                if (Num(schema, "minimum") is { } lo && d < lo) errors.Add($"{path}: {d} меньше {lo}");
                if (Num(schema, "maximum") is { } hi && d > hi) errors.Add($"{path}: {d} больше {hi}");
                break;
        }
    }

    private static bool AllowsNull(JsonObject? schema) =>
        schema?["type"] is JsonArray a ? a.Any(t => t!.GetValue<string>() == "null") : schema?["type"]?.GetValue<string>() == "null";

    private static double? Num(JsonObject schema, string key) =>
        schema[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? Dbl(v) : null;

    /// <summary>Число из JsonValue любого происхождения (разобранного или созданного из int/long/double).</summary>
    private static double Dbl(JsonValue v) => double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsType(JsonNode? value, string type) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && Math.Abs(Dbl(v) % 1) < 1e-9,
        _ => true,
    };

    private static string Describe(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind().ToString().ToLowerInvariant(),
        _ => "?",
    };
}
