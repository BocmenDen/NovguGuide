using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Sdk.Llm;

/// <summary>
/// Клиент OpenAI-совместимого API (<c>POST {BaseUrl}/chat/completions</c>), рассчитанный на бесплатные
/// и нестабильные маршруты:
/// <list type="bullet">
///   <item>структурированный ответ через принудительный вызов функции + проверка JSON-схемы + повтор с перечнем ошибок;</item>
///   <item>цикл вызова функций: модель просит функцию → SDK выполняет → результат возвращается модели;</item>
///   <item>таймаут на запрос, повторы 429/502/503 с учётом <c>retry_after</c>, переход на запасные модели;</item>
///   <item>ограничение одновременных запросов (по умолчанию 1).</item>
/// </list>
/// Экземпляр потокобезопасен; держите один на приложение.
/// </summary>
public sealed partial class LlmClient
{
    private readonly HttpClient _http;
    private readonly LlmOptions _options;
    private readonly SemaphoreSlim _gate;
    private int _stickyModelIndex; // «больные» модели (503 routes_exhausted) пропускаются до пересоздания клиента

    /// <summary>Создать клиент.</summary>
    /// <param name="http">Общий <see cref="HttpClient"/> (его собственный Timeout должен быть не меньше <see cref="LlmOptions.RequestTimeout"/>).</param>
    /// <param name="options">Адрес, ключ, модели и политика повторов.</param>
    public LlmClient(HttpClient http, LlmOptions options)
    {
        _http = http;
        _options = options;
        _gate = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentRequests));
    }

    /// <summary>Журнал: переключения моделей, повторы, ошибки схемы.</summary>
    public event Action<string>? Log;

    /// <summary>Каждая HTTP-попытка (для метрик). Вызывается синхронно в потоке вызывающего (AsyncLocal доступен).</summary>
    public event Action<LlmAttemptInfo>? Attempt;

    /// <summary>Ответ модели получен, но не прошёл разбор или проверку схемы (будет исправление или ошибка).</summary>
    public event Action? ResponseRejected;

    /// <summary>Модель, с которой начнётся следующий запрос.</summary>
    public string CurrentModel => _options.AllModels[Math.Min(_stickyModelIndex, _options.AllModels.Count - 1)];

    // ------------------------------------------------------------------ 1. Один запрос

    /// <summary>
    /// Один запрос chat completions с повторами и запасными моделями.
    /// </summary>
    /// <param name="messages">История сообщений (<c>role</c>/<c>content</c>/<c>tool_calls</c>/<c>tool_call_id</c>).</param>
    /// <param name="functions">Доступные функции (может быть null).</param>
    /// <param name="forceFunction">Имя функции, которую модель обязана вызвать (<c>tool_choice</c>); null — на усмотрение модели.</param>
    /// <param name="temperature">Температура.</param>
    /// <param name="ct">Отмена.</param>
    /// <exception cref="LlmException">Все модели и попытки исчерпаны или шлюз вернул неустранимую ошибку.</exception>
    public async Task<ChatResult> CompleteAsync(IEnumerable<JsonObject> messages, IReadOnlyList<LlmFunction>? functions = null,
        string? forceFunction = null, double temperature = 0.2, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await CompleteCoreAsync(messages, functions, forceFunction, temperature, null, ct); }
        finally { _gate.Release(); }
    }

    private async Task<ChatResult> CompleteJsonAsync(IEnumerable<JsonObject> messages, JsonObject responseFormat, double temperature, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await CompleteCoreAsync(messages, null, null, temperature, responseFormat, ct); }
        finally { _gate.Release(); }
    }

    private async Task<ChatResult> CompleteCoreAsync(IEnumerable<JsonObject> messages, IReadOnlyList<LlmFunction>? functions,
        string? forceFunction, double temperature, JsonObject? responseFormat, CancellationToken ct)
    {
        var models = _options.AllModels;
        if (models.Count == 0 || string.IsNullOrWhiteSpace(models[0])) throw new LlmException("Не задана модель (LlmOptions.Model).");
        int idx = Math.Min(_stickyModelIndex, models.Count - 1);

        var body = new JsonObject
        {
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)m.DeepClone()).ToArray()),
            ["temperature"] = temperature,
            ["max_tokens"] = _options.MaxTokens,
        };
        if (responseFormat is not null) body["response_format"] = responseFormat.DeepClone();
        if (functions is { Count: > 0 })
        {
            body["tools"] = new JsonArray(functions.Select(f => (JsonNode)f.ToToolJson()).ToArray());
            body["tool_choice"] = forceFunction is null
                ? "auto"
                : new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = forceFunction } };
        }

        var url = _options.BaseUrl.TrimEnd('/') + "/chat/completions";
        for (int attempt = 1; ; attempt++)
        {
            var model = models[idx];
            SetModel(body, model);

            int code;
            string text;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(_options.RequestTimeout);
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (_options.ApiKey.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
                    req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                    using var resp = await _http.SendAsync(req, timeout.Token);
                    text = await resp.Content.ReadAsStringAsync(timeout.Token);
                    code = (int)resp.StatusCode;
                    if (resp.IsSuccessStatusCode)
                    {
                        ChatResult parsed;
                        try { parsed = Parse(text, model); }
                        catch (Exception) { Report(model, idx, attempt, "error", code, watch.ElapsedMilliseconds, null); throw; }
                        Report(model, idx, attempt, "ok", code, watch.ElapsedMilliseconds, parsed);
                        return parsed;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Report(model, idx, attempt, "cancelled", 499, watch.ElapsedMilliseconds, null);
                    throw;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    code = 504; // наш собственный таймаут — ведём себя как при 502 от шлюза
                    text = "client timeout";
                }
            }

            Report(model, idx, attempt, code switch { 429 => "429", 504 => "timeout", >= 500 => "5xx", _ => "http_" + code }, code, watch.ElapsedMilliseconds, null);
            bool routeSick = code == 503 && text.Contains("routes_exhausted", StringComparison.Ordinal);
            bool timedOut = code is 502 or 504;

            // Таймаут — запасная модель только для этого запроса; «больной» маршрут — пропускаем модель и дальше.
            if ((routeSick || timedOut) && idx < models.Count - 1)
            {
                idx++;
                if (routeSick) _stickyModelIndex = Math.Max(_stickyModelIndex, idx);
                Log?.Invoke(timedOut
                    ? $"{model}: нет ответа вовремя — этот запрос выполнит {models[idx]}"
                    : $"{model}: маршрут недоступен на шлюзе — переключаюсь на {models[idx]}");
                attempt--; // смена модели не считается попыткой
                continue;
            }

            if (code is 429 or 502 or 503 or 504 && attempt < _options.MaxAttempts)
            {
                var wait = RetryAfter(text) ?? TimeSpan.FromSeconds(5 * attempt);
                if (wait < _options.MinRetryDelay) wait = _options.MinRetryDelay;
                if (wait > _options.MaxRetryDelay) wait = _options.MaxRetryDelay;
                Log?.Invoke($"{model}: HTTP {code}, повтор через {wait.TotalSeconds:F0} с ({attempt + 1}/{_options.MaxAttempts})");
                await Task.Delay(wait, ct);
                continue;
            }

            throw new LlmException($"LLM HTTP {code}: {(text.Length > 400 ? text[..400] + "…" : text)}", code);
        }
    }

    private void Report(string model, int idx, int attempt, string status, int code, long ms, ChatResult? result) =>
        Attempt?.Invoke(new LlmAttemptInfo(model, idx, attempt, status, code, ms, result?.PromptTokens, result?.CompletionTokens));

    private void SetModel(JsonObject body, string model)
    {
        body["model"] = model;
        body.Remove("reasoning_effort");
        foreach (var (pattern, effort) in _options.ReasoningEffortByModel)
            if (model.Contains(pattern, StringComparison.OrdinalIgnoreCase)) { body["reasoning_effort"] = effort; break; }
    }

    private static ChatResult Parse(string text, string model)
    {
        var root = JsonNode.Parse(text);
        var choice = root?["choices"]?[0];
        var msg = choice?["message"]?.AsObject().DeepClone().AsObject()
                  ?? throw new LlmException("Ответ без choices[0].message: " + (text.Length > 300 ? text[..300] : text));
        // Нормализация для повторной отправки в истории: часть маршрутов не принимает content=null
        // и служебные поля (reasoning и т. п.).
        msg["role"] ??= "assistant";
        msg["content"] ??= "";
        foreach (var extra in msg.Select(p => p.Key).Where(k => k is not ("role" or "content" or "tool_calls")).ToList())
            msg.Remove(extra);
        var usage = root?["usage"];
        return new ChatResult
        {
            Message = msg, Model = root?["model"]?.GetValue<string>() ?? model, FinishReason = choice?["finish_reason"]?.GetValue<string>(),
            PromptTokens = usage?["prompt_tokens"]?.GetValue<int>(), CompletionTokens = usage?["completion_tokens"]?.GetValue<int>(),
        };
    }

    private static TimeSpan? RetryAfter(string body)
    {
        try
        {
            var s = JsonNode.Parse(body)?["error"]?["retry_after"]?.GetValue<double>();
            return s is > 0 ? TimeSpan.FromSeconds(s.Value) : null;
        }
        catch (Exception) { return null; }
    }

    // ------------------------------------------------------------------ 2. Структурированный ответ

    /// <summary>
    /// Получить ответ строго по JSON-схеме. Модель обязана вызвать функцию <paramref name="functionName"/>
    /// (<c>tool_choice</c>), аргументы проверяются <see cref="JsonSchemaValidator"/>; при ошибке разбора или схемы
    /// запрос повторяется с перечнем ошибок и предыдущим ответом.
    /// </summary>
    /// <param name="system">Системный промпт (роль и правила).</param>
    /// <param name="user">Данные для задачи.</param>
    /// <param name="functionName">Имя функции-ответа, например <c>submit_card</c>.</param>
    /// <param name="description">Описание функции для модели.</param>
    /// <param name="schema">JSON-схема ответа (объект).</param>
    /// <param name="temperature">Температура.</param>
    /// <param name="maxAttempts">Сколько всего попыток получить валидный ответ.</param>
    /// <param name="ct">Отмена.</param>
    /// <exception cref="LlmException">Валидный ответ так и не получен.</exception>
    public async Task<StructuredResult<JsonObject>> GetStructuredAsync(string system, string user, string functionName,
        string description, JsonObject schema, double temperature = 0.2, int maxAttempts = 3, CancellationToken ct = default)
    {
        var fn = new LlmFunction { Name = functionName, Description = description, Parameters = schema };
        string feedback = "";
        IReadOnlyList<string> lastErrors = [];
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var messages = new[]
            {
                Msg("system", system),
                Msg("user", user + feedback),
            };
            // json_schema: ответ ограничен схемой на стороне сервера (Ollama, vLLM); tools — вызов функции.
            var result = _options.StructuredOutput == StructuredOutputMode.JsonSchema
                ? await CompleteJsonAsync(messages, new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = functionName, ["schema"] = GrammarSchema(schema), ["strict"] = true },
                }, temperature, ct)
                : await CompleteAsync(messages, [fn], functionName, temperature, ct);
            var raw = result.ToolCalls.FirstOrDefault(c => c.Name == functionName)?.ArgumentsJson ?? result.Content;

            var (json, errors) = ParseAndValidate(raw, schema);
            if (json is not null && errors.Count == 0)
                return new StructuredResult<JsonObject> { Value = json, Json = json, Model = result.Model, Attempts = attempt };

            lastErrors = errors;
            ResponseRejected?.Invoke();
            Log?.Invoke($"{functionName}: ответ не прошёл проверку ({string.Join("; ", errors.Take(3))}), попытка {attempt}/{maxAttempts}");
            if (result.FinishReason == "length") Log?.Invoke("Подсказка: ответ обрезан по max_tokens — увеличьте LlmOptions.MaxTokens.");
            feedback = "\n\nТВОЙ ПРЕДЫДУЩИЙ ОТВЕТ НЕ ПРОШЁЛ ПРОВЕРКУ СХЕМЫ:\n- " + string.Join("\n- ", errors.Take(10)) +
                       (json is null ? "" : "\nПредыдущий ответ:\n" + json.ToJsonString()) +
                       $"\nИсправь и снова вызови {functionName}.";
        }
        throw new LlmException($"Модель не вернула валидный {functionName}: {string.Join("; ", lastErrors.Take(5))}");
    }

    /// <summary>
    /// Схема для ограничения вывода на стороне сервера (грамматика llama.cpp в Ollama): без длин, шаблонов и лимитов
    /// числа элементов — большие повторы вроде <c>{10,3000}</c> грамматика не собирает («failed to parse grammar»).
    /// Полная схема по-прежнему проверяется на клиенте.
    /// </summary>
    public static JsonObject GrammarSchema(JsonObject schema)
    {
        var copy = schema.DeepClone().AsObject();
        Strip(copy);
        return copy;

        static void Strip(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var k in new[] { "minLength", "maxLength", "pattern", "format", "minItems", "maxItems" }) o.Remove(k);
                    foreach (var kv in o.ToList()) Strip(kv.Value);
                    break;
                case JsonArray a:
                    foreach (var x in a) Strip(x);
                    break;
            }
        }
    }

    /// <summary>То же, что <see cref="GetStructuredAsync(string,string,string,string,JsonObject,double,int,CancellationToken)"/>, с десериализацией в <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">Тип результата (имена свойств — через <c>[JsonPropertyName]</c>).</typeparam>
    public async Task<StructuredResult<T>> GetStructuredAsync<T>(string system, string user, string functionName,
        string description, JsonObject schema, double temperature = 0.2, int maxAttempts = 3, CancellationToken ct = default)
    {
        var r = await GetStructuredAsync(system, user, functionName, description, schema, temperature, maxAttempts, ct);
        var value = r.Json.Deserialize<T>() ?? throw new LlmException($"{functionName}: не удалось преобразовать в {typeof(T).Name}");
        return new StructuredResult<T> { Value = value, Json = r.Json, Model = r.Model, Attempts = r.Attempts };
    }

    // ------------------------------------------------------------------ 3. Цикл вызова функций (агент)

    /// <summary>
    /// Цикл вызова функций: модель сама решает, какие функции (поиск, чтение страниц…) вызвать.
    /// SDK выполняет каждый вызов через <see cref="LlmFunction.Handler"/> и возвращает результат сообщением
    /// <c>role=tool</c>. Цикл заканчивается, когда модель вызывает <paramref name="final"/> с аргументами,
    /// прошедшими проверку схемы. На последнем шаге вызов <paramref name="final"/> становится обязательным.
    /// </summary>
    /// <param name="system">Системный промпт.</param>
    /// <param name="user">Задача.</param>
    /// <param name="tools">Рабочие функции (с обработчиками).</param>
    /// <param name="final">Финальная функция без обработчика: её аргументы — результат.</param>
    /// <param name="maxSteps">Максимум запросов к модели.</param>
    /// <param name="temperature">Температура.</param>
    /// <param name="ct">Отмена.</param>
    /// <exception cref="LlmException">Шаги кончились, а валидного финального ответа нет.</exception>
    public async Task<StructuredResult<JsonObject>> RunToolsAsync(string system, string user, IReadOnlyList<LlmFunction> tools,
        LlmFunction final, int maxSteps = 8, double temperature = 0.2, CancellationToken ct = default)
    {
        var all = tools.Append(final).ToList();
        var history = new List<JsonObject> { Msg("system", system), Msg("user", user) };

        for (int step = 1; step <= maxSteps; step++)
        {
            bool last = step == maxSteps;
            var result = await CompleteAsync(history, all, last ? final.Name : null, temperature, ct);
            history.Add(result.Message);

            if (result.ToolCalls.Count == 0)
            {
                // Модель ответила текстом: возможно, там JSON финального ответа.
                var (json, errors) = ParseAndValidate(result.Content, final.Parameters);
                if (json is not null && errors.Count == 0)
                    return new StructuredResult<JsonObject> { Value = json, Json = json, Model = result.Model, Attempts = step };
                history.Add(Msg("user", $"Продолжай исследование функциями или вызови {final.Name} с итоговым ответом."));
                continue;
            }

            foreach (var call in result.ToolCalls)
            {
                string toolResult;
                if (call.Name == final.Name)
                {
                    var (json, errors) = ParseAndValidate(call.ArgumentsJson, final.Parameters);
                    if (json is not null && errors.Count == 0)
                        return new StructuredResult<JsonObject> { Value = json, Json = json, Model = result.Model, Attempts = step };
                    toolResult = "Ответ не прошёл проверку схемы: " + string.Join("; ", errors.Take(10)) + $". Исправь и вызови {final.Name} снова.";
                    Log?.Invoke($"{final.Name}: {string.Join("; ", errors.Take(3))}");
                }
                else if (tools.FirstOrDefault(t => t.Name == call.Name) is { Handler: { } handler })
                {
                    Log?.Invoke($"шаг {step}: {call.Name}({Short(call.ArgumentsJson)})");
                    try
                    {
                        var args = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson)!.AsObject();
                        toolResult = await handler(args, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        toolResult = $"Ошибка функции {call.Name}: {ex.Message}"; // модель увидит ошибку и сможет обойти её
                    }
                }
                else toolResult = $"Неизвестная функция {call.Name}.";

                history.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = toolResult });
            }
        }
        throw new LlmException($"За {maxSteps} шагов модель не вернула валидный {final.Name}.");
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Сообщение чата.</summary>
    /// <param name="role"><c>system</c>, <c>user</c> или <c>assistant</c>.</param>
    /// <param name="content">Текст.</param>
    public static JsonObject Msg(string role, string content) => new() { ["role"] = role, ["content"] = content };

    private static (JsonObject? Json, IReadOnlyList<string> Errors) ParseAndValidate(string raw, JsonObject schema)
    {
        var m = JsonBlockRe().Match(raw ?? "");
        if (!m.Success) return (null, ["ответ не содержит JSON-объекта"]);
        JsonObject json;
        try { json = JsonNode.Parse(m.Value)!.AsObject(); }
        catch (Exception ex) { return (null, ["JSON не разбирается: " + ex.Message]); }
        return (json, JsonSchemaValidator.Validate(json, schema));
    }

    private static string Short(string s) => s.Length > 80 ? s[..80] + "…" : s;

    [GeneratedRegex(@"\{[\s\S]*\}")]
    private static partial Regex JsonBlockRe();
}
