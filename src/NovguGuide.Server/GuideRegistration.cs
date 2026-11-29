using Microsoft.Extensions.Caching.Memory;
using NovguGuide.Guide;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Mock;
using NovguGuide.Guide.Onnx;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Providers.Real;
using NovguGuide.Guide.Services;
using NovguGuide.Guide.Services.Pipeline;
using NovguGuide.Sdk;
using NovguGuide.Sdk.Yandex;

namespace NovguGuide.Server;

/// <summary>Набор провайдеров, выбранный по режиму и конфигурации (виден в /health/ready).</summary>
public sealed class ProviderSet
{
    public required IObjectCatalog Catalog { get; init; }
    public required IReadOnlyList<IVisualSearchProvider> Visual { get; init; }
    public required IReadOnlyList<ISourceProvider> Sources { get; init; }
    /// <summary>Сервис текста сайтов (для источников, которые знают только URL); пусто — не подключён.</summary>
    public IReadOnlyList<ISourceTextProvider> SourceText { get; init; } = [];
    public required IReadOnlyList<IHistoricalImageProvider> Images { get; init; }
    public IReconstructionProvider? Reconstruction { get; init; }
    public IRoutingProvider? Routing { get; init; }
    public required ILlmBackend Llm { get; init; }
}

public static class GuideRegistration
{
    public const string HttpClientName = "guide-external";

    /// <summary>
    /// Регистрирует ядро. Mock — только при явном <c>Guide:Mode=Mock</c>; в Real отсутствие ключей даёт
    /// <c>provider_not_configured</c>, а не тихую подмену демо-данными.
    /// </summary>
    public static IServiceCollection AddGuide(this IServiceCollection s, GuideOptions o)
    {
        s.AddSingleton(o);
        s.AddMemoryCache(m => m.SizeLimit = null);
        s.AddHttpClient(HttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(o.UserAgent);
            c.Timeout = Timeout.InfiniteTimeSpan; // таймауты — на уровне каждого провайдера
        }).ConfigurePrimaryHttpMessageHandler(() => NovguGuide.Guide.Providers.OutboundProxy.Handler(o.Proxy) ?? new SocketsHttpHandler());

        s.AddSingleton(sp => o.Mode == GuideMode.Mock ? BuildMock(o, sp) : BuildReal(o, sp));
        s.AddSingleton(sp => sp.GetRequiredService<ProviderSet>().Catalog);
        s.AddSingleton<IEnumerable<IVisualSearchProvider>>(sp => sp.GetRequiredService<ProviderSet>().Visual);
        s.AddSingleton<IEnumerable<ISourceProvider>>(sp => sp.GetRequiredService<ProviderSet>().Sources);
        s.AddSingleton<IEnumerable<IHistoricalImageProvider>>(sp => sp.GetRequiredService<ProviderSet>().Images);
        s.AddSingleton(sp => sp.GetRequiredService<ProviderSet>().Llm);

        s.AddSingleton<GuideLlm>();
        s.AddSingleton<PhotoProcessor>();
        s.AddSingleton<InputValidator>();
        s.AddSingleton<RecognitionService>();
        s.AddSingleton<DiscoveryService>();
        s.AddSingleton<IEnumerable<ISourceTextProvider>>(sp => sp.GetRequiredService<ProviderSet>().SourceText);
        s.AddSingleton<FactExtractionStage>();
        s.AddSingleton<FactMergeStage>();
        s.AddSingleton<OutlineStage>();
        s.AddSingleton<BlockWritingStage>();
        s.AddSingleton<VerificationStage>();
        s.AddSingleton<JudgeStage>();
        s.AddSingleton<ResearchService>();
        s.AddSingleton(sp => new TimelineService(sp.GetRequiredService<GuideLlm>(), sp.GetRequiredService<IEnumerable<IHistoricalImageProvider>>(),
            sp.GetRequiredService<ProviderSet>().Reconstruction));
        s.AddSingleton<CardService>();
        s.AddSingleton<ObjectService>();
        s.AddSingleton(sp => new RouteService(o, sp.GetRequiredService<IObjectCatalog>(), sp.GetRequiredService<ProviderSet>().Routing,
            sp.GetRequiredService<GuideLlm>(), sp.GetRequiredService<ILogger<RouteService>>()));
        s.AddSingleton<QuizService>();
        return s;
    }

    static ILogger LlmLog(IServiceProvider sp) => sp.GetRequiredService<ILoggerFactory>().CreateLogger("NovguGuide.Guide.Llm.OpenAiCompatibleBackend");

    static ProviderSet BuildMock(GuideOptions o, IServiceProvider sp)
    {
        var demo = new DemoData();
        return new ProviderSet
        {
            Catalog = new MockCatalog(demo),
            Visual = [new MockVisualSearch(demo)],
            Sources = [new MockSources(demo)],
            SourceText = [new MockSourceTextProvider(demo)],
            Images = [new MockHistoricalImages(demo)],
            Reconstruction = o.Mock.Reconstruction ? new MockReconstruction() : null,
            Routing = new MockRouting(o.Mock.RoutingAvailable),
            Llm = o.Mock.LocalLlm ? LocalLlm(o, LlmLog(sp))
                : o.MockLlm.UsesHttp ? EmulatedLlm(o, new MockLlmBackend(demo), LlmLog(sp)) : new MockLlmBackend(demo),
        };
    }

    /// <summary>Локальная модель (Ollama и т. п.) при mock-данных. Не-loopback адрес — ошибка конфигурации.</summary>
    static OpenAiCompatibleBackend LocalLlm(GuideOptions o, ILogger log)
    {
        if (!Uri.TryCreate(o.Llm.BaseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            throw new InvalidOperationException("Guide:Mock:LocalLlm=true допускает только локальный адрес модели (localhost/127.0.0.1).");
        return new OpenAiCompatibleBackend(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, o.Llm, log);
    }

    /// <summary>
    /// Mock-ответы через настоящий HTTP-адаптер и эмулятор нестабильного шлюза (<see cref="UnstableLlmHandler"/>).
    /// Адрес и ключ подменяются: даже если в конфигурации есть реальный шлюз, запрос в сеть не уходит.
    /// </summary>
    static OpenAiCompatibleBackend EmulatedLlm(GuideOptions o, MockLlmBackend mock, ILogger log)
    {
        var l = o.Llm;
        var settings = new LlmSettings
        {
            BaseUrl = UnstableLlmHandler.BaseUrl,
            ApiKey = "",
            Model = string.IsNullOrWhiteSpace(l.Model) ? "mock-model" : l.Model,
            FallbackModels = l.FallbackModels,
            MaxParallelCalls = l.MaxParallelCalls,
            MaxParallelPerRequest = l.MaxParallelPerRequest,
            MaxTransientAttempts = l.MaxTransientAttempts,
            MaxRetryDelaySeconds = l.MaxRetryDelaySeconds,
            MinRetryDelaySeconds = l.MinRetryDelaySeconds,
            StructuredOutput = l.StructuredOutput,
            Roles = l.Roles,
        };
        var http = new HttpClient(new UnstableLlmHandler(mock, o.MockLlm)) { Timeout = Timeout.InfiniteTimeSpan };
        return new OpenAiCompatibleBackend(http, settings, log);
    }

    static ProviderSet BuildReal(GuideOptions o, IServiceProvider sp)
    {
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        var cache = sp.GetRequiredService<IMemoryCache>();

        YandexSearchClient? yandex = o.Yandex.IsConfigured
            ? new YandexSearchClient(http, new YandexSearchOptions { ApiKey = o.Yandex.ApiKey, FolderId = o.Yandex.FolderId, BaseUrl = o.Yandex.BaseUrl })
            : null;

        var visual = new List<IVisualSearchProvider>();
        if (o.Onnx.Enabled) visual.Add(new OnnxVisualSearch(o.Onnx));
        if (yandex is not null && o.Yandex.UseImageSearch) visual.Add(new YandexVisualSearch(yandex));

        var sources = new List<ISourceProvider>();
        if (o.Sources.Wikipedia) sources.Add(new WikipediaSource(http, o));
        if (o.Sources.Wikidata) sources.Add(new WikidataSource(http, o));
        if (yandex is not null && o.Yandex.UseWebSearch) sources.Add(new YandexWebSource(yandex));

        var images = new List<IHistoricalImageProvider>();
        if (o.Images.PastVu) images.Add(new PastVuImages(http, o));
        if (o.Images.WikimediaCommons) images.Add(new CommonsImages(http, o));

        // Реальный генератор реконструкций не подключён (нужно отдельное решение и ключ); "mock" — только явно.
        IReconstructionProvider? reconstruction = o.Images.ReconstructionProvider.Equals("mock", StringComparison.OrdinalIgnoreCase) ? new MockReconstruction() : null;
        IRoutingProvider? routing = o.Routing.Provider.Equals("osrm", StringComparison.OrdinalIgnoreCase) ? new OsrmRouting(http, o) : null;

        // Отдельный HttpClient без общего таймаута: у ролей свои таймауты внутри LlmClient.
        var llmHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        return new ProviderSet
        {
            Catalog = new OsmCatalog(http, o, cache),
            Visual = visual,
            Sources = sources,
            SourceText = o.Sources.HtmlTextFallback ? [new HtmlSourceTextProvider(http, o)] : [],
            Images = images,
            Reconstruction = reconstruction,
            Routing = routing,
            Llm = new OpenAiCompatibleBackend(llmHttp, o.Llm, LlmLog(sp)),
        };
    }
}
