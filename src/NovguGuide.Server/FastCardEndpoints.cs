using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services.Fast;

namespace NovguGuide.Server;

/// <summary>
/// Быстрая карточка на реальном поиске (Tavily + Википедия + локальная модель, один вызов):
/// POST /api/v1/objects/card/fast — готовая карточка (ObjectCard + диагностика);
/// POST /api/v1/objects/card/fast/stream — NDJSON: сводка из Википедии сразу, затем блоки по предложениям.
/// Работает только в режиме Real и только с ключом Tavily (Guide:Fast:TavilyApiKey или TAVILY_API_KEY); mock не подменяет.
/// </summary>
public static class FastCardEndpoints
{
    public static IServiceCollection AddFastCard(this IServiceCollection s, IConfiguration config)
    {
        var fast = config.GetSection("Guide:Fast").Get<FastCardOptions>() ?? new FastCardOptions();
        if (string.IsNullOrWhiteSpace(fast.TavilyApiKey)) fast.TavilyApiKey = Environment.GetEnvironmentVariable("TAVILY_API_KEY") ?? "";
        if (string.IsNullOrWhiteSpace(fast.CloudApiKey)) fast.CloudApiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? "";
        s.AddSingleton(fast);
        s.AddSingleton(sp => new FastCardService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(GuideRegistration.HttpClientName), sp.GetRequiredService<GuideOptions>(), fast,
            sp.GetRequiredService<IMemoryCache>(), sp.GetRequiredService<ILogger<FastCardService>>()));
        return s;
    }

    public static void MapFastCard(this RouteGroupBuilder api)
    {
        api.MapPost("/objects/card/fast", async (CardRequest req, FastCardService svc, GuideOptions o, CancellationToken ct) =>
            {
                var obj = Validate(req, svc, o);
                var r = await svc.BuildAsync(obj, req.Preferences, null, ct, req.Focus);
                return Results.Json(new { card = r.ToObjectCard(), fast = r });
            })
            .WithTags("objects").WithSummary("Быстрая карточка на реальном поиске (один вызов модели)").ProducesProblem(400).ProducesProblem(503);

        api.MapPost("/objects/card/fast/stream", async (CardRequest req, FastCardService svc, GuideOptions o, HttpContext ctx, CancellationToken ct) =>
            {
                var obj = Validate(req, svc, o);
                ctx.Response.ContentType = "application/x-ndjson; charset=utf-8";
                var json = ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
                var gate = new SemaphoreSlim(1, 1);
                async Task Write(object e)
                {
                    await gate.WaitAsync(ct);
                    try { await ctx.Response.WriteAsync(JsonSerializer.Serialize(e, json) + "\n", ct); await ctx.Response.Body.FlushAsync(ct); }
                    finally { gate.Release(); }
                }
                var pending = new List<Task>();
                var r = await svc.BuildAsync(obj, req.Preferences, e => pending.Add(Write(e)), ct, req.Focus);
                await Task.WhenAll(pending);
                await Write(new { type = "done", card = r.ToObjectCard(), fast = r });
            })
            .WithTags("objects").WithSummary("Быстрая карточка потоком (NDJSON: instant → block/entry → done)").ProducesProblem(400).ProducesProblem(503);
    }

    static ObjectRef Validate(CardRequest req, FastCardService svc, GuideOptions o)
    {
        if (req.Object is null || string.IsNullOrWhiteSpace(req.Object.Name))
            throw new GuideException(400, "validation_failed", "Нужен object с name.");
        if (o.Mode == GuideMode.Mock)
            throw ProviderException.NotConfigured("fast-card", "Быстрая карточка работает только в режиме Real: она опирается на реальный поиск и локальную модель.");
        if (!svc.IsConfigured)
            throw ProviderException.NotConfigured("tavily", "Ключ Tavily не задан (Guide:Fast:TavilyApiKey или TAVILY_API_KEY).");
        return req.Object;
    }
}
