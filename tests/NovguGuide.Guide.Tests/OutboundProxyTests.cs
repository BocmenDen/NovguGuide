using System.Net;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Tests;

/// <summary>Исходящий прокси: разбор URL, только нужные хосты, ключ не утекает в описание, /health. Без сети.</summary>
public class OutboundProxyTests
{
    [Fact]
    public void NoUrl_NoProxy()
    {
        Assert.Null(OutboundProxy.Create(new ProxySettings()));
        Assert.Null(OutboundProxy.Create(new ProxySettings { Url = "not a url" }));
        Assert.Null(OutboundProxy.Create(new ProxySettings { Url = "ftp://proxy.invalid:21" }));
        Assert.Null(OutboundProxy.Handler(null));
    }

    [Theory]
    [InlineData("http://user:s3cr%40t@proxy.invalid:3128", "http")]
    [InlineData("socks5://user:s3cr%40t@proxy.invalid:1080", "socks5")]
    [InlineData("socks5h://user:s3cr%40t@proxy.invalid:1080", "socks5")]
    public void ParsesSchemeAndCredentials_WithoutLeakingSecret(string url, string scheme)
    {
        var p = Assert.IsType<OutboundProxy.HostProxy>(OutboundProxy.Create(new ProxySettings { Url = url }));
        Assert.Equal(scheme, p.Address.Scheme);
        Assert.Equal("", p.Address.UserInfo);
        var c = p.Credentials!.GetCredential(p.Address, "Basic")!;
        Assert.Equal(("user", "s3cr@t"), (c.UserName, c.Password));
        var shown = OutboundProxy.Describe(new ProxySettings { Url = url }) + p;
        Assert.DoesNotContain("s3cr", shown);
        Assert.DoesNotContain("proxy.invalid", shown);
    }

    [Fact]
    public void OnlyListedHostsGoThroughProxy()
    {
        var p = OutboundProxy.Create(new ProxySettings { Url = "socks5://proxy.invalid:1080" })!;
        foreach (var via in new[] { "https://api.tavily.com/search", "https://ru.wikipedia.org/w/api.php", "https://www.wikidata.org/w/api.php", "https://commons.wikimedia.org/w/api.php", "https://upload.wikimedia.org/x.jpg", "https://pastvu.com/api2" })
            Assert.False(p.IsBypassed(new Uri(via)), via);
        foreach (var direct in new[] { "https://ollama.com/v1/chat", "http://127.0.0.1:5000/route", "https://overpass-api.de/api/interpreter", "https://notwikipedia.org/x" })
            Assert.True(p.IsBypassed(new Uri(direct)), direct);
    }

    [Fact]
    public async Task Health_HasProxyCheck_DirectWhenNotConfigured()
    {
        await using var app = await GuideTestApp.StartAsync();
        var body = JsonNode.Parse(await app.Client.GetStringAsync("/health"))!;
        var proxy = body["checks"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "proxy")!;
        Assert.Equal("ok", proxy["status"]!.GetValue<string>());
        // вне mock без URL — «напрямую», сеть не трогается
        var real = new NovguGuide.Server.V1.ProxyHealth(new GuideOptions { Mode = GuideMode.Real }, Microsoft.Extensions.Logging.Abstractions.NullLogger<NovguGuide.Server.V1.ProxyHealth>.Instance);
        Assert.False(real.Configured);
        Assert.Equal((true, "не задан: внешние запросы напрямую"), real.Status());
    }

    [Fact]
    public async Task Health_ProxyConfigured_DoesNotShowUrl()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Proxy:Url"] = "socks5://user:topsecret@proxy.invalid:1080" });
        var text = await app.Client.GetStringAsync("/health");
        Assert.DoesNotContain("topsecret", text);
        Assert.DoesNotContain("proxy.invalid", text);
        Assert.Contains("proxy", text);
    }
}
