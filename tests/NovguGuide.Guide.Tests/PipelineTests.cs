using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Mock;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services.Pipeline;
using NovguGuide.Server;

namespace NovguGuide.Guide.Tests;

/// <summary>Обёртка над mock-моделью: считает вызовы по ролям, пиковую параллельность и отмены; может «думать» delay.</summary>
public sealed class CountingLlm(ILlmBackend inner, TimeSpan delay = default) : ILlmBackend
{
    int _current;
    public int Peak;
    public int Started;
    public int Cancelled;
    public ConcurrentQueue<LlmTask> Calls { get; } = new();
    public ILlmBackend Inner => inner;
    public string Name => inner.Name; // имя бэкенда входит в ключ кэша исследования

    public int Count(LlmRole role) => Calls.Count(c => c.Role == role);
    public int Count(params LlmRole[] roles) => Calls.Count(c => roles.Contains(c.Role));

    public void Reset()
    {
        Calls.Clear();
        Peak = Started = Cancelled = 0;
    }

    public async Task<JsonObject> CompleteAsync(LlmTask task, CancellationToken ct)
    {
        Calls.Enqueue(task);
        Interlocked.Increment(ref Started);
        var now = Interlocked.Increment(ref _current);
        int peak;
        while (now > (peak = Volatile.Read(ref Peak)) && Interlocked.CompareExchange(ref Peak, now, peak) != peak) { }
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            return await inner.CompleteAsync(task, ct);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref Cancelled);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _current);
        }
    }
}

/// <summary>Конвейер карточки v2: число вызовов, кэш исследования, параллельность, объём, легенды, отмена.</summary>
public class PipelineTests
{
    static readonly LlmRole[] ResearchRoles = [LlmRole.ResearchExtractor, LlmRole.FactConsolidator];

    static async Task<(GuideTestApp App, CountingLlm Llm)> StartAsync(TimeSpan delay = default, IDictionary<string, string?>? settings = null)
    {
        CountingLlm? llm = null;
        var app = await GuideTestApp.StartAsync(settings, Faults.WithLlm(inner => llm = new CountingLlm(inner, delay)));
        app.App.Services.GetService(typeof(ProviderSet)); // создать набор провайдеров (и обёртку) заранее
        return (app, llm!);
    }

    public static JsonObject Card(string id, string length, string legends, string style = "story") => new()
    {
        ["object"] = new JsonObject { ["id"] = id },
        ["preferences"] = new JsonObject
        {
            ["textLength"] = length, ["legendDensity"] = legends, ["narrativeStyle"] = style, ["includeTimeline"] = false,
        },
    };

    public static int Words(JsonNode card) => card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings()).Sum(TextNorm.WordCount);

    /// <summary>Легенды в тексте: факты kind=legend, на которые ссылаются блоки.</summary>
    public static int Legends(JsonNode card)
    {
        var legendIds = card["facts"]!.Arr().Where(f => f["kind"].S() == "legend").Select(f => f["id"].S()).ToHashSet();
        return card["blocks"]!.Arr().SelectMany(b => b["factIds"].Strings()).Distinct().Count(legendIds.Contains);
    }

    public static readonly (string Id, string Length, string Legends, string Style)[] Profiles =
    [
        .. new[] { "demo:sofia", "demo:palace", "demo:millennium", "demo:yaroslav", "demo:spas-ilyina" }.SelectMany(id => new[]
        {
            (id, "short", "none", "story"), (id, "medium", "medium", "story"), (id, "detailed", "high", "story"),
        }),
        ("demo:sofia", "medium", "medium", "facts"), ("demo:sofia", "medium", "medium", "academic"),
    ];

    [Fact]
    public async Task Extraction_OneCallPerSource()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "medium", "medium"));
        var extract = llm.Calls.Where(c => c.Role == LlmRole.ResearchExtractor).ToList();
        var docs = extract.Select(c => c.Payload["document"]!["id"].S()).ToList();
        Assert.True(extract.Count == 5, string.Join(", ", extract.Select(c => c.Payload["document"]!["id"].S() + ":" + c.Payload["document"]!["title"].S()))); // 5 источников, каждый короче куска → 5 вызовов
        Assert.Equal(["s1", "s2", "s3", "s4", "s5"], docs.Order());
        Assert.InRange(card["sources"]!.AsArray().Count, 1, 5); // в карточке — только источники отобранных фактов
        // Извлечение не зависит от профиля пользователя.
        Assert.All(extract, c => Assert.Null(c.Payload["profile"]));
        // Сведение — один вызов на все противоречия (у собора одно: 1050 или 1052).
        Assert.Equal(1, llm.Count(LlmRole.FactConsolidator));
        Assert.Contains(card["facts"]!.Arr(), f => f["kind"].S() == "disputed" && f["text"].S().Contains("1050") && f["text"].S().Contains("1052"));
    }

    [Fact]
    public async Task LongSource_IsChunked_OneCallPerChunk()
    {
        var text = string.Concat(Enumerable.Range(0, 40).Select(i => $"Предложение номер {i} о соборе и его истории, длиной около ста символов для проверки разбиения текста. "));
        var chunks = PipelineText.Chunk(text, 1000, 100);
        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, c => Assert.True(c.Length <= 1000));
        // Перекрытие: конец куска повторяется в начале следующего.
        for (int i = 1; i < chunks.Count; i++)
            Assert.Contains(chunks[i][..20], chunks[i - 1] + " " + chunks[i]);
        Assert.Single(PipelineText.Chunk("короткий текст", 6000, 300));
    }

    [Fact]
    public async Task ResearchCache_SecondProfile_ZeroResearchCalls()
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none"));
        Assert.Equal(6, llm.Count(ResearchRoles));
        llm.Reset();
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "detailed", "high"));
        Assert.Equal(0, llm.Count(ResearchRoles));
        Assert.Equal(1, llm.Count(LlmRole.CardOutliner));
        Assert.True(llm.Count(LlmRole.PersonalizedNarrator) >= 1);
        CardAssert.ReferencesResolve(card);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task PeakConcurrency_NotAbove_MaxParallelCalls(int max)
    {
        var (app, llm) = await StartAsync(TimeSpan.FromMilliseconds(60), new Dictionary<string, string?>
        {
            ["Guide:Llm:MaxParallelCalls"] = max.ToString(), ["Guide:Llm:MaxParallelPerRequest"] = "8",
        });
        await using var _ = app;
        // Два запроса сразу: общий лимит действует на весь сервер, а не на запрос.
        await Task.WhenAll(
            app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "detailed", "high")),
            app.OkAsync("/api/v1/objects/card", Card("demo:palace", "detailed", "high")));
        Assert.True(llm.Peak <= max, $"пик {llm.Peak} > {max}");
        if (max > 1) Assert.True(llm.Peak > 1, "при лимите > 1 вызовы должны идти параллельно");
    }

    [Fact]
    public async Task PerRequestLimit_IsApplied()
    {
        var (app, llm) = await StartAsync(TimeSpan.FromMilliseconds(60), new Dictionary<string, string?>
        {
            ["Guide:Llm:MaxParallelCalls"] = "8", ["Guide:Llm:MaxParallelPerRequest"] = "2",
        });
        await using var _ = app;
        await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "detailed", "high"));
        Assert.True(llm.Peak <= 2, $"пик {llm.Peak} > 2");
    }

    [Fact]
    public async Task Cancellation_ReachesAllParallelCalls()
    {
        var (app, llm) = await StartAsync(TimeSpan.FromSeconds(30));
        await using var _ = app;
        using var cts = new CancellationTokenSource();
        var request = app.PostAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none"), cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref llm.Started) < 4 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(llm.Started >= 4, $"запущено {llm.Started} вызовов, ожидалось 4 параллельных");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref llm.Cancelled) < Volatile.Read(ref llm.Started) && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(llm.Started, llm.Cancelled); // каждый начатый вызов получил отмену, новые не начинались
    }

    public static IEnumerable<object[]> ProfileData => Profiles.Select(p => new object[] { p.Id, p.Length, p.Legends, p.Style });

    [Theory]
    [MemberData(nameof(ProfileData))]
    public async Task Length_WithinBudget_AndChecksPass(string id, string length, string legends, string style)
    {
        var (app, llm) = await StartAsync();
        await using var _ = app;
        var card = await app.OkAsync("/api/v1/objects/card", Card(id, length, legends, style));
        CardAssert.ReferencesResolve(card);
        int budget = FactSelectionStage.Budget(Enum.Parse<Contracts.TextLength>(length, true));
        int words = Words(card);
        Assert.InRange(words, (int)(budget * 0.8), (int)(budget * 1.2));
        // Записанные тексты проходят кодовую проверку: проверщик и переписывание не нужны, предложений не удалено.
        Assert.Equal(0, llm.Count(LlmRole.FactVerifier));
        Assert.Equal(length == "detailed" ? card["blocks"]!.AsArray().Count : 1, llm.Count(LlmRole.PersonalizedNarrator));
        Assert.DoesNotContain(card["warnings"].Strings(), w => w.Contains("Удалено предложений"));
        // Каждое предложение — с меткой, метки ушли в factIds: в тексте их нет.
        Assert.DoesNotContain(card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings()), p => p.Contains("[f"));
    }

    [Fact]
    public async Task Legends_None_Zero_High_AtLeastThree()
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        foreach (var id in new[] { "demo:sofia", "demo:palace", "demo:yaroslav" })
        {
            var none = await app.OkAsync("/api/v1/objects/card", Card(id, "detailed", "none"));
            Assert.Equal(0, Legends(none));
            Assert.DoesNotContain(none["blocks"]!.Arr(), b => b["type"].S() == "legends");
        }
        var high = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "detailed", "high"));
        Assert.True(Legends(high) >= 3, $"легенд {Legends(high)}");
        // Легенды — только в блоке «Предания» и с пометкой.
        var legendIds = high["facts"]!.Arr().Where(f => f["kind"].S() == "legend").Select(f => f["id"].S()).ToHashSet();
        foreach (var b in high["blocks"]!.Arr().Where(b => b["factIds"].Strings().Any(legendIds.Contains)))
            Assert.Equal("legends", b["type"].S());
        // У палаты всего 2 предания: «high» даёт сколько есть, без выдумки.
        var palace = await app.OkAsync("/api/v1/objects/card", Card("demo:palace", "detailed", "high"));
        Assert.Equal(2, Legends(palace));
    }

    [Fact]
    public async Task TooShortBlock_IsRewrittenOnce()
    {
        CountingLlm? llm = null;
        // Первый ответ рассказчика: в каждом блоке одно настоящее предложение и выдумки без фактов. После удаления
        // выдумок блок короче 50% цели → одно переписывание (с перечнем ошибок), дальше — только кодовая проверка.
        var truncate = new FaultyLlm(new MockLlmBackend(new DemoData()), LlmRole.PersonalizedNarrator, (json, task) =>
        {
            if (task.Payload["revision"] is not null) return json;
            foreach (var b in json["blocks"]!.AsArray())
                b!["paragraphs"] = new JsonArray(b["paragraphs"]![0]!.GetValue<string>().Split("]. ")[0] + "]. " +
                    "Здесь будто бы бывали драконы и великаны [f999]. Говорят также о подземном городе под храмом [f998].");
            return json;
        });
        await using var app = await GuideTestApp.StartAsync(overrides: Faults.WithLlm(_ => llm = new CountingLlm(truncate)));
        var card = await app.OkAsync("/api/v1/objects/card", Card("demo:sofia", "short", "none"));
        // Текст всех блоков одним вызовом + по одному переписыванию на каждый из двух блоков, не больше.
        var narrator = llm!.Calls.Where(c => c.Role == LlmRole.PersonalizedNarrator).ToList();
        Assert.Equal(3, narrator.Count);
        var rewrites = narrator.Where(c => c.Payload["revision"] is not null).Select(c => c.Payload["revision"]!["blockId"].S()).ToList();
        Assert.Equal(2, rewrites.Distinct().Count());
        Assert.Contains(card["warnings"].Strings(), w => w.Contains("Удалено предложений"));
        Assert.DoesNotContain("драконы", string.Join(" ", card["blocks"]!.Arr().SelectMany(b => b["paragraphs"].Strings())));
        Assert.InRange(Words(card), 112, 168);
    }

    [Fact]
    public void Selection_DatesAndBudgets_AreComputedByCode()
    {
        Assert.Equal(140, FactSelectionStage.Budget(Contracts.TextLength.Short));
        Assert.Equal(300, FactSelectionStage.Budget(Contracts.TextLength.Medium));
        Assert.Equal(620, FactSelectionStage.Budget(Contracts.TextLength.Detailed));
        Assert.Equal("XI век", PipelineText.CenturyLabel(1045, 1050));
        Assert.Equal((1101, 1200), PipelineText.CenturyYears("XII век"));
        Assert.True(PipelineText.Similarity(PipelineText.FactNorm("Собор строился в 1045–1050 годах."), PipelineText.FactNorm("Собор строился в 1045-1050 годах")) > 0.85);
    }

    /// <summary>
    /// Таблица для отчёта: объект × профиль → слова, блоки, легенды, вызовы LLM без кэша и с кэшем.
    /// Пишется в файл, если задан GUIDE_METRICS_OUT (иначе только проверяется).
    /// </summary>
    [Fact]
    public async Task Metrics_Table()
    {
        var sb = new StringBuilder("| Объект | Профиль | Слов / бюджет | Блоков | Легенд | Вызовов LLM без кэша | С кэшем |\n|---|---|---|---|---|---|---|\n");
        foreach (var (id, length, legends, style) in Profiles)
        {
            var (app, llm) = await StartAsync();
            await using var _ = app;
            var card = await app.OkAsync("/api/v1/objects/card", Card(id, length, legends, style));
            int cold = llm.Calls.Count;
            llm.Reset();
            await app.OkAsync("/api/v1/objects/card", Card(id, length, legends, style));
            int warm = llm.Calls.Count;
            Assert.True(warm < cold);
            int budget = FactSelectionStage.Budget(Enum.Parse<Contracts.TextLength>(length, true));
            sb.Append($"| {id} | {length}/{legends}/{style} | {Words(card)} / {budget} | {card["blocks"]!.AsArray().Count} | {Legends(card)} | {cold} | {warm} |\n");
        }
        if (Environment.GetEnvironmentVariable("GUIDE_METRICS_OUT") is { Length: > 0 } path) await File.WriteAllTextAsync(path, sb.ToString());
    }
}
