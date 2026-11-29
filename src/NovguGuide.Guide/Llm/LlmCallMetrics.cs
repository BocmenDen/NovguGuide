using System.Text.Json.Nodes;
using NovguGuide.Guide.Providers;
using NovguGuide.Sdk.Llm;

namespace NovguGuide.Guide.Llm;

/// <summary>
/// Метрики вызовов модели в рамках одного HTTP-запроса. Создаются middleware (<see cref="Begin"/>), заполняются
/// <see cref="GuideLlm"/> (логический вызов роли) и адаптером (каждая HTTP-попытка: модель, запасная ли, статус, время,
/// токены). Ни текстов промптов, ни данных пользователя здесь нет.
/// </summary>
public sealed class LlmCallMetrics
{
    static readonly AsyncLocal<LlmCallMetrics?> CurrentRequest = new();
    static readonly AsyncLocal<LlmCallRecord?> CurrentCall = new();

    readonly object _lock = new();
    readonly List<LlmCallRecord> _calls = [];

    public static LlmCallMetrics? Current => CurrentRequest.Value;

    /// <summary>Начать сбор для текущего запроса (новый сборщик; значение AsyncLocal восстановится при выходе из middleware).</summary>
    public static LlmCallMetrics Begin()
    {
        var m = new LlmCallMetrics();
        CurrentRequest.Value = m;
        return m;
    }

    public IReadOnlyList<LlmCallRecord> Calls { get { lock (_lock) return _calls.ToList(); } }

    /// <summary>Логический вызов роли: открыть запись (для текущего async-потока).</summary>
    internal static LlmCallRecord? StartCall(LlmRole role, string stage)
    {
        if (CurrentRequest.Value is not { } m) return null;
        var call = new LlmCallRecord { Role = role, Stage = stage };
        lock (m._lock) m._calls.Add(call);
        CurrentCall.Value = call;
        return call;
    }

    /// <summary>HTTP-попытка адаптера — в текущий логический вызов.</summary>
    public static void Attempt(LlmAttemptInfo a) => CurrentCall.Value?.AddAttempt(a);

    /// <summary>Последний ответ не прошёл разбор или схему.</summary>
    public static void Rejected() => CurrentCall.Value?.MarkLastRejected();

    public int CallCount => Calls.Count;
    public long LlmMs => Calls.Sum(c => c.ElapsedMs);

    /// <summary>Сводка по этапам (для заголовков, лога и блока diagnostics).</summary>
    public JsonObject ToJson(long totalMs)
    {
        var calls = Calls.ToList();
        var stages = new JsonArray(calls.GroupBy(c => c.Stage).OrderBy(g => calls.IndexOf(g.First())).Select(g => (JsonNode)new JsonObject
        {
            ["stage"] = g.Key,
            ["role"] = g.First().Role.ToString(),
            ["calls"] = g.Count(),
            ["attempts"] = g.Sum(c => c.Attempts.Count),
            ["retries"] = g.Sum(c => c.Retries),
            ["fallbacks"] = g.Count(c => c.UsedFallback),
            ["failed"] = g.Count(c => c.Status != "ok"),
            ["llmMs"] = g.Sum(c => c.ElapsedMs),
            ["maxCallMs"] = g.Max(c => c.ElapsedMs),
            ["models"] = new JsonArray(g.SelectMany(c => c.Attempts.Select(a => a.Model)).Distinct().Select(m => (JsonNode)m).ToArray()),
            ["statuses"] = Counts(g.SelectMany(c => c.Attempts.Select(a => a.Status))),
            ["promptTokens"] = Sum(g.SelectMany(c => c.Attempts.Select(a => a.PromptTokens))),
            ["completionTokens"] = Sum(g.SelectMany(c => c.Attempts.Select(a => a.CompletionTokens))),
        }).ToArray());
        return new JsonObject
        {
            ["llmCalls"] = calls.Count,
            ["llmAttempts"] = calls.Sum(c => c.Attempts.Count),
            ["retries"] = calls.Sum(c => c.Retries),
            ["fallbacks"] = calls.Count(c => c.UsedFallback),
            ["failedCalls"] = calls.Count(c => c.Status != "ok"),
            ["llmMs"] = calls.Sum(c => c.ElapsedMs),
            ["totalMs"] = totalMs,
            ["stages"] = stages,
            ["calls"] = new JsonArray(calls.Select(c => (JsonNode)c.ToJson()).ToArray()),
        };
    }

    static JsonObject Counts(IEnumerable<string> statuses)
    {
        var o = new JsonObject();
        foreach (var g in statuses.GroupBy(s => s).OrderBy(g => g.Key, StringComparer.Ordinal)) o[g.Key] = g.Count();
        return o;
    }

    static JsonNode? Sum(IEnumerable<int?> values)
    {
        var known = values.Where(v => v.HasValue).ToList();
        return known.Count == 0 ? null : known.Sum(v => v!.Value);
    }
}

/// <summary>Один логический вызов роли и его HTTP-попытки.</summary>
public sealed class LlmCallRecord
{
    readonly object _lock = new();
    readonly List<LlmAttemptInfo> _attempts = [];

    public LlmRole Role { get; init; }
    public string Stage { get; init; } = "";
    public string Status { get; set; } = "ok";
    public long ElapsedMs { get; set; }

    public IReadOnlyList<LlmAttemptInfo> Attempts { get { lock (_lock) return _attempts.ToList(); } }

    /// <summary>Повторы: все HTTP-попытки сверх первой (повтор после ошибки, исправление JSON, запасная модель).</summary>
    public int Retries => Math.Max(0, Attempts.Count - 1);
    public bool UsedFallback => Attempts.Any(a => a.ModelIndex > 0);
    public string? Model => Attempts.LastOrDefault()?.Model;

    internal void AddAttempt(LlmAttemptInfo a) { lock (_lock) _attempts.Add(a); }

    internal void MarkLastRejected()
    {
        lock (_lock)
            if (_attempts.Count > 0) _attempts[^1] = _attempts[^1] with { Status = "invalid_json" };
    }

    public JsonObject ToJson() => new()
    {
        ["role"] = Role.ToString(),
        ["stage"] = Stage,
        ["status"] = Status,
        ["ms"] = ElapsedMs,
        ["model"] = Model,
        ["attempts"] = new JsonArray(Attempts.Select(a => (JsonNode)new JsonObject
        {
            ["attempt"] = a.Attempt, ["model"] = a.Model, ["fallback"] = a.ModelIndex > 0, ["status"] = a.Status, ["ms"] = a.ElapsedMs,
            ["promptTokens"] = a.PromptTokens, ["completionTokens"] = a.CompletionTokens,
        }).ToArray()),
    };
}
