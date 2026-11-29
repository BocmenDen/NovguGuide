using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>
/// Structured output: карточка как JSON по схеме, построенной из плана (поле на блок; текст блока — обычная строка с [n]).
/// Модель не может ошибиться в разметке (заголовок на строке с текстом, «- » в связном тексте, «[n]» не там).
/// Готовый JSON переводится в ту же разметку меток и проходит тот же <see cref="BlockStreamParser"/> с проверкой предложений.
/// </summary>
public static partial class CardJson
{
    [GeneratedRegex(@"^[-•*]\s+")] private static partial Regex Bullet();
    [GeneratedRegex(@"^(@\w+)(?:\s+[\w-]+)?(?:\s*\|\s*[^(]*?)?\s+\(")] private static partial Regex Label();

    static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    const string ProseDescription = "связный текст блока, как обычно пишешь: абзацы через пустую строку, номер фрагмента [n] — в тексте перед точкой";

    /// <summary>
    /// JSON-схема ответа: поле на блок плана, в порядке плана. Схема задаёт только каркас — какие блоки, заголовок раздела,
    /// дата отдельно от события; текст внутри блока — обычная строка с [n], без лимитов (объём — «около N слов» в плане).
    /// </summary>
    public static JsonObject Schema(IReadOnlyList<FastPlanBlock> plan)
    {
        var props = new JsonObject();
        foreach (var b in plan)
        {
            props[b.Key] = b.Kind switch
            {
                FastBlockKind.Text when b.Key.StartsWith("section-") => new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["heading"] = Str("свой заголовок 3–7 слов по содержанию раздела"), ["text"] = Str(ProseDescription) },
                    ["required"] = new JsonArray("heading", "text"),
                },
                FastBlockKind.Hook or FastBlockKind.Summary or FastBlockKind.Text or FastBlockKind.Legend => Str(ProseDescription),
                FastBlockKind.Question or FastBlockKind.Dating => Str("одна строка с [n]"),
                FastBlockKind.Items => new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["title"] = Str("название"), ["where"] = Str("где увидеть / кто это; пусто, если неизвестно"),
                            ["date"] = Str("датировка; пусто, если неизвестна"), ["text"] = Str("текст элемента, сколько предложений — в плане; [n] в каждом предложении"),
                        },
                        ["required"] = new JsonArray("title", "where", "date", "text"),
                    },
                },
                FastBlockKind.Timeline => new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["date"] = Str("год или период"), ["event"] = Str("событие с [n]") },
                        ["required"] = new JsonArray("date", "event"),
                    },
                },
                _ => new JsonObject { ["type"] = "array", ["items"] = Str("один пункт с [n]") },
            };
        }
        return new JsonObject
        {
            ["type"] = "object", ["properties"] = props,
            ["required"] = new JsonArray(plan.Select(b => (JsonNode)b.Key).ToArray()),
        };
    }

    /// <summary>Для <c>response_format</c> OpenAI-совместимого API.</summary>
    public static JsonObject ResponseFormat(IReadOnlyList<FastPlanBlock> plan) => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject { ["name"] = "card", ["schema"] = Schema(plan) },
    };

    /// <summary>Тот же план, но блоки названы полями JSON (описание каждого блока — как в режиме меток).</summary>
    public static string PlanText(IReadOnlyList<FastPlanBlock> plan, FastProfile p)
    {
        var lines = BlockPlanner.PlanText(plan, p).Split('\n');
        var sb = new StringBuilder();
        for (int i = 0; i < plan.Count && i < lines.Length; i++)
            sb.AppendLine(Label().Replace(lines[i].TrimEnd(), $"поле \"{plan[i].Key}\"   (", 1));
        return sb.ToString().TrimEnd();
    }

    public const string FormatRule =
        "Формат ответа — JSON по заданной схеме, поле на каждый блок плана. Текстовый блок — одна строка со связным текстом, написанным так же, " +
        "как без JSON: абзацы разделяй пустой строкой, номер фрагмента [n] ставь в тексте перед точкой. Пункты фактов и «посмотрите» — элементы массива строк, " +
        "у каждого [n]; хронология — массив из даты и события с [n]; фокус-блок (items-…) — массив элементов: название, где, дата, текст с [n]. Указания плана «пункты «- …»» означают элементы массива. " +
        "Если для блока во фрагментах нет сведений — пустая строка или пустой массив.";

    public static string UserPrompt(string objectName, string city, IReadOnlyList<FastPlanBlock> plan, FastProfile p, IReadOnlyList<FastFragment> fragments) =>
        $"Объект: {objectName}, {city}.\n\nПлан карточки (поля JSON):\n{PlanText(plan, p)}\n\nФрагменты:\n" +
        string.Join("\n\n", fragments.Select(f => $"[{f.N}] {f.Title}\n{f.Text}"));

    static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : "";
    static string Item(string s) => Bullet().Replace(s.Replace('\n', ' ').Trim(), "");

    /// <summary>JSON модели → разметка меток для <see cref="BlockStreamParser"/>. Неразборчивый JSON — исключение <see cref="JsonException"/>.</summary>
    public static string ToMarkup(string json, IReadOnlyList<FastPlanBlock> plan)
    {
        var root = JsonNode.Parse(StripFence(json)) as JsonObject ?? throw new JsonException("ответ не JSON-объект");
        var sb = new StringBuilder();
        foreach (var b in plan)
        {
            if (root[b.Key] is not { } node) continue;
            switch (b.Kind)
            {
                case FastBlockKind.Hook or FastBlockKind.Summary or FastBlockKind.Text or FastBlockKind.Legend:
                    var section = node is JsonObject;
                    var text = section ? Str(node["text"]) : Str(node);
                    if (text.Length == 0) continue;
                    var heading = section ? Item(Str(node["heading"])) : "";
                    sb.AppendLine(b.Kind switch
                    {
                        FastBlockKind.Hook => "@hook",
                        FastBlockKind.Summary => "@summary",
                        FastBlockKind.Legend => $"@legend | {b.Heading}",
                        _ => heading.Length > 0 ? $"@text {b.Key} | {heading}" : b.Heading.Length > 0 ? $"@text {b.Key} | {b.Heading}" : $"@text {b.Key}",
                    });
                    sb.AppendLine(text.Replace("\r", ""));  // абзацы (пустые строки) и [n] — как в режиме меток
                    break;
                default:
                    var items = b.Kind switch
                    {
                        FastBlockKind.Items => (node as JsonArray ?? []).Where(i => Item(Str(i?["text"])).Length > 0)
                            .Select(i => string.Join(" ¦ ", Item(Str(i?["title"])), Item(Str(i?["where"])), Item(Str(i?["date"])), Item(Str(i?["text"])))).ToList(),
                        FastBlockKind.Timeline => (node as JsonArray ?? []).Select(i => (Item(Str(i?["date"])), Item(Str(i?["event"])))).Where(x => x.Item2.Length > 0)
                            .Select(x => x.Item1.Length > 0 ? $"{x.Item1} | {x.Item2}" : x.Item2).ToList(),
                        _ when node is JsonArray arr => arr.Select(i => Item(Str(i))).Where(x => x.Length > 0).ToList(),
                        _ => [Item(Str(node))],
                    };
                    items = items.Where(x => x.Length > 0).ToList();
                    if (items.Count == 0) continue;
                    var name = b.Kind.ToString().ToLowerInvariant();
                    if (b.Kind == FastBlockKind.Items) name += " " + b.Key;
                    sb.AppendLine(b.Heading.Length > 0 ? $"@{name} | {b.Heading}" : $"@{name}");
                    foreach (var it in items) sb.AppendLine("- " + it);
                    break;
            }
        }
        sb.Append("@end\n");
        return sb.ToString();
    }

    /// <summary>Некоторые модели оборачивают JSON в ```json … ```.</summary>
    internal static string StripFence(string s)
    {
        s = s.Trim();
        if (!s.StartsWith("```")) return s;
        var nl = s.IndexOf('\n');
        var end = s.LastIndexOf("```", StringComparison.Ordinal);
        return nl > 0 && end > nl ? s[(nl + 1)..end] : s;
    }
}
