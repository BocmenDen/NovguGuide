using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovguGuide.Guide.Providers.Real;

/// <summary>
/// Общий HTTP-вызов внешнего JSON API с таймаутом и переводом сбоев в <see cref="ProviderException"/>.
/// В исключения не попадают URL с параметрами (там могут быть координаты) и тела ответов.
/// </summary>
internal static class HttpJson
{
    public static async Task<JsonNode> SendAsync(HttpClient http, string provider, Func<HttpRequestMessage> request, int timeoutSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        HttpResponseMessage resp;
        try
        {
            using var req = request();
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw ProviderException.Timeout(provider, $"{provider} не ответил за {timeoutSeconds} с.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw ProviderException.Unavailable(provider, $"{provider} недоступен (сеть).", ex);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                throw ProviderException.RateLimited(provider, $"{provider}: превышен лимит запросов.");
            if ((int)resp.StatusCode >= 500)
                throw ProviderException.Unavailable(provider, $"{provider} вернул {(int)resp.StatusCode}.");
            if (!resp.IsSuccessStatusCode)
                throw ProviderException.BadResponse(provider, $"{provider} вернул {(int)resp.StatusCode}.");
            try
            {
                var text = await resp.Content.ReadAsStringAsync(timeout.Token);
                return JsonNode.Parse(text) ?? throw ProviderException.BadResponse(provider, $"{provider}: пустой ответ.");
            }
            catch (JsonException ex) { throw ProviderException.BadResponse(provider, $"{provider}: ответ не JSON.", ex); }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw ProviderException.Timeout(provider, $"{provider} не ответил за {timeoutSeconds} с.", ex);
            }
        }
    }

    public static Task<JsonNode> GetAsync(HttpClient http, string provider, string url, int timeoutSeconds, CancellationToken ct) =>
        SendAsync(http, provider, () => new HttpRequestMessage(HttpMethod.Get, url), timeoutSeconds, ct);

    public static string Q(string s) => Uri.EscapeDataString(s);

    public static string Num(double d) => d.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
}
