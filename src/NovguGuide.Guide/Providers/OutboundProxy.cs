using System.Net;

namespace NovguGuide.Guide.Providers;

/// <summary>
/// Исходящий прокси для открытых источников (Guide:Proxy, переменная окружения GUIDE__PROXY__URL). Пусто — всё напрямую, как раньше.
/// </summary>
public sealed class ProxySettings
{
    /// <summary>http://, https://, socks5:// (socks5h — то же), socks4://; логин и пароль — в URL. Сам URL нигде не логируется.</summary>
    public string Url { get; set; } = "";
    /// <summary>Хосты (и их поддомены), которые идут через прокси; остальные — напрямую (модель, маршруты, каталог).</summary>
    public List<string> Hosts { get; set; } = ["api.tavily.com", "wikipedia.org", "wikidata.org", "wikimedia.org", "pastvu.com"];
}

public static class OutboundProxy
{
    static readonly string[] Schemes = ["http", "https", "socks4", "socks4a", "socks5"];

    /// <summary>Прокси по настройкам или null (не задан или URL не разобрать — тогда напрямую).</summary>
    public static IWebProxy? Create(ProxySettings? s)
    {
        if (s is null || string.IsNullOrWhiteSpace(s.Url)) return null;
        if (!Uri.TryCreate(s.Url.Trim(), UriKind.Absolute, out var raw)) return null;
        var scheme = raw.Scheme.ToLowerInvariant() == "socks5h" ? "socks5" : raw.Scheme.ToLowerInvariant();
        if (!Schemes.Contains(scheme) || raw.Host.Length == 0) return null;
        ICredentials? creds = null;
        if (raw.UserInfo.Length > 0)
        {
            var parts = raw.UserInfo.Split(':', 2);
            creds = new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }
        var address = new UriBuilder(raw) { Scheme = scheme, UserName = "", Password = "", Path = "", Query = "", Fragment = "" }.Uri;
        var hosts = s.Hosts.Select(h => h.Trim().TrimStart('.').ToLowerInvariant()).Where(h => h.Length > 0).Distinct().ToArray();
        return new HostProxy(address, creds, hosts);
    }

    /// <summary>Описание для /health и логов — только вид прокси, без адреса и ключа.</summary>
    public static string Describe(ProxySettings? s) => Create(s) is HostProxy p ? p.Address.Scheme : "";

    /// <summary>Обработчик HttpClient с прокси или null (прокси не задан — HttpClient по умолчанию, как раньше).</summary>
    public static HttpMessageHandler? Handler(ProxySettings? s) => Create(s) is { } proxy
        ? new SocketsHttpHandler { Proxy = proxy, UseProxy = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.All }
        : null;

    /// <summary>HttpClient с прокси для открытых источников (если задан) и таймаутом.</summary>
    public static HttpClient Client(ProxySettings? s, TimeSpan timeout)
    {
        var c = Handler(s) is { } h ? new HttpClient(h) : new HttpClient();
        c.Timeout = timeout;
        return c;
    }

    /// <summary>Через прокси — только перечисленные хосты и их поддомены; остальное напрямую.</summary>
    public sealed class HostProxy(Uri address, ICredentials? credentials, string[] hosts) : IWebProxy
    {
        public Uri Address { get; } = address;
        public ICredentials? Credentials { get; set; } = credentials;
        public Uri GetProxy(Uri destination) => Address;
        public bool IsBypassed(Uri host)
        {
            var h = host.Host.ToLowerInvariant();
            return !hosts.Any(x => h == x || h.EndsWith("." + x, StringComparison.Ordinal));
        }
        public override string ToString() => Address.Scheme;   // адрес и ключ не печатаем
    }
}
