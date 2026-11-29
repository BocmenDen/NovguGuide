using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Mock;

/// <summary>
/// Эмулятор нестабильного OpenAI-совместимого шлюза для mock-режима. Это <see cref="HttpMessageHandler"/> без сети:
/// запрос <c>/chat/completions</c> разбирается, ответ берётся из записанных fixtures (<see cref="MockLlmBackend.Answer"/>),
/// а задержка и сбой выбираются псевдослучайно по <c>MockLlm:Seed</c>. Так через эмулятор проходит настоящий
/// <c>OpenAiCompatibleBackend</c> → <c>LlmClient</c> со всеми повторами, запасными моделями и исправлением JSON.
/// Реальный провайдер не вызывается; токены в <c>usage</c> — грубая оценка (символы / 3), а не счёт провайдера.
/// </summary>
public sealed class UnstableLlmHandler(MockLlmBackend mock, MockLlmSettings settings) : HttpMessageHandler
{
    /// <summary>Адрес-заглушка: домен <c>.invalid</c> не резолвится, запросы никогда не уходят в сеть.</summary>
    public const string BaseUrl = "http://mock-llm.invalid/v1";

    public static readonly IReadOnlyDictionary<string, LlmRole> Roles = new Dictionary<string, LlmRole>
    {
        ["submit_facts"] = LlmRole.ResearchExtractor, ["submit_conflicts"] = LlmRole.FactConsolidator,
        ["submit_outline"] = LlmRole.CardOutliner, ["submit_blocks"] = LlmRole.PersonalizedNarrator,
        ["submit_verification"] = LlmRole.FactVerifier,
        ["submit_timeline"] = LlmRole.TimelineCurator, ["submit_ranking"] = LlmRole.RouteRanker,
        ["submit_resolution"] = LlmRole.RecognitionResolver, ["submit_quiz"] = LlmRole.QuizAuthor,
        ["submit_judgement"] = LlmRole.TextJudge,
    };

    /// <summary>Что эмулятор решил для запроса (для тестов).</summary>
    public enum Outcome { Ok, Timeout, Http429, Http5xx, InvalidJson }

    readonly ConcurrentDictionary<string, int> _seen = new();
    public ConcurrentQueue<(string Model, string Function, Outcome Outcome, int DelayMs)> Log { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var text = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
        var body = JsonNode.Parse(text)!.AsObject();
        var model = body["model"]?.GetValue<string>() ?? "mock";
        var fn = body["tool_choice"]?["function"]?["name"]?.GetValue<string>()
            ?? body["response_format"]?["json_schema"]?["name"]?.GetValue<string>() ?? "";
        bool jsonMode = body["response_format"] is not null;

        // Детерминированно: seed + хеш тела (в нём модель и текст задачи) + номер повтора такого же тела.
        var key = Hash(text);
        var n = _seen.AddOrUpdate(key, 1, (_, v) => v + 1);
        var rng = new Random(StableInt(Hash($"{settings.Seed}|{key}|{n}")));
        int min = Math.Max(0, settings.LatencyMsMin), max = Math.Max(min, settings.LatencyMsMax);
        int latency = min + rng.Next(max - min + 1);
        double roll = rng.NextDouble();

        var outcome = Outcome.Ok;
        double edge = settings.TimeoutRate;
        if (roll < edge) outcome = Outcome.Timeout;
        else if (roll < (edge += settings.Rate429)) outcome = Outcome.Http429;
        else if (roll < (edge += settings.Rate5xx)) outcome = Outcome.Http5xx;
        else if (roll < (edge += settings.InvalidJsonRate)) outcome = Outcome.InvalidJson;

        int delay = outcome switch
        {
            Outcome.Timeout => max,            // шлюз ждал до своего предела и сдался
            Outcome.Http429 => Math.Min(latency, 300), // отказ по частоте приходит быстро
            Outcome.Http5xx => latency / 2,
            _ => latency,
        };
        Log.Enqueue((model, fn, outcome, delay));
        if (delay > 0) await Task.Delay(delay, ct);

        return outcome switch
        {
            Outcome.Timeout => Error(HttpStatusCode.GatewayTimeout, "emulated: upstream model did not answer in time"),
            Outcome.Http429 => Error(HttpStatusCode.TooManyRequests, "emulated: rate limited"),
            Outcome.Http5xx => Error(HttpStatusCode.ServiceUnavailable, "emulated: upstream temporarily unavailable"),
            _ => Answer(body, text, model, fn, outcome == Outcome.InvalidJson, jsonMode),
        };
    }

    HttpResponseMessage Answer(JsonObject body, string text, string model, string fn, bool broken, bool jsonMode)
    {
        if (!Roles.TryGetValue(fn, out var role))
            return Error(HttpStatusCode.BadRequest, "emulated: unknown function");
        var args = mock.Answer(role, Payload(body)).ToJsonString();
        if (broken) args = args[..Math.Max(1, args.Length / 2)]; // обрезанный JSON, как при оборванном ответе
        var json = new JsonObject
        {
            ["id"] = "chatcmpl-emulated", ["object"] = "chat.completion", ["model"] = model,
            ["choices"] = new JsonArray(jsonMode
            ? new JsonObject
            {
                ["index"] = 0, ["finish_reason"] = "stop",
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = args },
            }
            : new JsonObject
            {
                ["index"] = 0, ["finish_reason"] = "tool_calls",
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant", ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "call_1", ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = fn, ["arguments"] = args },
                    }),
                },
            }),
            // Оценка эмулятора, не счёт провайдера.
            ["usage"] = new JsonObject { ["prompt_tokens"] = text.Length / 3, ["completion_tokens"] = args.Length / 3 },
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    /// <summary>Данные задачи: JSON после первой строки user-сообщения (без хвоста с просьбой исправить ответ).</summary>
    static JsonObject Payload(JsonObject body)
    {
        var user = body["messages"]![1]!["content"]!.GetValue<string>();
        var start = user.IndexOf('\n') + 1;
        var end = user.IndexOf("\n\nТВОЙ ПРЕДЫДУЩИЙ ОТВЕТ", StringComparison.Ordinal);
        return JsonNode.Parse(end > 0 ? user[start..end] : user[start..])!.AsObject();
    }

    static HttpResponseMessage Error(HttpStatusCode code, string message) => new(code)
    {
        Content = new StringContent(new JsonObject { ["error"] = new JsonObject { ["message"] = message } }.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static int StableInt(string hex) => (int)(Convert.ToUInt32(hex[..8], 16) & 0x7FFFFFFF);
}
