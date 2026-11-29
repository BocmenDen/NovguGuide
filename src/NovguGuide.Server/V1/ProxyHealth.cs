using NovguGuide.Guide;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Server.V1;

/// <summary>
/// Проверка исходящего прокси для /health: лёгкий запрос к Wikidata через прокси не чаще раза в минуту, в фоне —
/// /health отвечает сразу последним результатом. Адрес прокси и ключ не выводятся и не логируются.
/// </summary>
public sealed class ProxyHealth(GuideOptions guide, ILogger<ProxyHealth> log)
{
    const string ProbeUrl = "https://www.wikidata.org/w/api.php?action=query&meta=siteinfo&siprop=general&format=json";
    readonly HttpClient? http = guide.Mode == GuideMode.Mock || OutboundProxy.Create(guide.Proxy) is null ? null : Make(guide);
    DateTime checkedAt = DateTime.MinValue;
    int running;
    (bool Ok, string Detail)? last;

    static HttpClient Make(GuideOptions g)
    {
        var c = OutboundProxy.Client(g.Proxy, TimeSpan.FromSeconds(8));
        c.DefaultRequestHeaders.UserAgent.ParseAdd(g.UserAgent);
        return c;
    }

    public bool Configured => http is not null;

    /// <summary>(ok, подпись) для /health; без прокси — ok, «напрямую».</summary>
    public (bool Ok, string Detail) Status()
    {
        if (guide.Mode == GuideMode.Mock) return (true, "mock: внешних запросов нет");
        if (http is null)
            return (true, string.IsNullOrWhiteSpace(guide.Proxy.Url) ? "не задан: внешние запросы напрямую" : "URL прокси не разобран: внешние запросы напрямую");
        if (DateTime.UtcNow - checkedAt > TimeSpan.FromSeconds(60) && Interlocked.Exchange(ref running, 1) == 0)
            _ = Task.Run(ProbeAsync);
        return last ?? (true, $"через прокси ({OutboundProxy.Describe(guide.Proxy)}), проверка идёт");
    }

    async Task ProbeAsync()
    {
        var kind = OutboundProxy.Describe(guide.Proxy);
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var resp = await http!.GetAsync(ProbeUrl);
            last = resp.IsSuccessStatusCode
                ? (true, $"через прокси ({kind}): Wikimedia отвечает, {sw.Elapsed.TotalSeconds:F1} с")
                : (false, $"через прокси ({kind}): Wikimedia ответила {(int)resp.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            last = (false, $"через прокси ({kind}): нет связи ({ex.GetType().Name})");
            log.LogWarning("Прокси недоступен: {Error}", ex.GetType().Name);
        }
        finally { checkedAt = DateTime.UtcNow; Interlocked.Exchange(ref running, 0); }
    }
}
