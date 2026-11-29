using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Providers;
using NovguGuide.Sdk;
using NovguGuide.Sdk.Llm;

namespace NovguGuide.Guide.Llm;

/// <summary>
/// Точка входа сервисов к модели: вызывает бэкенд и ещё раз проверяет ответ по схеме роли (чтобы mock не мог
/// «пропустить» ответ, который реальный адаптер отверг бы). Смысловые проверки (известные ID, ссылки) — в сервисах.
/// </summary>
/// <para>
/// Параллелизм — параметр, а не архитектура: этапы запускают вызовы через <c>Task.WhenAll</c>, а здесь их ограничивают
/// общий семафор сервера (<c>Llm:MaxParallelCalls</c>) и семафор текущего запроса (<c>Llm:MaxParallelPerRequest</c>,
/// задаётся <see cref="BeginRequest"/>). При значении 1 всё выполняется последовательно без изменения кода.
/// </para>
public sealed class GuideLlm(ILlmBackend backend, GuideOptions options, ILogger<GuideLlm> log)
{
    readonly SemaphoreSlim _global = new(Math.Max(1, options.Llm.MaxParallelCalls));
    static readonly AsyncLocal<SemaphoreSlim?> RequestGate = new();

    public string BackendName => backend.Name;

    /// <summary>Начать область одного запроса (лимит вызовов модели на запрос). Вложенные области не создают новый лимит.</summary>
    public IDisposable BeginRequest()
    {
        if (RequestGate.Value is not null) return Scope.Empty;
        var gate = new SemaphoreSlim(Math.Max(1, options.Llm.MaxParallelPerRequest));
        RequestGate.Value = gate;
        return new Scope(() => { RequestGate.Value = null; gate.Dispose(); });
    }

    sealed class Scope(Action? onDispose) : IDisposable
    {
        public static readonly Scope Empty = new(null);
        public void Dispose() => onDispose?.Invoke();
    }

    public async Task<JsonObject> RunAsync(LlmTask task, CancellationToken ct)
    {
        var request = RequestGate.Value;
        if (request is not null) await request.WaitAsync(ct);
        try
        {
            await _global.WaitAsync(ct);
            try { return await RunCoreAsync(task, ct); }
            finally { _global.Release(); }
        }
        finally { request?.Release(); }
    }

    async Task<JsonObject> RunCoreAsync(LlmTask task, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var call = LlmCallMetrics.StartCall(task.Role, StageOf(task));
        string status = "ok";
        try
        {
            var json = await backend.CompleteAsync(task, ct);
            var errors = JsonSchemaValidator.Validate(json, task.Schema);
            if (errors.Count > 0)
                throw ProviderException.BadResponse("llm", $"Ответ модели для роли {task.Role} не соответствует схеме: {string.Join("; ", errors.Take(3))}");
            return json;
        }
        catch (Exception ex)
        {
            status = StatusOf(ex, ct);
            throw;
        }
        finally
        {
            if (call is not null)
            {
                call.ElapsedMs = started.ElapsedMilliseconds;
                call.Status = status;
                // Бэкенд без HTTP-попыток (mock) — одна попытка с именем бэкенда.
                if (call.Attempts.Count == 0)
                    call.AddAttempt(new Sdk.Llm.LlmAttemptInfo(backend.Name, 0, 1, status, status == "ok" ? 200 : 0, started.ElapsedMilliseconds, null, null));
            }
            // В лог — роль, этап, модель, попытки, статус и длительность: без промпта и данных пользователя.
            log.LogInformation("LLM {Role}/{Stage} via {Backend} model {Model}: {Status}, attempts {Attempts}, fallback {Fallback}, {Ms} ms",
                task.Role, StageOf(task), backend.Name, call?.Model, status, call?.Attempts.Count, call?.UsedFallback, started.ElapsedMilliseconds);
        }
    }

    /// <summary>Этап конвейера по роли (переписывание блока — отдельный этап).</summary>
    public static string StageOf(LlmTask task) => task.Role switch
    {
        LlmRole.ResearchExtractor => "extract",
        LlmRole.FactConsolidator => "merge",
        LlmRole.CardOutliner => "outline",
        LlmRole.PersonalizedNarrator => task.Payload["revision"] is null ? "write" : "rewrite",
        LlmRole.FactVerifier => "verify",
        LlmRole.TimelineCurator => "timeline",
        LlmRole.RouteRanker => "route",
        LlmRole.RecognitionResolver => "recognize",
        LlmRole.QuizAuthor => "quiz",
        LlmRole.TextJudge => "judge",
        _ => task.Role.ToString(),
    };

    static string StatusOf(Exception ex, CancellationToken ct) => ex switch
    {
        OperationCanceledException when ct.IsCancellationRequested => "cancelled",
        ProviderException { Code: "provider_timeout" } => "timeout",
        ProviderException { Code: "provider_rate_limited" } => "429",
        ProviderException { Code: "provider_unavailable" } => "5xx",
        ProviderException { Code: "provider_bad_response" } => "invalid_json",
        ProviderException { Code: "provider_not_configured" } => "not_configured",
        _ => "error",
    };
}

/// <summary>
/// Реальный адаптер OpenAI-compatible API (шлюз orbit-llm, Yandex AI Studio и т. п.) поверх <see cref="LlmClient"/> из
/// NovguGuide.Sdk: принудительный вызов функции-ответа, проверка схемы, не более одного исправления невалидного JSON,
/// ограниченные повторы временных ошибок, запасные модели, таймаут на роль, общий лимит параллелизма.
/// </summary>
public sealed class OpenAiCompatibleBackend : ILlmBackend, IDisposable
{
    private readonly HttpClient _http;
    private readonly LlmSettings _settings;
    private readonly ConcurrentDictionary<LlmRole, LlmClient> _clients = new();
    private readonly ILogger? _log;
    /// <param name="log">Сообщения адаптера: повторы, смена модели, ошибки схемы. Без промптов и данных пользователя.</param>
    public OpenAiCompatibleBackend(HttpClient http, LlmSettings settings, ILogger? log = null)
    {
        _http = http;
        _settings = settings;
        _log = log;
    }

    public string Name => "openai-compatible";

    private LlmClient ClientFor(LlmRole role) => _clients.GetOrAdd(role, r =>
    {
        var rs = _settings.For(r);
        var client = new LlmClient(_http, new LlmOptions
        {
            BaseUrl = _settings.BaseUrl,
            ApiKey = _settings.ApiKey,
            Model = string.IsNullOrWhiteSpace(rs.Model) ? _settings.Model : rs.Model!,
            // Запасные модели роли; не заданы — общие.
            FallbackModels = [.. rs.FallbackModels ?? _settings.FallbackModels],
            MaxTokens = rs.MaxOutputTokens,
            RequestTimeout = TimeSpan.FromSeconds(rs.TimeoutSeconds),
            MaxAttempts = Math.Max(1, _settings.MaxTransientAttempts),
            MaxRetryDelay = TimeSpan.FromSeconds(_settings.MaxRetryDelaySeconds),
            StructuredOutput = _settings.StructuredOutput,
            MinRetryDelay = TimeSpan.FromSeconds(Math.Min(_settings.MinRetryDelaySeconds, _settings.MaxRetryDelaySeconds)),
            // Ограничение параллелизма — в GuideLlm (общий семафор); клиент не добавляет своего, более узкого.
            MaxConcurrentRequests = Math.Max(1, _settings.MaxParallelCalls),
        });
        // Метрики: события приходят синхронно в async-потоке вызова — попадают в запись текущего запроса.
        client.Attempt += LlmCallMetrics.Attempt;
        client.ResponseRejected += LlmCallMetrics.Rejected;
        if (_log is not null) client.Log += m => _log.LogWarning("LLM {Role}: {Message}", r, Clip(m));
        return client;
    });

    public async Task<JsonObject> CompleteAsync(LlmTask task, CancellationToken ct)
    {
        if (!_settings.IsConfigured) throw ProviderException.NotConfigured("llm", "LLM не настроена (Guide:Llm:BaseUrl, Model).");
        var role = _settings.For(task.Role);
        try
        {
            var r = await ClientFor(task.Role).GetStructuredAsync(task.System, task.User, task.FunctionName,
                "Вернуть результат роли " + task.Role, task.Schema, role.Temperature, maxAttempts: 2, ct);
            return r.Json;
        }
        catch (LlmException ex)
        {
            // Текст ответа шлюза/модели (обрезан) — для разбора сбоев; промпт сюда не попадает.
            _log?.LogWarning("LLM {Role} failed: {Message}", task.Role, Clip(ex.Message));
            throw ex.StatusCode switch
            {
                429 => ProviderException.RateLimited("llm", "LLM ограничила частоту запросов (HTTP 429).", ex),
                504 => ProviderException.Timeout("llm", "LLM не ответила вовремя.", ex),
                502 or 503 => ProviderException.Unavailable("llm", $"LLM временно недоступна (HTTP {ex.StatusCode}).", ex),
                int code => ProviderException.Unavailable("llm", $"LLM отклонила запрос (HTTP {code}).", ex),
                null => ProviderException.BadResponse("llm", "LLM не вернула валидный JSON по схеме роли " + task.Role + ".", ex),
            };
        }
        catch (HttpRequestException ex)
        {
            throw ProviderException.Unavailable("llm", "Нет связи с LLM.", ex);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw ProviderException.BadResponse("llm", "LLM вернула ответ не в формате OpenAI-compatible JSON.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw ProviderException.Timeout("llm", "LLM не ответила вовремя.", ex);
        }
    }

    static string Clip(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public void Dispose() { }
}
