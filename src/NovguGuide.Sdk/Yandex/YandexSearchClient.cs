using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace NovguGuide.Sdk.Yandex;

/// <summary>Страница из выдачи поиска по изображению: на ней найдена похожая картинка.</summary>
public sealed class ImageSearchHit
{
    /// <summary>Заголовок страницы, где найдено похожее изображение.</summary>
    [JsonPropertyName("pageTitle")] public string? PageTitle { get; set; }

    /// <summary>Адрес страницы.</summary>
    [JsonPropertyName("pageUrl")] public string? PageUrl { get; set; }

    /// <summary>Фрагмент текста страницы рядом с изображением.</summary>
    [JsonPropertyName("passage")] public string? Passage { get; set; }

    /// <summary>Домен сайта.</summary>
    [JsonPropertyName("host")] public string? Host { get; set; }

    /// <summary>Адрес найденного изображения.</summary>
    [JsonPropertyName("url")] public string? ImageUrl { get; set; }
}

/// <summary>Документ из выдачи веб-поиска.</summary>
/// <param name="Title">Заголовок страницы.</param>
/// <param name="Url">Адрес страницы.</param>
/// <param name="Passage">Фрагменты текста (сниппет).</param>
public sealed record WebSearchHit(string Title, string Url, string Passage);

/// <summary>Ошибка Yandex Search API (HTTP-код и тело ответа).</summary>
public sealed class YandexSearchException(int statusCode, string body)
    : Exception($"Yandex Search API: HTTP {statusCode}: {(body.Length > 300 ? body[..300] + "…" : body)}")
{
    /// <summary>HTTP-код ответа.</summary>
    public int StatusCode { get; } = statusCode;

    /// <summary>Тело ответа сервера.</summary>
    public string Body { get; } = body;
}

/// <summary>
/// Клиент Yandex Search API v2: поиск по изображению и веб-поиск.
/// Авторизация — API-ключ сервисного аккаунта (<c>Authorization: Api-Key …</c>) и folderId из конфигурации.
/// Оба метода платные (тарификация за запрос), поэтому результаты стоит кэшировать на своей стороне.
/// </summary>
/// <param name="http">Общий <see cref="HttpClient"/> приложения.</param>
/// <param name="options">Ключ, каталог и таймаут.</param>
public sealed class YandexSearchClient(HttpClient http, YandexSearchOptions options)
{
    /// <summary>
    /// Поиск страниц с похожими изображениями (<c>POST /v2/image/search_by_image</c>).
    /// Изображение передаётся в base64; разумно уменьшить его до ~1280 px по длинной стороне.
    /// </summary>
    /// <param name="image">Байты JPEG/PNG.</param>
    /// <param name="ct">Отмена.</param>
    /// <returns>Страницы, на которых найдено похожее изображение, в порядке выдачи.</returns>
    /// <exception cref="YandexSearchException">Сервер вернул ошибку.</exception>
    public async Task<IReadOnlyList<ImageSearchHit>> SearchByImageAsync(byte[] image, CancellationToken ct = default)
    {
        var body = await PostAsync("/image/search_by_image",
            new { folderId = options.FolderId, data = Convert.ToBase64String(image) }, ct);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("images", out var images)
            ? images.Deserialize<List<ImageSearchHit>>() ?? []
            : [];
    }

    /// <summary>
    /// Веб-поиск (<c>POST /v2/web/search</c>, синхронный режим, ответ — XML в base64, который разбирается здесь же).
    /// </summary>
    /// <param name="query">Текст запроса.</param>
    /// <param name="maxDocs">Сколько документов вернуть (групп на странице).</param>
    /// <param name="ct">Отмена.</param>
    /// <exception cref="YandexSearchException">Сервер вернул ошибку (например, 429 — квота 1 запрос/с).</exception>
    public async Task<IReadOnlyList<WebSearchHit>> WebSearchAsync(string query, int maxDocs = 8, CancellationToken ct = default)
    {
        var body = await PostAsync("/web/search", new
        {
            query = new { searchType = "SEARCH_TYPE_RU", queryText = query },
            folderId = options.FolderId,
            responseFormat = "FORMAT_XML",
            groupSpec = new { groupMode = "GROUP_MODE_DEEP", groupsOnPage = maxDocs.ToString(), docsInGroup = "1" },
            l10n = "LOCALIZATION_RU",
        }, ct);

        var raw = JsonNode.Parse(body)?["rawData"]?.GetValue<string>();
        if (raw is null) return [];
        var xml = XDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(raw)));
        return xml.Descendants("doc").Select(d =>
        {
            var passages = string.Join(" … ", d.Descendants("passage").Select(p => p.Value));
            if (passages.Length == 0) passages = d.Element("headline")?.Value ?? "";
            return new WebSearchHit(d.Element("title")?.Value ?? "", d.Element("url")?.Value ?? "", passages);
        }).ToList();
    }

    private async Task<string> PostAsync(string path, object payload, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.RequestTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Post, options.BaseUrl.TrimEnd('/') + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Api-Key", options.ApiKey);
        req.Content = JsonContent.Create(payload);
        using var resp = await http.SendAsync(req, timeout.Token);
        var body = await resp.Content.ReadAsStringAsync(timeout.Token);
        if (!resp.IsSuccessStatusCode) throw new YandexSearchException((int)resp.StatusCode, body);
        return body;
    }
}
