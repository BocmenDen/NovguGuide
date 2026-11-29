using System.Net;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Providers.Real;

/// <summary>
/// Текст страницы простой очисткой HTML (как в приложении: без скриптов, стилей и разметки). Это запасной вариант:
/// TODO — подключить сервис готового текста сайтов пользователя (нужны его URL и ключ), он даёт текст лучше.
/// </summary>
public sealed partial class HtmlSourceTextProvider(HttpClient http, GuideOptions options) : ISourceTextProvider
{
    public string Name => "html-text";

    public async Task<SourceDocument> GetTextAsync(Uri url, CancellationToken ct)
    {
        if (url.Scheme is not ("http" or "https")) throw ProviderException.BadResponse(Name, "Поддерживаются только http(s)-адреса.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Sources.TimeoutSeconds));
        string html;
        try
        {
            using var resp = await http.GetAsync(url, timeout.Token);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests) throw ProviderException.RateLimited(Name, "Сайт ограничил частоту запросов.");
            if (!resp.IsSuccessStatusCode) throw ProviderException.Unavailable(Name, $"Сайт вернул {(int)resp.StatusCode}.");
            html = await resp.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (HttpRequestException ex) { throw ProviderException.Unavailable(Name, "Сайт недоступен (сеть).", ex); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw ProviderException.Timeout(Name, "Сайт не ответил вовремя.", ex); }

        var title = WebUtility.HtmlDecode(Title().Match(html).Groups[1].Value).Trim();
        var text = WebUtility.HtmlDecode(Tags().Replace(Blocks().Replace(html, " "), " "));
        text = Spaces().Replace(text, " ").Trim();
        int tier = NovguGuide.Guide.Services.Pipeline.SourceTiers.Classify(url.ToString(), 3);
        return new SourceDocument(new Source { Url = url.ToString(), Title = title.Length > 0 ? title : url.Host, Publisher = url.Host, RetrievedAt = DateTimeOffset.UtcNow, Tier = tier }, text, tier);
    }

    [GeneratedRegex(@"(?is)<title[^>]*>(.*?)</title>")] private static partial Regex Title();
    [GeneratedRegex(@"(?is)<(script|style|noscript|nav|header|footer|aside)[^>]*>.*?</\1>")] private static partial Regex Blocks();
    [GeneratedRegex(@"(?s)<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
