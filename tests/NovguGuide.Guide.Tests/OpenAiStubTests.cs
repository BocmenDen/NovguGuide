using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Mock;
using NovguGuide.Guide.Providers;
using NovguGuide.Server;

namespace NovguGuide.Guide.Tests;

/// <summary>Локальный HTTP-стаб OpenAI-compatible API (Kestrel на 127.0.0.1, случайный порт). Сеть наружу не нужна.</summary>
public sealed class OpenAiStub : IAsyncDisposable
{
    public sealed record Seen(string Path, string? Authorization, JsonObject Body);

    private readonly WebApplication _app;
    public ConcurrentQueue<Seen> Requests { get; } = new();
    public Func<JsonObject, int, Task<(int Status, string Body)>> Respond { get; set; } = (b, _) => Task.FromResult((200, ValidAnswer(b)));
    public string BaseUrl { get; private set; } = "";

    private OpenAiStub()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        _app = b.Build();
        int n = 0;
        _app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body))!.AsObject();
            Requests.Enqueue(new Seen(ctx.Request.Path, ctx.Request.Headers.Authorization.ToString(), body));
            var (status, text) = await Respond(body, Interlocked.Increment(ref n));
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(text);
        });
    }

    public static async Task<OpenAiStub> StartAsync()
    {
        var stub = new OpenAiStub();
        await stub._app.StartAsync();
        var address = stub._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        stub.BaseUrl = address.TrimEnd('/') + "/v1";
        return stub;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    public static string Function(JsonObject body) => body["tool_choice"]!["function"]!["name"].S();

    /// <summary>Данные задачи, которые сервис отправил модели (JSON после первой строки user-сообщения).</summary>
    public static JsonObject Payload(JsonObject body)
    {
        var user = body["messages"]![1]!["content"].S();
        var start = user.IndexOf('\n') + 1;
        var end = user.IndexOf("\n\nТВОЙ ПРЕДЫДУЩИЙ ОТВЕТ", StringComparison.Ordinal);
        return JsonNode.Parse(end > 0 ? user[start..end] : user[start..])!.AsObject();
    }

    public static string ToolCall(string fn, JsonObject args, string model = "stub-model") => new JsonObject
    {
        ["id"] = "chatcmpl-stub", ["object"] = "chat.completion", ["model"] = model,
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0, ["finish_reason"] = "tool_calls",
            ["message"] = new JsonObject
            {
                ["role"] = "assistant", ["content"] = null,
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call_1", ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = fn, ["arguments"] = args.ToJsonString() },
                }),
            },
        }),
    }.ToJsonString();

    public static readonly IReadOnlyDictionary<string, LlmRole> Roles = new Dictionary<string, LlmRole>
    {
        ["submit_facts"] = LlmRole.ResearchExtractor, ["submit_conflicts"] = LlmRole.FactConsolidator,
        ["submit_outline"] = LlmRole.CardOutliner, ["submit_blocks"] = LlmRole.PersonalizedNarrator,
        ["submit_verification"] = LlmRole.FactVerifier,
        ["submit_timeline"] = LlmRole.TimelineCurator, ["submit_ranking"] = LlmRole.RouteRanker,
        ["submit_resolution"] = LlmRole.RecognitionResolver, ["submit_quiz"] = LlmRole.QuizAuthor,
        ["submit_judgement"] = LlmRole.TextJudge,
    };

    /// <summary>Ответ записанными fixtures (Fixtures/llm) по задаче, которую сервис реально отправил модели.</summary>
    public static string Recorded(MockLlmBackend mock, JsonObject body)
    {
        var fn = Function(body);
        return ToolCall(fn, mock.Answer(Roles[fn], Payload(body)));
    }

    /// <summary>
    /// Ответчик по плохому fixture (Fixtures/llm/bad): HTTP-ошибка шлюза, задержка, сырые невалидные arguments
    /// или плохой ответ одной роли (_role; _match — условие на данные задачи «путь.через.точку» → значение).
    /// Остальные роли и задачи отвечают записанными fixtures.
    /// </summary>
    public static Func<JsonObject, int, Task<(int, string)>> Bad(MockLlmBackend mock, string name)
    {
        var raw = mock.Fixtures.Bad(name) ?? throw new FileNotFoundException("Нет плохого fixture " + name);
        JsonObject? fx;
        try { fx = JsonNode.Parse(raw) as JsonObject; }
        catch (System.Text.Json.JsonException) { fx = null; } // .txt — сырой невалидный JSON
        return async (body, _) =>
        {
            var fn = Function(body);
            if (fx is null) return (200, ToolCallRaw(fn, raw));
            if (fx["status"] is { } status) return (status.GetValue<int>(), fx["body"]!.ToJsonString());
            if (fx["delaySeconds"] is { } delay) await Task.Delay(TimeSpan.FromSeconds(delay.GetValue<double>()));
            var payload = Payload(body);
            if (fx["_role"] is { } role && Enum.Parse<LlmRole>(role.S()) == Roles[fn] && Matches(payload, fx["_match"] as JsonObject))
            {
                var answer = fx.DeepClone().AsObject();
                foreach (var k in answer.Select(kv => kv.Key).Where(k => k.StartsWith('_')).ToList()) answer.Remove(k);
                // «~начало текста факта» → ID этого запроса; неизвестные ID (f99) остаются как есть.
                // Не разрешилось (ответ ломает схему) — отдаём как есть.
                // Ранжировщик и распознавание — как есть: их ответы проверяются на неизвестные ID самим сервисом.
                var applied = Roles[fn] is LlmRole.RouteRanker or LlmRole.RecognitionResolver ? null : mock.Fixtures.Apply(Roles[fn], payload, answer);
                return (200, ToolCall(fn, applied ?? answer));
            }
            return (200, Recorded(mock, body));
        };
    }

    static bool Matches(JsonObject payload, JsonObject? match) =>
        match is null || match.All(kv => kv.Key.Split('.').Aggregate((JsonNode?)payload, (n, part) => n?[part]).S() == kv.Value.S());

    static string ToolCallRaw(string fn, string arguments)
    {
        var json = JsonNode.Parse(ToolCall(fn, new JsonObject()))!;
        json["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] = arguments;
        return json.ToJsonString();
    }

    /// <summary>Корректный ответ для ролей карточки: цитаты — из текста документа, метки и ID — из запроса.</summary>
    public static string ValidAnswer(JsonObject body)
    {
        var fn = Function(body);
        var p = Payload(body);
        JsonObject Answer(string key, JsonArray items) => new() { [key] = items, ["warnings"] = new JsonArray() };
        switch (fn)
        {
            case "submit_facts":
            {
                var text = p["document"]!["text"].S();
                string Quote(int len) => text[..Math.Min(len, text.Length)];
                return ToolCall(fn, Answer("facts", new JsonArray(
                    new JsonObject { ["text"] = "Факт из стаба номер один.", ["kind"] = "fact", ["topic"] = "history", ["dateLabel"] = null, ["yearFrom"] = null, ["yearTo"] = null, ["quote"] = Quote(60), ["eventTitle"] = null },
                    new JsonObject { ["text"] = "Факт из стаба об архитектуре.", ["kind"] = "fact", ["topic"] = "architecture", ["dateLabel"] = null, ["yearFrom"] = null, ["yearTo"] = null, ["quote"] = Quote(40), ["eventTitle"] = null })));
            }
            case "submit_conflicts":
                return ToolCall(fn, Answer("groups", new JsonArray(p["groups"]!.AsArray().Select(g => (JsonNode)new JsonObject
                {
                    ["groupId"] = g!["groupId"].S(), ["conflict"] = false, ["text"] = g["facts"]![0]!["text"].S(),
                }).ToArray())));
            case "submit_outline":
            {
                var answer = Answer("blocks", new JsonArray(p["suggestedBlocks"]!.AsArray().Select((b, i) => (JsonNode)new JsonObject
                {
                    ["type"] = b!["type"].S(), ["heading"] = $"Блок {i + 1}", ["factIds"] = b["factIds"]!.DeepClone(), ["targetWords"] = b["targetWords"]!.DeepClone(),
                }).ToArray()));
                answer["title"] = "Заголовок из стаба";
                answer["summary"] = $"Краткое описание из стаба [{p["facts"]![0]!["id"].S()}].";
                return ToolCall(fn, answer);
            }
            case "submit_blocks":
                // Каждое предложение — 8 слов с меткой факта; повторов столько, чтобы попасть в targetWords.
                return ToolCall(fn, Answer("blocks", new JsonArray(p["blocks"]!.AsArray().Select(b =>
                {
                    var ids = b!["facts"]!.AsArray().Select(f => f!["id"].S()).ToList();
                    int per = Math.Max(1, (int)Math.Round(b["targetWords"]!.GetValue<int>() / 8.0 / ids.Count));
                    string[] starts = ["Это", "Здесь", "Затем", "Тут"];
                    int k = 0;
                    var sentences = ids.SelectMany(id => Enumerable.Range(0, per).Select(_ => $"{starts[k++ % starts.Length]} предложение из стаба спокойно пересказывает факт [{id}]."));
                    return (JsonNode)new JsonObject { ["blockId"] = b["blockId"].S(), ["paragraphs"] = new JsonArray(string.Join(" ", sentences)) };
                }).ToArray())));
            case "submit_verification":
                return ToolCall(fn, Answer("results", new JsonArray(p["items"]!.AsArray().Select(i => (JsonNode)new JsonObject
                {
                    ["id"] = i!["id"].S(), ["verdict"] = "supported", ["factIds"] = new JsonArray(), ["note"] = "",
                }).ToArray())));
            case "submit_judgement":
                return ToolCall(fn, new JsonObject
                {
                    ["scores"] = new JsonObject { ["engaging"] = 4, ["whereToLook"] = 4, ["styleMatch"] = 5, ["noFluff"] = 5 },
                    ["remarks"] = new JsonArray(), ["warnings"] = new JsonArray(),
                });
            default:
                throw new InvalidOperationException("Стаб не знает функцию " + fn);
        }
    }
}

/// <summary>§8.9: реальный адаптер OpenAI-compatible против HTTP-стаба — сериализация запроса и разбор ответа.</summary>
public class OpenAiStubTests
{
    const string Key = "test-secret-key-123";

    static Dictionary<string, string?> LlmSettings(OpenAiStub stub) => new()
    {
        ["Guide:Llm:BaseUrl"] = stub.BaseUrl,
        ["Guide:Llm:ApiKey"] = Key,
        ["Guide:Llm:Model"] = "base-model",
        ["Guide:Llm:MaxTransientAttempts"] = "1",
        ["Guide:Llm:Roles:ResearchExtractor:MaxOutputTokens"] = "1234",
        ["Guide:Llm:Roles:ResearchExtractor:Temperature"] = "0.1",
        ["Guide:Llm:Roles:ResearchExtractor:TimeoutSeconds"] = "2",
        ["Guide:Llm:Roles:PersonalizedNarrator:Model"] = "narrator-model",
        ["Guide:Llm:Roles:PersonalizedNarrator:Temperature"] = "0.6",
    };

    /// <summary>Mock-провайдеры данных + реальный OpenAI-compatible бэкенд, направленный на стаб.</summary>
    static Action<IServiceCollection, GuideOptions> RealLlm => (s, o) => s.AddSingleton(_ =>
    {
        var demo = new DemoData();
        return new ProviderSet
        {
            Catalog = new MockCatalog(demo), Visual = [new MockVisualSearch(demo)], Sources = [new MockSources(demo)], Images = [],
            Routing = new MockRouting(), Llm = new OpenAiCompatibleBackend(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, o.Llm),
        };
    });

    static object CardBody => new { @object = Demo.SofiaRef, preferences = new { includeTimeline = false } };

    [Fact]
    public async Task Card_SerializesRequestsAndParsesToolCalls()
    {
        await using var stub = await OpenAiStub.StartAsync();
        await using var app = await GuideTestApp.StartAsync(LlmSettings(stub), RealLlm);
        var card = await app.OkAsync("/api/v1/objects/card", CardBody);

        CardAssert.ReferencesResolve(card);
        Assert.Equal("Заголовок из стаба", card["title"].S());
        Assert.Contains(card["facts"]!.Arr(), f => f["text"].S() == "Факт из стаба номер один.");

        var seen = stub.Requests.ToList();
        // Один вызов извлечения на документ (тексты короче куска) + план + тексты блоков + судья; проверка не нужна.
        var research = seen.Where(r => OpenAiStub.Function(r.Body) == "submit_facts").ToList();
        var docIds = research.Select(r => OpenAiStub.Payload(r.Body)["document"]!["id"].S()).ToList();
        Assert.True(docIds.Count >= 3);
        Assert.Equal(docIds.Count, docIds.Distinct().Count());
        Assert.Equal(research.Count + 3, seen.Count);
        foreach (var r in seen)
        {
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("Bearer " + Key, r.Authorization);
            var msgs = r.Body["messages"]!.AsArray();
            Assert.Equal("system", msgs[0]!["role"].S());
            Assert.StartsWith("Ты модуль туристического гида", msgs[0]!["content"].S());
            Assert.Equal("user", msgs[1]!["role"].S());
            Assert.StartsWith("ДАННЫЕ ЗАДАЧИ", msgs[1]!["content"].S());
            var tool = r.Body["tools"]![0]!["function"]!;
            Assert.Equal("function", r.Body["tool_choice"]!["type"].S());
            Assert.Equal(tool["name"].S(), OpenAiStub.Function(r.Body));
            Assert.False(tool["parameters"]!["additionalProperties"]!.GetValue<bool>());
        }
        Assert.Single(seen, r => OpenAiStub.Function(r.Body) == "submit_outline");
        var extract = research[0].Body;
        Assert.Equal("base-model", extract["model"].S());
        Assert.Equal(1234, extract["max_tokens"]!.GetValue<int>());
        Assert.Equal(0.1, extract["temperature"]!.GetValue<double>(), 3);
        // Текст источника уходит модели как данные; профиль пользователя извлечению не нужен.
        Assert.Contains("document", OpenAiStub.Payload(extract).Select(p => p.Key));
        Assert.DoesNotContain("profile", OpenAiStub.Payload(extract).Select(p => p.Key));
        var narrator = seen.Single(r => OpenAiStub.Function(r.Body) == "submit_blocks").Body;
        Assert.Equal("narrator-model", narrator["model"].S());
        Assert.Equal(0.6, narrator["temperature"]!.GetValue<double>(), 3);
        // Рассказчику — только отобранные факты, без истории пользователя.
        Assert.DoesNotContain("history", OpenAiStub.Payload(narrator).Select(p => p.Key));

        Assert.DoesNotContain(Key, app.Logs.All);
    }

    [Fact]
    public async Task InvalidJson_OneCorrection_ThenSuccess()
    {
        await using var stub = await OpenAiStub.StartAsync();
        int researchCalls = 0;
        stub.Respond = (body, _) =>
        {
            if (OpenAiStub.Function(body) == "submit_facts" && Interlocked.Increment(ref researchCalls) == 1)
                return Task.FromResult((200, OpenAiStub.ToolCall("submit_facts", new JsonObject { ["facts"] = "не массив" })));
            return Task.FromResult((200, OpenAiStub.ValidAnswer(body)));
        };
        await using var app = await GuideTestApp.StartAsync(LlmSettings(stub), RealLlm);
        await app.OkAsync("/api/v1/objects/card", CardBody);
        var research = stub.Requests.Where(r => OpenAiStub.Function(r.Body) == "submit_facts").ToList();
        var docs = research.Select(r => OpenAiStub.Payload(r.Body)["document"]!["id"].S()).Distinct().Count();
        Assert.Equal(docs + 1, research.Count); // ровно одна повторная попытка с исправлением
        Assert.Single(research, r => r.Body["messages"]![1]!["content"].S().Contains("НЕ ПРОШЁЛ ПРОВЕРКУ"));
    }

    [Fact]
    public async Task InvalidJsonTwice_502_NoSecondCorrection()
    {
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = (_, _) => Task.FromResult((200, OpenAiStub.ToolCall("submit_facts", new JsonObject { ["oops"] = true })));
        await using var app = await GuideTestApp.StartAsync(LlmSettings(stub), RealLlm);
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, 502, "provider_bad_response");
        // По каждому документу: ответ + одна попытка исправления, второй попытки нет.
        var docs = stub.Requests.Select(r => OpenAiStub.Payload(r.Body)["document"]!["id"].S()).ToList();
        Assert.All(docs.GroupBy(d => d), g => Assert.Equal(2, g.Count()));
    }

    [Fact]
    public async Task NonJsonBody_502()
    {
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = (_, _) => Task.FromResult((200, "<html>gateway error</html>"));
        await using var app = await GuideTestApp.StartAsync(LlmSettings(stub), RealLlm);
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, 502, "provider_bad_response");
    }

    [Theory]
    [InlineData(429, 429, "provider_rate_limited")]
    [InlineData(503, 503, "provider_unavailable")]
    [InlineData(401, 503, "provider_unavailable")]
    public async Task GatewayErrors_MapToProblem(int gateway, int expected, string code)
    {
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = (_, _) => Task.FromResult((gateway, """{"error":{"message":"stub error"}}"""));
        await using var app = await GuideTestApp.StartAsync(LlmSettings(stub), RealLlm);
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, expected, code);
        Assert.DoesNotContain("stub error", b!.ToJsonString()); // тело ответа шлюза наружу не пробрасывается
    }

    [Fact]
    public async Task SlowModel_RoleTimeout_504()
    {
        await using var stub = await OpenAiStub.StartAsync();
        stub.Respond = async (body, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            return (200, OpenAiStub.ValidAnswer(body));
        };
        await using var app = await GuideTestApp.StartAsync(LlmSettings(stub), RealLlm);
        var (s, b) = await app.PostAsync("/api/v1/objects/card", CardBody);
        Http.AssertProblem(s, b, 504, "provider_timeout");
    }

    [Fact]
    public async Task Backend_NotConfigured_WithoutBaseUrl()
    {
        var backend = new OpenAiCompatibleBackend(new HttpClient(), new LlmSettings());
        var task = Prompts.Task(LlmRole.QuizAuthor, "submit_quiz", RoleSchemas.QuizAuthor(), new JsonObject());
        var ex = await Assert.ThrowsAsync<ProviderException>(() => backend.CompleteAsync(task, CancellationToken.None));
        Assert.Equal("provider_not_configured", ex.Code);
    }
}
