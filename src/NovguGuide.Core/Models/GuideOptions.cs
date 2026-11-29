using System.Text.Json;
using System.Text.Json.Serialization;

namespace NovguGuide.Core.Models;

/// <summary>
/// Ключи и адреса. Для демо хранятся в secrets.json (не в коде) или в настройках приложения.
/// </summary>
public sealed class GuideOptions
{
    /// <summary>API-ключ сервисного аккаунта Yandex Cloud (роль search-api.webSearch.user).</summary>
    [JsonPropertyName("yandex_api_key")] public string YandexApiKey { get; set; } = "";
    [JsonPropertyName("yandex_folder_id")] public string YandexFolderId { get; set; } = "";

    /// <summary>OpenAI-совместимый endpoint, например https://llm.api.cloud.yandex.net/v1 или https://ollama.com/v1.</summary>
    [JsonPropertyName("llm_base_url")] public string LlmBaseUrl { get; set; } = "https://llm.api.cloud.yandex.net/v1";
    [JsonPropertyName("llm_api_key")] public string LlmApiKey { get; set; } = "";
    [JsonPropertyName("llm_model")] public string LlmModel { get; set; } = "";

    /// <summary>Ключ Tavily (веб-поиск для LLM-агентов, бесплатный тариф). Пусто — только Википедия и КиберЛенинка.</summary>
    [JsonPropertyName("tavily_api_key")] public string TavilyApiKey { get; set; } = "";

    /// <summary>Запасные модели: при недоступности/таймауте основной берётся следующая.</summary>
    [JsonPropertyName("llm_fallback_models")] public List<string> LlmFallbackModels { get; set; } = [];

    /// <summary>Максимум раундов вызова инструментов (режим агента).</summary>
    [JsonPropertyName("llm_max_steps")] public int LlmMaxSteps { get; set; } = 8;

    public static GuideOptions Load(string path)
    {
        var json = File.ReadAllText(path);
        var o = JsonSerializer.Deserialize<GuideOptions>(json) ?? new GuideOptions();
        // Модель Yandex AI Studio указывается как gpt://<folder>/<model>; разрешаем писать {folder}.
        o.LlmModel = o.LlmModel.Replace("{folder}", o.YandexFolderId);
        if (string.IsNullOrWhiteSpace(o.LlmApiKey) && o.LlmBaseUrl.Contains("yandex", StringComparison.OrdinalIgnoreCase))
            o.LlmApiKey = o.YandexApiKey;
        return o;
    }

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(YandexApiKey)) yield return "Не задан yandex_api_key";
        if (string.IsNullOrWhiteSpace(YandexFolderId)) yield return "Не задан yandex_folder_id";
        if (string.IsNullOrWhiteSpace(LlmBaseUrl)) yield return "Не задан llm_base_url";
        if (string.IsNullOrWhiteSpace(LlmModel)) yield return "Не задан llm_model";
    }
}
