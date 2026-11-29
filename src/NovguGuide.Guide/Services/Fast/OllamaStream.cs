using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>Счётчики одного потокового вызова модели.</summary>
public sealed class LlmStreamStats
{
    public int? PromptTokens { get; set; }
    public int? OutputTokens { get; set; }
    public string? DoneReason { get; set; }
    public double PromptSeconds { get; set; }
    public double OutputSeconds { get; set; }
    public int ThinkingChars { get; set; }
    /// <summary>Токены рассуждений облачной модели (total − prompt − completion), если провайдер их сообщает.</summary>
    public int? ReasoningTokens { get; set; }
    /// <summary>Код ошибки, присланной облаком посреди потока (например 503 — перегрузка).</summary>
    public string? StreamError { get; set; }
    public double? FirstTokenAt { get; set; }
}

/// <summary>
/// Потоковый вызов локальной модели через нативный API Ollama (<c>/api/chat</c>, NDJSON):
/// текст отдаётся кусками по мере генерации; «раздумье» gpt-oss (think=low) считается отдельно.
/// </summary>
public sealed class OllamaStream(HttpClient http, string baseUrl)
{
    public const string Name = "ollama";

    public async Task<LlmStreamStats> ChatAsync(string model, object think, string system, string user, int numCtx, int numPredict, double temperature,
        Action<string> onPiece, Func<double> clock, int timeoutSeconds, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["stream"] = true, ["keep_alive"] = "30m",
            ["think"] = think switch { bool b => JsonValue.Create(b), string s => JsonValue.Create(s), _ => JsonValue.Create(false) },
            ["options"] = new JsonObject { ["num_ctx"] = numCtx, ["num_predict"] = numPredict, ["temperature"] = temperature },
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system }, new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var stats = new LlmStreamStats();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/chat") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!resp.IsSuccessStatusCode) throw ProviderException.Unavailable(Name, $"{Name} вернул {(int)resp.StatusCode}.");
            await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Length == 0) continue;
                JsonNode? d;
                try { d = JsonNode.Parse(line); } catch (JsonException) { continue; }
                var msg = d?["message"];
                if (msg?["thinking"]?.GetValue<string>() is { Length: > 0 } th) stats.ThinkingChars += th.Length;
                if (msg?["content"]?.GetValue<string>() is { Length: > 0 } piece)
                {
                    stats.FirstTokenAt ??= Math.Round(clock(), 2);
                    onPiece(piece);
                }
                if (d?["done"]?.GetValue<bool>() == true)
                {
                    stats.PromptTokens = d["prompt_eval_count"]?.GetValue<int>();
                    stats.OutputTokens = d["eval_count"]?.GetValue<int>();
                    stats.DoneReason = d["done_reason"]?.GetValue<string>();
                    stats.PromptSeconds = Math.Round((d["prompt_eval_duration"]?.GetValue<long>() ?? 0) / 1e9, 1);
                    stats.OutputSeconds = Math.Round((d["eval_duration"]?.GetValue<long>() ?? 0) / 1e9, 1);
                }
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw ProviderException.Timeout(Name, $"{Name} не ответил за {timeoutSeconds} с.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw ProviderException.Unavailable(Name, $"{Name} недоступен.", ex);
        }
        return stats;
    }
}
