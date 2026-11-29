using System.Text.Json.Nodes;

namespace NovguGuide.Sdk.Llm;

/// <summary>
/// Функция (tool), которую может вызвать модель. Если задан <see cref="Handler"/>, SDK выполняет её сам
/// и возвращает результат модели; функции без обработчика — «финальные» (через них модель сдаёт ответ).
/// </summary>
public sealed class LlmFunction
{
    /// <summary>Имя функции (латиница, цифры, подчёркивание).</summary>
    public required string Name { get; init; }

    /// <summary>Описание для модели: когда и зачем вызывать.</summary>
    public required string Description { get; init; }

    /// <summary>JSON-схема аргументов (объект).</summary>
    public required JsonObject Parameters { get; init; }

    /// <summary>Выполнение функции: аргументы → текст результата для модели. null — финальная функция.</summary>
    public Func<JsonObject, CancellationToken, Task<string>>? Handler { get; init; }

    /// <summary>Описание функции в формате OpenAI <c>tools[]</c>.</summary>
    public JsonObject ToToolJson() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = Name,
            ["description"] = Description,
            ["parameters"] = Parameters.DeepClone(),
        },
    };
}

/// <summary>Вызов функции, запрошенный моделью.</summary>
/// <param name="Id">Идентификатор вызова (нужен, чтобы вернуть результат).</param>
/// <param name="Name">Имя функции.</param>
/// <param name="ArgumentsJson">Аргументы — строка JSON, как её прислала модель.</param>
public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>Ответ модели на один запрос chat completions.</summary>
public sealed class ChatResult
{
    /// <summary>Сообщение ассистента в нормализованном виде (можно сразу добавлять в историю).</summary>
    public required JsonObject Message { get; init; }

    /// <summary>Модель, которая фактически ответила (с учётом запасных).</summary>
    public required string Model { get; init; }

    /// <summary>Причина окончания (<c>stop</c>, <c>tool_calls</c>, <c>length</c>…).</summary>
    public string? FinishReason { get; init; }

    /// <summary>Токены запроса (<c>usage.prompt_tokens</c>), если провайдер их вернул.</summary>
    public int? PromptTokens { get; init; }

    /// <summary>Токены ответа (<c>usage.completion_tokens</c>), если провайдер их вернул.</summary>
    public int? CompletionTokens { get; init; }

    /// <summary>Текст ответа (может быть пустым при вызове функций).</summary>
    public string Content => Message["content"]?.GetValue<string>() ?? "";

    /// <summary>Запрошенные вызовы функций.</summary>
    public IReadOnlyList<LlmToolCall> ToolCalls =>
        (Message["tool_calls"] as JsonArray ?? []).Select(c => new LlmToolCall(
            c?["id"]?.GetValue<string>() ?? "",
            c?["function"]?["name"]?.GetValue<string>() ?? "",
            c?["function"]?["arguments"]?.ToString() ?? "{}")).ToList();
}

/// <summary>Структурированный ответ, прошедший проверку JSON-схемы.</summary>
/// <typeparam name="T">Тип результата.</typeparam>
public sealed class StructuredResult<T>
{
    /// <summary>Десериализованный результат.</summary>
    public required T Value { get; init; }

    /// <summary>Исходный JSON (уже валидный по схеме).</summary>
    public required JsonObject Json { get; init; }

    /// <summary>Модель, которая дала принятый ответ.</summary>
    public required string Model { get; init; }

    /// <summary>Сколько попыток понадобилось (1 — с первого раза).</summary>
    public int Attempts { get; init; }
}

/// <summary>Ошибка работы с LLM: HTTP-ошибка шлюза, невалидный ответ после всех повторов и т. п.</summary>
public sealed class LlmException(string message, int? statusCode = null, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>HTTP-код (если ошибка пришла от шлюза).</summary>
    public int? StatusCode { get; } = statusCode;
}

/// <summary>Одна HTTP-попытка к модели (для метрик): без текстов промпта и ответа.</summary>
/// <param name="Model">Модель этой попытки.</param>
/// <param name="ModelIndex">0 — основная модель, больше 0 — запасная.</param>
/// <param name="Attempt">Номер попытки в рамках одного запроса (1, 2, 3…; смена модели попыткой не считается).</param>
/// <param name="Status"><c>ok</c>, <c>timeout</c>, <c>429</c>, <c>5xx</c>, <c>http_NNN</c> или <c>error</c>.</param>
/// <param name="HttpStatus">HTTP-код (504 — и для собственного таймаута клиента).</param>
/// <param name="ElapsedMs">Длительность попытки.</param>
/// <param name="PromptTokens">Токены запроса, если провайдер их вернул (<c>usage.prompt_tokens</c>).</param>
/// <param name="CompletionTokens">Токены ответа, если провайдер их вернул (<c>usage.completion_tokens</c>).</param>
public sealed record LlmAttemptInfo(string Model, int ModelIndex, int Attempt, string Status, int HttpStatus, long ElapsedMs,
    int? PromptTokens, int? CompletionTokens);
