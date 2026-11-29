using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NovguGuide.Server;

namespace NovguGuide.Guide.Tests;

/// <summary>
/// Метрики вызовов модели (заголовки X-Guide-*, блок diagnostics, лог) и эмулятор нестабильного провайдера.
/// Всё без сети и без задержек: эмулятор — HttpMessageHandler в процессе, реальный провайдер не вызывается.
/// </summary>
public class LlmMetricsTests
{
    const string CardPath = "/api/v1/objects/card";

    static async Task<(HttpResponseMessage Resp, JsonNode? Body)> PostAsync(GuideTestApp app, string path, JsonNode body)
    {
        var resp = await app.Client.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        return (resp, await Http.ReadAsync(resp));
    }

    static long Header(HttpResponseMessage resp, string name) => long.Parse(resp.Headers.GetValues(name).Single());

    /// <summary>Эмулятор без задержек: заданные доли сбоев, пауза перед повтором 0, у ролей запасные модели.</summary>
    static Dictionary<string, string?> Emulated(double timeout = 0, double r429 = 0, double r5xx = 0, double invalid = 0, int seed = 7) => new()
    {
        ["Guide:MockLlm:Http"] = "true",
        ["Guide:MockLlm:TimeoutRate"] = timeout.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Guide:MockLlm:Rate429"] = r429.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Guide:MockLlm:Rate5xx"] = r5xx.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Guide:MockLlm:InvalidJsonRate"] = invalid.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Guide:MockLlm:Seed"] = seed.ToString(),
        ["Guide:Llm:Model"] = "gpt-oss-20b",
        ["Guide:Llm:FallbackModels:0"] = "gpt-oss-120b",
        ["Guide:Llm:MinRetryDelaySeconds"] = "0",
        ["Guide:Llm:MaxRetryDelaySeconds"] = "0",
        ["Guide:Llm:Roles:CardOutliner:Model"] = "gpt-oss-120b",
        ["Guide:Llm:Roles:CardOutliner:FallbackModels:0"] = "gpt-oss-20b",
        ["Guide:Llm:Roles:PersonalizedNarrator:Model"] = "gpt-oss-120b",
        ["Guide:Llm:Roles:PersonalizedNarrator:FallbackModels:0"] = "gpt-oss-20b",
    };

    [Fact]
    public async Task Headers_ArePresent_AndMatchCalls()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (resp, body) = await PostAsync(app, CardPath, PipelineTests.Card("demo:sofia", "short", "none"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.InRange(Header(resp, LlmMetricsMiddleware.CallsHeader), 3, 20); // извлечение + сведение + план + текст
        Assert.True(Header(resp, LlmMetricsMiddleware.LlmMsHeader) >= 0);
        Assert.True(Header(resp, LlmMetricsMiddleware.TotalMsHeader) >= 0);
        Assert.Null(body!["diagnostics"]); // по умолчанию блока нет

        // Второй запрос: факты из кэша — вызовов меньше, счётчик на запрос, а не на сервер.
        var (again, _) = await PostAsync(app, CardPath, PipelineTests.Card("demo:sofia", "short", "none"));
        Assert.True(Header(again, LlmMetricsMiddleware.CallsHeader) < Header(resp, LlmMetricsMiddleware.CallsHeader));

        // Без вызовов модели — нули, но заголовки есть.
        var health = await app.Client.GetAsync("/health/live");
        Assert.Equal(0, Header(health, LlmMetricsMiddleware.CallsHeader));
    }

    [Fact]
    public async Task Diagnostics_ByQuery_HasStageTable()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (resp, body) = await PostAsync(app, CardPath + "?diagnostics=true", PipelineTests.Card("demo:sofia", "medium", "medium"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var d = body!["diagnostics"]!;
        Assert.Equal(Header(resp, LlmMetricsMiddleware.CallsHeader), d["llmCalls"]!.GetValue<int>());
        Assert.Equal(Header(resp, LlmMetricsMiddleware.LlmMsHeader), d["llmMs"]!.GetValue<long>());
        var stages = d["stages"]!.AsArray().Select(s => s!["stage"]!.GetValue<string>()).ToList();
        Assert.Contains("extract", stages);
        Assert.Contains("outline", stages);
        Assert.Contains("write", stages);
        Assert.All(d["calls"]!.AsArray(), c => Assert.Equal("ok", c!["status"]!.GetValue<string>()));
        Assert.NotNull(body["blocks"]); // карточка не потерялась
    }

    [Fact]
    public async Task Diagnostics_BySetting_AndLogHasNoPrompts()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Diagnostics:Enabled"] = "true" });
        var (_, body) = await PostAsync(app, CardPath, PipelineTests.Card("demo:sofia", "short", "none"));
        Assert.NotNull(body!["diagnostics"]);
        var summary = app.Logs.Lines.Where(l => l.Contains("LLM summary")).ToList();
        Assert.NotEmpty(summary);
        Assert.Contains(summary, l => l.Contains("extract×"));
        // Ни текста задач, ни промптов, ни фрагментов источников.
        Assert.DoesNotContain(app.Logs.Lines, l => l.Contains("ДАННЫЕ ЗАДАЧИ") || l.Contains("Софийск"));
    }

    [Fact]
    public async Task Emulator_NoFaults_GoesThroughHttpAdapter_WithModelsAndTokens()
    {
        await using var app = await GuideTestApp.StartAsync(Emulated());
        var (resp, body) = await PostAsync(app, CardPath + "?diagnostics=true", PipelineTests.Card("demo:sofia", "short", "none"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var calls = body!["diagnostics"]!["calls"]!.AsArray();
        Assert.Contains(calls, c => c!["role"]!.GetValue<string>() == "ResearchExtractor" && c["model"]!.GetValue<string>() == "gpt-oss-20b");
        Assert.Contains(calls, c => c!["role"]!.GetValue<string>() == "PersonalizedNarrator" && c["model"]!.GetValue<string>() == "gpt-oss-120b");
        Assert.All(calls, c => Assert.True(c!["attempts"]![0]!["promptTokens"]!.GetValue<int>() > 0));
        Assert.Equal(0, body["diagnostics"]!["retries"]!.GetValue<int>());
    }

    [Fact]
    public async Task Emulator_JsonSchemaMode_UsesResponseFormat()
    {
        var settings = Emulated();
        settings["Guide:Llm:StructuredOutput"] = "JsonSchema";
        await using var app = await GuideTestApp.StartAsync(settings);
        var (resp, body) = await PostAsync(app, CardPath + "?diagnostics=true", PipelineTests.Card("demo:sofia", "short", "none"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(2, body!["blocks"]!.AsArray().Count);
        Assert.Equal(0, body["diagnostics"]!["retries"]!.GetValue<int>());
    }

    [Fact]
    public async Task Emulator_Faults_ProduceRetriesAndFallbacks_Deterministically()
    {
        async Task<(HttpStatusCode, List<string>, JsonNode)> RunAsync()
        {
            await using var app = await GuideTestApp.StartAsync(Emulated(timeout: 0.15, r429: 0.1, r5xx: 0.1, invalid: 0.1, seed: 11));
            var (resp, body) = await PostAsync(app, CardPath + "?diagnostics=true", PipelineTests.Card("demo:sofia", "detailed", "high"));
            // Вызовы идут параллельно — сравниваем набор «роль: статусы попыток», а не порядок.
            var sig = body!["diagnostics"]!["calls"]!.AsArray()
                .Select(c => c!["role"]!.GetValue<string>() + ":" + string.Join("/", c["attempts"]!.AsArray().Select(a => a!["model"] + "=" + a["status"])))
                .Order(StringComparer.Ordinal).ToList();
            return (resp.StatusCode, sig, body["diagnostics"]!);
        }

        var (status1, sig1, d) = await RunAsync();
        var (status2, sig2, _) = await RunAsync();
        Assert.Equal(status1, status2);
        Assert.Equal(sig1, sig2);
        Assert.True(d["retries"]!.GetValue<int>() > 0, d.ToJsonString());
        Assert.True(d["fallbacks"]!.GetValue<int>() > 0, d.ToJsonString());
        var statuses = d["calls"]!.AsArray().SelectMany(c => c!["attempts"]!.AsArray().Select(a => a!["status"]!.GetValue<string>())).ToHashSet();
        Assert.Contains("timeout", statuses);
        Assert.Contains("ok", statuses);
    }

    [Fact]
    public async Task Emulator_InvalidJson_IsCorrected_AndMarked()
    {
        await using var app = await GuideTestApp.StartAsync(Emulated(invalid: 0.5, seed: 3));
        var (resp, body) = await PostAsync(app, CardPath + "?diagnostics=true", PipelineTests.Card("demo:sofia", "short", "none"));
        var attempts = body!["diagnostics"]!["calls"]!.AsArray().SelectMany(c => c!["attempts"]!.AsArray()).ToList();
        Assert.Contains(attempts, a => a!["status"]!.GetValue<string>() == "invalid_json");
        // Исправление после битого JSON — вторая попытка той же модели.
        Assert.Contains(body["diagnostics"]!["calls"]!.AsArray(), c =>
            c!["attempts"]!.AsArray().Count >= 2 && c["attempts"]![0]!["status"]!.GetValue<string>() == "invalid_json");
        Assert.True(resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadGateway, $"{(int)resp.StatusCode}");
    }

    [Fact]
    public async Task Emulator_AllTimeouts_FallbackThenProblem_WithHeaders()
    {
        await using var app = await GuideTestApp.StartAsync(Emulated(timeout: 1.0));
        var (resp, body) = await PostAsync(app, CardPath + "?diagnostics=true", PipelineTests.Card("demo:sofia", "short", "none"));
        Assert.False(resp.IsSuccessStatusCode);
        Assert.True(Header(resp, LlmMetricsMiddleware.CallsHeader) >= 1);
        var calls = body!["diagnostics"]!["calls"]!.AsArray();
        Assert.All(calls, c => Assert.Equal("timeout", c!["status"]!.GetValue<string>()));
        // Каждый вызов: основная модель → запасная → повторы; запасная модель отмечена.
        Assert.All(calls, c => Assert.Contains(c!["attempts"]!.AsArray(), a => a!["fallback"]!.GetValue<bool>()));
    }
}
