using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;

namespace NovguGuide.Server;

/// <summary>
/// Внешний слой конвейера: собирает <see cref="LlmCallMetrics"/> на один HTTP-запрос и добавляет заголовки
/// <c>X-Guide-LlmCalls</c>, <c>X-Guide-LlmMs</c> (сумма длительностей вызовов; при параллельных вызовах может быть
/// больше общего времени) и <c>X-Guide-TotalMs</c>. При <c>?diagnostics=true</c> или <c>Guide:Diagnostics:Enabled</c>
/// в JSON-ответ добавляется блок <c>diagnostics</c> с таблицей по этапам. В лог — сводка без промптов и данных пользователя.
/// </summary>
public sealed class LlmMetricsMiddleware(RequestDelegate next, GuideOptions options, ILogger<LlmMetricsMiddleware> log)
{
    public const string CallsHeader = "X-Guide-LlmCalls";
    public const string LlmMsHeader = "X-Guide-LlmMs";
    public const string TotalMsHeader = "X-Guide-TotalMs";

    public async Task InvokeAsync(HttpContext ctx)
    {
        var metrics = LlmCallMetrics.Begin();
        RequestDiagnostics.Begin();
        var watch = Stopwatch.StartNew();
        bool diagnostics = options.Diagnostics.Enabled
            || (ctx.Request.Query.TryGetValue("diagnostics", out var d) && bool.TryParse(d.ToString(), out var on) && on);

        if (!diagnostics)
        {
            ctx.Response.OnStarting(() => { SetHeaders(ctx, metrics, watch.ElapsedMilliseconds); return Task.CompletedTask; });
            try { await next(ctx); }
            finally { LogSummary(ctx, metrics, watch.ElapsedMilliseconds); }
            return;
        }

        // Диагностика: буферизуем ответ, чтобы дописать блок в JSON.
        var original = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try { await next(ctx); }
        finally { ctx.Response.Body = original; }

        var total = watch.ElapsedMilliseconds;
        var bytes = buffer.ToArray();
        if (ctx.Response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true && TryParseObject(bytes) is { } json)
        {
            json["diagnostics"] = Diagnostics(metrics, total);
            bytes = Encoding.UTF8.GetBytes(json.ToJsonString(GuideJson.Options));
            ctx.Response.ContentLength = bytes.Length;
        }
        SetHeaders(ctx, metrics, total);
        LogSummary(ctx, metrics, total);
        await original.WriteAsync(bytes);
    }

    static JsonObject Diagnostics(LlmCallMetrics metrics, long totalMs)
    {
        var d = metrics.ToJson(totalMs);
        // Служебные детали сервисов (проверки маршрута, технические предупреждения) — только здесь.
        if (RequestDiagnostics.Snapshot is { Count: > 0 } service) d["service"] = service.DeepClone();
        d["note"] = "llmMs — сумма длительностей вызовов модели (параллельные вызовы складываются), totalMs — время всего запроса на сервере.";
        return d;
    }

    static void SetHeaders(HttpContext ctx, LlmCallMetrics metrics, long totalMs)
    {
        var h = ctx.Response.Headers;
        h[CallsHeader] = metrics.CallCount.ToString();
        h[LlmMsHeader] = metrics.LlmMs.ToString();
        h[TotalMsHeader] = totalMs.ToString();
    }

    void LogSummary(HttpContext ctx, LlmCallMetrics metrics, long totalMs)
    {
        var calls = metrics.Calls;
        if (calls.Count == 0) return;
        // Только путь (без query), этапы, счётчики и время: ни промптов, ни координат, ни фото.
        var stages = string.Join(", ", calls.GroupBy(c => c.Stage).Select(g =>
            $"{g.Key}×{g.Count()} ({g.Sum(c => c.ElapsedMs)} ms, retries {g.Sum(c => c.Retries)}, fallbacks {g.Count(c => c.UsedFallback)}, failed {g.Count(c => c.Status != "ok")})"));
        log.LogInformation("LLM summary {Method} {Path} → {Status}: calls {Calls}, attempts {Attempts}, llm {LlmMs} ms, total {TotalMs} ms; {Stages}",
            ctx.Request.Method, ctx.Request.Path.Value, ctx.Response.StatusCode, calls.Count, calls.Sum(c => c.Attempts.Count), metrics.LlmMs, totalMs, stages);
    }

    static JsonObject? TryParseObject(byte[] bytes)
    {
        try { return JsonNode.Parse(bytes) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
