using System.Text.Json;
using System.Text.Json.Serialization;

namespace NovguGuide.Sdk;

/// <summary>Настройки Yandex Search API: API-ключ сервисного аккаунта и каталог (folderId).</summary>
public sealed class YandexSearchOptions
{
    /// <summary>API-ключ сервисного аккаунта Yandex Cloud (передаётся заголовком <c>Authorization: Api-Key …</c>).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Идентификатор каталога Yandex Cloud, от имени которого выполняется поиск.</summary>
    public string FolderId { get; set; } = "";

    /// <summary>Базовый адрес Search API v2.</summary>
    public string BaseUrl { get; set; } = "https://searchapi.api.cloud.yandex.net/v2";

    /// <summary>Таймаут одного HTTP-запроса.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

public enum StructuredOutputMode { Tools, JsonSchema }

/// <summary>Настройки клиента OpenAI-совместимого LLM API (например, шлюза orbit-llm).</summary>
public sealed class LlmOptions
{
    /// <summary>Базовый адрес API, к нему добавляется <c>/chat/completions</c>. Пример: <c>https://host/api/v1</c>.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Ключ доступа (заголовок <c>Authorization: Bearer …</c>).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Основная модель (должна поддерживать вызов функций).</summary>
    public string Model { get; set; } = "";

    /// <summary>Запасные модели по порядку: используются при таймауте или недоступности основной.</summary>
    public List<string> FallbackModels { get; set; } = [];

    /// <summary>Лимит длины ответа. Задавайте явно: у части бесплатных маршрутов по умолчанию всего 256 токенов.</summary>
    public int MaxTokens { get; set; } = 6000;

    /// <summary>Таймаут одного HTTP-запроса к модели (после него — следующая модель из списка).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Сколько раз повторять запрос при 429/502/503 (с учётом <c>retry_after</c>).</summary>
    public int MaxAttempts { get; set; } = 6;

    /// <summary>
    /// Как просить структурированный ответ: <see cref="StructuredOutputMode.Tools"/> — вызов функции (по умолчанию),
    /// <see cref="StructuredOutputMode.JsonSchema"/> — <c>response_format: json_schema</c> (сервер ограничивает вывод схемой;
    /// нужен, например, для gpt-oss в Ollama, который теряет вложенные объекты в аргументах функций).
    /// </summary>
    public StructuredOutputMode StructuredOutput { get; set; } = StructuredOutputMode.Tools;

    /// <summary>Минимальная пауза между повторами (по умолчанию 2 с; 0 — только для тестов и эмуляции).</summary>
    public TimeSpan MinRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Максимальная пауза между повторами.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Одновременных запросов к шлюзу. Бесплатные маршруты держат очередь на IP,
    /// и параллельные запросы чаще получают 503, поэтому по умолчанию 1.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 1;

    /// <summary>
    /// Значение <c>reasoning_effort</c> для «рассуждающих» моделей (по подстроке имени).
    /// По умолчанию для gpt-oss — <c>low</c>, иначе модель не укладывается в минутный лимит шлюза.
    /// </summary>
    public Dictionary<string, string> ReasoningEffortByModel { get; set; } = new() { ["gpt-oss"] = "low" };

    /// <summary>Модели, перебираемые по порядку: основная, затем запасные.</summary>
    public IReadOnlyList<string> AllModels =>
        [Model, .. FallbackModels.Where(m => !string.IsNullOrWhiteSpace(m) && m != Model)];
}

/// <summary>Дополнительные (необязательные) ключи открытых источников.</summary>
public sealed class OpenSourcesOptions
{
    /// <summary>Ключ Tavily (веб-поиск для LLM-агентов). Пусто — Tavily не используется.</summary>
    public string TavilyApiKey { get; set; } = "";
}

/// <summary>
/// Полная конфигурация SDK. Загружается из JSON того же формата, что <c>secrets.example.json</c>
/// приложения. Ключи никогда не хранятся в коде.
/// </summary>
public sealed class NovguGuideConfig
{
    /// <summary>Yandex Search API.</summary>
    public YandexSearchOptions Yandex { get; set; } = new();

    /// <summary>LLM.</summary>
    public LlmOptions Llm { get; set; } = new();

    /// <summary>Открытые источники.</summary>
    public OpenSourcesOptions Sources { get; set; } = new();

    /// <summary>Загрузить конфигурацию из файла формата <c>secrets.json</c>.</summary>
    /// <param name="path">Путь к JSON-файлу.</param>
    public static NovguGuideConfig Load(string path)
    {
        var raw = JsonSerializer.Deserialize<RawConfig>(File.ReadAllText(path))
                  ?? throw new InvalidDataException("Пустой файл конфигурации: " + path);
        return new NovguGuideConfig
        {
            Yandex = new YandexSearchOptions { ApiKey = raw.YandexApiKey ?? "", FolderId = raw.YandexFolderId ?? "" },
            Llm = new LlmOptions
            {
                BaseUrl = raw.LlmBaseUrl ?? "",
                ApiKey = raw.LlmApiKey ?? "",
                Model = (raw.LlmModel ?? "").Replace("{folder}", raw.YandexFolderId ?? ""),
                FallbackModels = raw.LlmFallbackModels ?? [],
            },
            Sources = new OpenSourcesOptions { TavilyApiKey = raw.TavilyApiKey ?? "" },
        };
    }

    /// <summary>Список незаполненных обязательных настроек (пустой — всё в порядке).</summary>
    /// <param name="needYandex">Нужен ли Yandex Search API (не нужен, если объект задаётся по названию).</param>
    public IEnumerable<string> Validate(bool needYandex = true)
    {
        if (needYandex && string.IsNullOrWhiteSpace(Yandex.ApiKey)) yield return "Не задан yandex_api_key";
        if (needYandex && string.IsNullOrWhiteSpace(Yandex.FolderId)) yield return "Не задан yandex_folder_id";
        if (string.IsNullOrWhiteSpace(Llm.BaseUrl)) yield return "Не задан llm_base_url";
        if (string.IsNullOrWhiteSpace(Llm.Model)) yield return "Не задан llm_model";
    }

    private sealed class RawConfig
    {
        [JsonPropertyName("yandex_api_key")] public string? YandexApiKey { get; set; }
        [JsonPropertyName("yandex_folder_id")] public string? YandexFolderId { get; set; }
        [JsonPropertyName("llm_base_url")] public string? LlmBaseUrl { get; set; }
        [JsonPropertyName("llm_api_key")] public string? LlmApiKey { get; set; }
        [JsonPropertyName("llm_model")] public string? LlmModel { get; set; }
        [JsonPropertyName("llm_fallback_models")] public List<string>? LlmFallbackModels { get; set; }
        [JsonPropertyName("tavily_api_key")] public string? TavilyApiKey { get; set; }
    }
}
