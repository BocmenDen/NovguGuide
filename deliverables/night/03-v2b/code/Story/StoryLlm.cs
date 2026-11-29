using System.Text;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services.Fast;

namespace NovguGuide.Guide.Services.Story;

/// <summary>Настройки рассказа (ключи — только из secrets.json/окружения, не логируются).</summary>
public sealed class StoryOptions
{
    public string GeminiApiKey { get; set; } = "";
    public string TavilyApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/openai";
    public string Model { get; set; } = "gemini-3.5-flash-lite";
    /// <summary>Модель для коротких служебных вызовов (запросы в поиск).</summary>
    public string FastModel { get; set; } = "gemini-3.5-flash-lite";
    public string NarratorReasoning { get; set; } = "low";
    public string QueryReasoning { get; set; } = "minimal";
    public string KnowledgeReasoning { get; set; } = "low";
    public int Retries { get; set; } = 3;
    public int TimeoutSeconds { get; set; } = 120;
    /// <summary>Каталог дискового кэша (источники по объекту, страницы по URL, знания).</summary>
    public string CacheDir { get; set; } = "cache/story";
    public int MaxFragments { get; set; } = 10;
    /// <summary>Строить блок «Куда дальше» (маршруты от места посетителя).</summary>
    public bool Routes { get; set; }
    public int FragmentChars { get; set; } = 3500;
    public int ExtractPages { get; set; } = 6;
    public double Temperature { get; set; } = 0.4;
}

/// <summary>Результат одного вызова: текст, замеры, число попыток.</summary>
public sealed record LlmCall(string Text, LlmStreamStats Stats, int Attempts, double Seconds, double? MarkAt);

/// <summary>Вызов Gemini с JSON-схемой, повтором при 429/503/обрыве и отметкой времени (например, «первый шаг готов»).</summary>
public sealed class StoryLlm(HttpClient http, StoryOptions options)
{
    readonly OpenAiStream cloud = new(http, options.BaseUrl, options.GeminiApiKey);
    public bool IsConfigured => cloud.IsConfigured;
    /// <summary>Последняя ошибка потока (код, без данных запроса) — для замеров.</summary>
    public string? LastError { get; private set; }

    /// <param name="mark">Проверка накопленного текста: true — отметить время (один раз).</param>
    public async Task<LlmCall> JsonAsync(string model, string reasoning, string system, string user, JsonObject schema, string schemaName,
        int maxTokens, double temperature, Func<double> clock, CancellationToken ct, Func<string, bool>? mark = null)
    {
        var sb = new StringBuilder();
        var started = clock();
        for (var attempt = 1; ; attempt++)
        {
            sb.Clear();
            var format = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = schemaName, ["schema"] = schema.DeepClone() } };
            double? markAt = null;
            await Throttle(ct);
            try
            {
                var stats = await cloud.ChatAsync(model, reasoning, system, user, maxTokens, temperature, piece =>
                {
                    sb.Append(piece);
                    if (markAt is null && mark is not null && mark(sb.ToString())) markAt = Math.Round(clock(), 2);
                }, clock, options.TimeoutSeconds, ct, format);
                if (stats.DoneReason == "aborted" && attempt <= options.Retries)
                {
                    LastError = stats.StreamError ?? "aborted";
                    await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
                    continue;
                }
                return new LlmCall(sb.ToString(), stats, attempt, Math.Round(clock() - started, 2), markAt);
            }
            catch (ProviderException ex) when (ex.Code is "provider_unavailable" or "provider_rate_limited" or "provider_timeout" && attempt <= options.Retries)
            {
                // бесплатный Gemini: 429 — минута на окно лимита, 503 — короткая пауза
                await Task.Delay(TimeSpan.FromSeconds(ex.Code == "provider_rate_limited" ? 30 * attempt : 10 * attempt), ct);
            }
        }
    }

    /// <summary>Без потока: целый ответ или быстрый отказ (503 до генерации) — для фоновых длинных JSON (знания).</summary>
    public async Task<LlmCall> JsonWholeAsync(string model, string reasoning, string system, string user, JsonObject schema, string schemaName,
        int maxTokens, double temperature, Func<double> clock, CancellationToken ct)
    {
        var started = clock();
        for (var attempt = 1; ; attempt++)
        {
            await Throttle(ct);
            var body = new JsonObject
            {
                ["model"] = model, ["temperature"] = temperature, ["max_tokens"] = maxTokens,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system }, new JsonObject { ["role"] = "user", ["content"] = user }),
                ["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = schemaName, ["schema"] = schema.DeepClone() } },
            };
            if (!string.IsNullOrWhiteSpace(reasoning)) body["reasoning_effort"] = reasoning;
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{options.BaseUrl.TrimEnd('/')}/chat/completions") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.GeminiApiKey);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            int code;
            try
            {
                using var resp = await http.SendAsync(req, timeout.Token);
                code = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(timeout.Token));
                    var choice = root?["choices"]?[0];
                    var stats = new LlmStreamStats
                    {
                        DoneReason = choice?["finish_reason"]?.GetValue<string>() == "length" ? "length" : "stop",
                        PromptTokens = root?["usage"]?["prompt_tokens"]?.GetValue<int>(), OutputTokens = root?["usage"]?["completion_tokens"]?.GetValue<int>(),
                    };
                    return new LlmCall(choice?["message"]?["content"]?.GetValue<string>() ?? "", stats, attempt, Math.Round(clock() - started, 2), null);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { code = 504; }
            catch (HttpRequestException) { code = 503; }
            LastError = code.ToString();
            if (attempt > options.Retries || code is not (429 or 500 or 503 or 504))
                throw code == 429 ? ProviderException.RateLimited("cloud-llm", "лимит запросов (429)") : ProviderException.Unavailable("cloud-llm", $"cloud-llm вернул {code}");
            await Task.Delay(TimeSpan.FromSeconds(code == 429 ? 30 * attempt : 10 * attempt), ct);
        }
    }

    // Лимит бесплатного ключа — 10 запросов в минуту (вместе с повторами): запуски не чаще одного раза в MinIntervalSeconds на процесс.
    static readonly SemaphoreSlim Gate = new(1, 1);
    static DateTime nextSlot = DateTime.MinValue;
    public static double MinIntervalSeconds { get; set; } = 6.5;

    static async Task Throttle(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var wait = nextSlot - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            nextSlot = DateTime.UtcNow.AddSeconds(MinIntervalSeconds);
        }
        finally { Gate.Release(); }
    }

    public static JsonObject Str(string d = "") => d.Length == 0 ? new() { ["type"] = "string" } : new() { ["type"] = "string", ["description"] = d };
    public static JsonObject Int() => new() { ["type"] = "integer" };
    public static JsonObject Arr(JsonObject items, string d = "") => d.Length == 0 ? new() { ["type"] = "array", ["items"] = items } : new() { ["type"] = "array", ["items"] = items, ["description"] = d };
    public static JsonObject Enum(params string[] values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
    public static JsonObject Obj(JsonObject props, params string[] req) =>
        new() { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray((req.Length == 0 ? props.Select(p => p.Key).ToArray() : req).Select(r => (JsonNode)r).ToArray()) };
}
