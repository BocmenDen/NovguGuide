using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>
/// Поисковые запросы, которые пишет облачная модель под объект и акцент слушателя (Guide:Fast:LlmQueries).
/// Модель знает, что искать у конкретного объекта (названия икон, элементов здания, людей), а шаблон кода — нет.
/// Запросы влияют только на то, что найдётся: факты в карточку по-прежнему попадают только из найденных фрагментов.
/// Первый запрос — всегда обзорный от кода; ошибка или мусор модели — запросы кода.
/// </summary>
public static class SearchQueries
{
    public const int Max = 4;

    static readonly Dictionary<string, string> TopicText = new()
    {
        ["history"] = "история и люди: кто строил, события, перестройки, судьба",
        ["architecture"] = "архитектура: устройство здания, элементы, кладка, перестройки",
        ["icons"] = "иконы, фрески, роспись: конкретные образы, их судьба",
        ["legends"] = "легенды и предания, связанные с объектом",
        ["views"] = "что видно снаружи, откуда смотреть и фотографировать",
    };

    public const string System =
        "Ты составляешь запросы в веб-поиск (русскоязычный интернет) для экскурсовода. По запросу найдутся страницы, из которых потом возьмут факты. " +
        "Каждый запрос — 3–8 слов, обязательно с названием объекта; без кавычек и операторов. " +
        "Называй конкретное, что знаешь об этом объекте по теме (название иконы, элемента здания, имя человека, событие) — так поиск найдёт подробные страницы, а не общие. " +
        "Не повторяй один запрос разными словами. Ответ — JSON по схеме.";

    public static string User(string objectName, string city, FastProfile p)
    {
        var topics = p.HasFocus ? p.Focus : ["architecture", "icons"];
        var legends = p.Legends != "none" && !topics.Contains("legends");
        return $"Объект: {objectName}, {city}.\n" +
               $"Слушателю интересно (по важности): {string.Join("; ", topics.Select(t => TopicText[t]))}" + (legends ? "; немного — предания." : ".") + "\n" +
               $"Обзорный запрос уже есть («{objectName} {city} история»). Напиши ещё до {Max - 1} запросов: " +
               (p.HasFocus ? $"по 1–2 на главную тему ({TopicText[topics[0]]}), остальное — на другие интересы." : "по одному на каждый интерес.");
    }

    public static JsonObject ResponseFormat() => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject
        {
            ["name"] = "queries",
            ["schema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["queries"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } } },
                ["required"] = new JsonArray("queries"),
            },
        },
    };

    /// <summary>
    /// Ответ модели → запросы: обзор кода первым, затем запросы модели (без кавычек, 2–12 слов, с названием объекта — иначе название
    /// дописывается в начало), без повторов; не больше <see cref="Max"/>. Неразборчивый ответ — null (взять запросы кода).
    /// </summary>
    public static List<string>? Parse(string json, string shortName, string city, Regex ours)
    {
        JsonArray? arr;
        try { arr = (JsonNode.Parse(CardJson.StripFence(json)) as JsonObject)?["queries"] as JsonArray; }
        catch (JsonException) { return null; }
        if (arr is null) return null;
        var city1 = city.Split(' ').Last();
        var result = new List<string> { $"{shortName} {city} история" };
        foreach (var n in arr)
        {
            var q = n is JsonValue v && v.TryGetValue<string>(out var s) ? Regex.Replace(s, @"[""«»“”]", " ") : "";
            q = Regex.Replace(q, @"\s+", " ").Trim(' ', '.', ',');
            var words = q.Split(' ').Length;
            if (words < 2 || words > 12) continue;
            if (!ours.IsMatch(q.ToLowerInvariant())) q = $"{shortName} {city1} {q}";
            if (result.Any(r => FastText.Jaccard(r, q) >= 0.6)) continue;
            result.Add(q);
            if (result.Count >= Max) break;
        }
        return result.Count > 1 ? result : null;
    }
}
