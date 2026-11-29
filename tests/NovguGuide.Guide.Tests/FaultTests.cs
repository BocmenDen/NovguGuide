using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Mock;
using NovguGuide.Guide.Providers;
using NovguGuide.Server;

namespace NovguGuide.Guide.Tests;

/// <summary>Модель-обёртка над mock: подменяет ответ выбранной роли или бросает ошибку.</summary>
public sealed class FaultyLlm(ILlmBackend inner, LlmRole role, Func<JsonObject, LlmTask, JsonObject>? mutate = null, Func<LlmTask, CancellationToken, Task>? before = null) : ILlmBackend
{
    public string Name => "faulty";
    public int Calls;
    public async Task<JsonObject> CompleteAsync(LlmTask task, CancellationToken ct)
    {
        if (task.Role != role) return await inner.CompleteAsync(task, ct);
        Interlocked.Increment(ref Calls);
        if (before is not null) await before(task, ct);
        var json = await inner.CompleteAsync(task, ct);
        return mutate is null ? json : mutate(json, task);
    }
}

public static class Faults
{
    /// <summary>Замена LLM в наборе mock-провайдеров.</summary>
    public static Action<IServiceCollection, GuideOptions> WithLlm(Func<ILlmBackend, ILlmBackend> wrap) => (s, o) =>
    {
        s.AddSingleton(sp =>
        {
            var demo = new DemoData();
            return new ProviderSet
            {
                Catalog = new MockCatalog(demo), Visual = [new MockVisualSearch(demo)], Sources = [new MockSources(demo)],
                Images = [new MockHistoricalImages(demo)], Reconstruction = new MockReconstruction(), Routing = new MockRouting(o.Mock.RoutingAvailable),
                Llm = wrap(new MockLlmBackend(demo)),
            };
        });
    };

    public static Action<IServiceCollection, GuideOptions> Throwing(LlmRole role, Func<ProviderException> error) =>
        WithLlm(inner => new FaultyLlm(inner, role, before: (_, _) => throw error()));
}

/// <summary>§8.8: невалидный JSON, неизвестный ID, вымышленная ссылка, таймаут, 429, отмена, недоступный провайдер.</summary>
public class FaultTests
{
    static object CardBody => new { @object = Demo.SofiaRef, preferences = new { includeTimeline = false } };

    [Fact]
    public async Task InvalidModelJson_502()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.PersonalizedNarrator, (_, _) => new JsonObject { ["text"] = "просто текст" })));
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, 502, "provider_bad_response");
    }

    [Fact]
    public async Task UnknownIdFromRanker_IsDropped()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.RouteRanker, (json, _) =>
        {
            json["ranked"]!.AsArray().Insert(0, new JsonObject { ["id"] = "demo:invented-place", ["reason"] = "Придуманное место" });
            return json;
        })));
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new { origin = Demo.Center, preferences = new { routePointCount = 3 } });
        Assert.DoesNotContain("demo:invented-place", r["points"]!.Arr().Select(p => p["object"]!["id"].S()));
        Assert.Contains(r.AllNotes(), w => w.Contains("вне списка"));
        Assert.Equal(3, r["points"]!.AsArray().Count);
    }

    [Fact]
    public async Task UnknownIdFromResolver_IsDropped()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.RecognitionResolver, (json, _) =>
        {
            json["candidates"]!.AsArray().Insert(0, new JsonObject { ["id"] = "demo:kremlin-ufo", ["rationale"] = "выдумка" });
            json["ambiguous"] = false;
            return json;
        })));
        var (_, r) = await app.RecognizeAsync(Demo.Photo(Demo.AmbiguousColor), new { location = Demo.Sofia });
        Assert.DoesNotContain("demo:kremlin-ufo", r!["candidates"]!.Arr().Select(c => c["id"].S()));
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("неизвестные ID"));
    }

    [Fact]
    public async Task FabricatedQuote_FactDropped()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.ResearchExtractor, (json, _) =>
        {
            json["facts"]!.AsArray().Add(new JsonObject
            {
                ["text"] = "Собор построили за одну ночь.", ["kind"] = "fact", ["topic"] = "history", ["dateLabel"] = null, ["yearFrom"] = null, ["yearTo"] = null,
                ["quote"] = "собор построили за одну ночь", ["eventTitle"] = null,
            });
            return json;
        })));
        var card = await app.OkAsync("/api/v1/objects/card", CardBody);
        CardAssert.ReferencesResolve(card);
        Assert.DoesNotContain(card["facts"]!.Arr(), f => f["text"].S().Contains("одну ночь"));
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("цитатой, которой нет в тексте источника"));
    }

    [Fact]
    public async Task OutlineUnknownFactIds_AreDropped()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.CardOutliner, (json, _) =>
        {
            json["blocks"]![0]!["factIds"]!.AsArray().Add("f-does-not-exist");
            return json;
        })));
        var card = await app.OkAsync("/api/v1/objects/card", CardBody);
        CardAssert.ReferencesResolve(card);
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("неизвестные факты"));
    }

    [Fact]
    public async Task WriterSentenceWithoutFacts_IsRemoved()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.PersonalizedNarrator, (json, _) =>
        {
            var first = json["blocks"]![0]!["paragraphs"]!.AsArray();
            first.Add("Здесь когда-то приземлялись драконы [f999].");
            first.Add("Город основали инопланетяне в 1313 году.");
            return json;
        })));
        var card = await app.OkAsync("/api/v1/objects/card", CardBody);
        CardAssert.ReferencesResolve(card);
        var text = string.Join(" ", card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings()));
        Assert.DoesNotContain("драконы", text);
        Assert.DoesNotContain("1313", text);
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("Удалено предложений"));
    }

    [Theory]
    [InlineData(504, "provider_timeout")]
    [InlineData(429, "provider_rate_limited")]
    [InlineData(503, "provider_unavailable")]
    public async Task ProviderErrors_MapToHttp(int status, string code)
    {
        Func<ProviderException> error = status switch
        {
            504 => () => ProviderException.Timeout("llm", "LLM не ответила вовремя."),
            429 => () => ProviderException.RateLimited("llm", "LLM ограничила частоту."),
            _ => () => ProviderException.Unavailable("llm", "LLM недоступна."),
        };
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.Throwing(LlmRole.ResearchExtractor, error));
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, status, code);
    }

    [Fact]
    public async Task OptionalLlmStep_Degrades_WithWarning()
    {
        // Ранжирование маршрута — вспомогательный шаг: при сбое модели маршрут строится по коду.
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.Throwing(LlmRole.RouteRanker, () => ProviderException.Unavailable("llm", "LLM недоступна.")));
        var r = await app.OkAsync("/api/v1/routes/generate?diagnostics=true", new { origin = Demo.Center, preferences = new { routePointCount = 3 } });
        Assert.Equal(3, r["points"]!.AsArray().Count);
        Assert.Contains(r.AllNotes(), w => w.Contains("Ранжирование моделью недоступно"));
    }

    [Fact]
    public async Task CatalogUnavailable_503()
    {
        await using var app = await GuideTestApp.StartAsync(overrides: (s, o) =>
        {
            var demo = new DemoData();
            s.AddSingleton(new ProviderSet
            {
                Catalog = new DownCatalog(), Visual = [new MockVisualSearch(demo)], Sources = [new MockSources(demo)], Images = [],
                Routing = new MockRouting(), Llm = new MockLlmBackend(demo),
            });
        });
        var (s1, b1) = await app.PostAsync("/api/v1/objects/nearby", new { location = Demo.Sofia });
        Http.AssertProblem(s1, b1, 503, "provider_unavailable");
        var (s2, b2) = await app.PostAsync("/api/v1/objects/search", new { query = "Софийский" });
        Http.AssertProblem(s2, b2, 503, "provider_unavailable");
    }

    [Fact]
    public async Task ClientCancellation_PropagatesToModelCall()
    {
        var cancelled = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(i => new FaultyLlm(i, LlmRole.ResearchExtractor, before: async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
        })));
        using var cts = new CancellationTokenSource();
        var request = app.PostAsync("/api/v1/objects/card", CardBody, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RequestTimeout_504()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Limits:RequestTimeoutSeconds"] = "1" },
            Faults.WithLlm(i => new FaultyLlm(i, LlmRole.ResearchExtractor, before: (_, ct) => Task.Delay(Timeout.Infinite, ct))));
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, 504, "request_timeout");
    }

    sealed class DownCatalog : IObjectCatalog
    {
        public string Name => "down";
        public bool HasPopularity => false;
        public Task<IReadOnlyList<CatalogItem>> SearchAsync(string q, GeoPoint? n, string? c, int l, CancellationToken ct) => throw ProviderException.Unavailable(Name, "Каталог недоступен.");
        public Task<IReadOnlyList<CatalogItem>> NearbyAsync(GeoPoint c, int r, int l, CancellationToken ct) => throw ProviderException.Unavailable(Name, "Каталог недоступен.");
        public Task<CatalogItem?> FindAsync(string id, CancellationToken ct) => throw ProviderException.Unavailable(Name, "Каталог недоступен.");
    }
}
