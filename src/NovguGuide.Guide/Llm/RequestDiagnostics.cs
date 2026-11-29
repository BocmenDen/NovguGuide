using System.Text.Json.Nodes;

namespace NovguGuide.Guide.Llm;

/// <summary>
/// Служебные детали запроса (проверки ограничений маршрута, ранжирование, технические предупреждения).
/// Не попадают в основной ответ: сервер показывает их только в блоке <c>diagnostics</c> (<c>?diagnostics=true</c>).
/// </summary>
public static class RequestDiagnostics
{
    static readonly AsyncLocal<JsonObject?> Current = new();

    /// <summary>Начать сбор для текущего запроса (вызывает middleware).</summary>
    public static JsonObject Begin() => Current.Value = new JsonObject();

    public static JsonObject? Snapshot => Current.Value;

    public static void Set(string key, JsonNode? value)
    {
        if (Current.Value is { } bag) lock (bag) bag[key] = value;
    }

    /// <summary>Добавить строку в список <c>notes</c>.</summary>
    public static void Note(string text)
    {
        if (Current.Value is not { } bag) return;
        lock (bag)
        {
            if (bag["notes"] is not JsonArray notes) bag["notes"] = notes = new JsonArray();
            notes.Add(text);
        }
    }
}
