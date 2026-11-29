using System.Diagnostics;
using System.Text.Json;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Server;

/// <summary>Problem Details (RFC 9457) с расширениями code и traceId. Без stack trace и секретов.</summary>
public static class Problems
{
    public static Task WriteAsync(HttpContext ctx, int status, string code, string detail, IDictionary<string, string[]>? errors)
    {
        if (ctx.Response.HasStarted) return Task.CompletedTask;
        ctx.Response.Clear();
        if (V1.V1Endpoints.IsV1(ctx))
        {
            // стандарт v1: { code, message, traceId }
            var (st, c) = V1.V1Endpoints.Code(status, code);
            ctx.Response.StatusCode = st;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            return ctx.Response.WriteAsync(JsonSerializer.Serialize(new V1.ErrorV1 { Code = c, Message = V1.V1Lang.IsEn ? V1.EnglishPass.Error(c, detail) : detail, TraceId = Activity.Current?.Id ?? ctx.TraceIdentifier }, GuideJson.Options));
        }
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json; charset=utf-8";
        var body = new Dictionary<string, object?>
        {
            ["type"] = $"https://novguguide.invalid/problems/{code}",
            ["title"] = Title(status),
            ["status"] = status,
            ["detail"] = detail,
            ["code"] = code,
            ["traceId"] = Activity.Current?.Id ?? ctx.TraceIdentifier,
        };
        if (errors is { Count: > 0 }) body["errors"] = errors;
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(body, GuideJson.Options));
    }

    static string Title(int status) => status switch
    {
        400 => "Некорректный запрос",
        413 => "Слишком большой запрос",
        415 => "Неподдерживаемый формат",
        422 => "Запрос не может быть обработан",
        429 => "Слишком много запросов",
        502 => "Ошибка внешнего сервиса",
        503 => "Сервис недоступен",
        504 => "Превышено время ожидания",
        _ => "Ошибка",
    };
}

/// <summary>
/// Переводит исключения в Problem Details и ограничивает время запроса (504). Отмена клиентом — без ответа.
/// В лог пишутся только код ошибки, провайдер и тип исключения — без тела запроса, фото и координат.
/// </summary>
public sealed class ErrorAndTimeoutMiddleware(RequestDelegate next, GuideOptions options, ILogger<ErrorAndTimeoutMiddleware> log)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        V1.V1Lang.Begin();
        V1.V1Lang.Set(ctx.Request.Query["lang"].FirstOrDefault());
        var clientAborted = ctx.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(clientAborted);
        // у рассказа свой потолок (несколько вызовов модели); остальным — общий
        var seconds = ctx.GetEndpoint()?.Metadata.GetMetadata<V1.LongRequest>()?.Seconds ?? options.Limits.RequestTimeoutSeconds;
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, seconds)));
        ctx.RequestAborted = timeout.Token;
        try
        {
            await next(ctx);
        }
        catch (OperationCanceledException) when (clientAborted.IsCancellationRequested)
        {
            log.LogInformation("Request cancelled by client");
            if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 499;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            log.LogWarning("Request timeout after {Seconds} s", seconds);
            await Problems.WriteAsync(ctx, 504, "request_timeout", $"Запрос не уложился в {seconds} с.", null);
        }
        catch (ProviderException ex)
        {
            log.LogWarning("Provider error {Code} from {Provider} ({Inner})", ex.Code, ex.Provider, ex.InnerException?.GetType().Name ?? "-");
            await Problems.WriteAsync(ctx, ex.Status, ex.Code, ex.Message, null);
        }
        catch (GuideException ex)
        {
            log.LogInformation("Rejected request {Code}", ex.Code);
            await Problems.WriteAsync(ctx, ex.Status, ex.Code, ex.Message, ex.Errors);
        }
        catch (BadHttpRequestException ex)
        {
            var (code, detail) = ex.StatusCode switch
            {
                413 => ("payload_too_large", "Тело запроса больше допустимого."),
                415 => ("unsupported_media_type", "Неподдерживаемый Content-Type."),
                _ => ("validation_failed", "Тело запроса не является корректным JSON нужной структуры" + JsonPath(ex) + "."),
            };
            log.LogInformation("Bad request {Code}", code);
            await Problems.WriteAsync(ctx, ex.StatusCode is 413 or 415 ? ex.StatusCode : 400, code, detail, null);
        }
        catch (InvalidDataException)
        {
            // Превышен лимит multipart.
            await Problems.WriteAsync(ctx, 413, "photo_too_large", $"Фото больше {options.Limits.MaxPhotoBytes / 1024 / 1024} МБ.", null);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Unhandled error");
            await Problems.WriteAsync(ctx, 500, "internal_error", "Внутренняя ошибка сервера.", null);
        }
    }

    /// <summary>Путь в JSON, где ошибка (без значений).</summary>
    static string JsonPath(Exception ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
            if (e is JsonException { Path: { Length: > 0 } p }) return $" (поле {p})";
        return "";
    }
}

public static class Health
{
    /// <summary>Проверка конфигурации без сетевых и платных вызовов.</summary>
    public static IResult Ready(GuideOptions o, ProviderSet p)
    {
        var checks = new List<object>();
        bool ready = true;
        void Add(string name, string status, string detail)
        {
            checks.Add(new { name, status, detail });
            if (status == "missing") ready = false;
        }
        if (o.Mode == GuideMode.Mock)
        {
            Add("mode", "ok", "Mock: демонстрационные данные, ответы помечены DEMO.");
        }
        else
        {
            Add("llm", o.Llm.IsConfigured ? (string.IsNullOrWhiteSpace(o.Llm.ApiKey) ? "warning" : "ok") : "missing",
                o.Llm.IsConfigured ? "Модель настроена" + (string.IsNullOrWhiteSpace(o.Llm.ApiKey) ? " (ключ пуст)." : ".") : "Нужны Guide:Llm:BaseUrl и Guide:Llm:Model.");
            var visualFree = p.Visual.Count(v => !v.IsPaid);
            var visualPaid = p.Visual.Count(v => v.IsPaid);
            Add("visualSearch", visualFree > 0 || (visualPaid > 0 && o.Yandex.AllowPaidRequests) ? "ok" : "warning",
                visualPaid > 0 && !o.Yandex.AllowPaidRequests ? "Yandex настроен, но платные вызовы запрещены (Guide:Yandex:AllowPaidRequests=false)."
                : p.Visual.Count == 0 ? "Нет провайдера распознавания: /objects/recognize вернёт 503." : $"Провайдеров: {p.Visual.Count}.");
            Add("catalog", "ok", $"{p.Catalog.Name} (бесплатный, без проверки сети).");
            Add("sources", p.Sources.Count > 0 ? "ok" : "warning", string.Join(", ", p.Sources.Select(s => s.Name + (s.IsPaid ? " (платный)" : ""))));
            Add("routing", p.Routing is not null ? "ok" : "warning", p.Routing?.Name ?? (o.Routing.AllowApproximateFallback ? "нет — маршруты approximate" : "нет — маршруты unavailable"));
            Add("images", p.Images.Count > 0 ? "ok" : "warning", string.Join(", ", p.Images.Select(i => i.Name)));
            Add("reconstruction", "info", p.Reconstruction?.Name ?? "не подключён");
        }
        var body = new { status = ready ? "ready" : "notReady", mode = o.Mode.ToString().ToLowerInvariant(), checks };
        return Results.Json(body, statusCode: ready ? 200 : 503);
    }
}
