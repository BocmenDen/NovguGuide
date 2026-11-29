using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Server;
using SkiaSharp;

namespace NovguGuide.Guide.Tests;

/// <summary>Сервер в памяти (TestServer) с собственной конфигурацией и сбором логов. Сеть не используется.</summary>
public sealed class GuideTestApp : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public required HttpClient Client { get; init; }
    public required LogCollector Logs { get; init; }

    public static async Task<GuideTestApp> StartAsync(IDictionary<string, string?>? settings = null, Action<IServiceCollection, GuideOptions>? overrides = null)
    {
        var logs = new LogCollector();
        var config = new Dictionary<string, string?>
        {
            ["Guide:Mode"] = "Mock",
            ["Guide:Limits:RequestsPerMinute"] = "100000",
        };
        if (settings is not null) foreach (var kv in settings) config[kv.Key] = kv.Value;
        // Окружение Test: user-secrets разработчика не подгружаются.
        var app = GuideHost.Build(["--environment=Test"], b =>
        {
            b.WebHost.UseTestServer();
            b.Configuration.AddInMemoryCollection(config);
            b.Logging.ClearProviders();
            b.Logging.SetMinimumLevel(LogLevel.Trace);
            b.Logging.AddProvider(logs);
        }, overrides);
        await app.StartAsync();
        return new GuideTestApp { App = app, Client = app.GetTestClient(), Logs = logs };
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }

    public Task<(HttpStatusCode Status, JsonNode? Body)> PostAsync(string path, object body, CancellationToken ct = default) =>
        Http.PostJsonAsync(Client, path, body, ct);

    public async Task<JsonNode> OkAsync(string path, object body)
    {
        var (status, json) = await PostAsync(path, body);
        Assert.True(status == HttpStatusCode.OK, $"{path}: {(int)status} {json?.ToJsonString()}");
        return json!;
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body)> RecognizeAsync(byte[] photo, object? context, string fileName = "photo.jpg", string mime = "image/jpeg")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(photo);
        file.Headers.ContentType = new MediaTypeHeaderValue(mime);
        form.Add(file, "photo", fileName);
        if (context is not null) form.Add(new StringContent(JsonSerializer.Serialize(context, GuideJson.Options), Encoding.UTF8), "context");
        using var resp = await Client.PostAsync("/api/v1/objects/recognize", form);
        return (resp.StatusCode, await Http.ReadAsync(resp));
    }
}

public static class Http
{
    public static async Task<(HttpStatusCode, JsonNode?)> PostJsonAsync(HttpClient client, string path, object body, CancellationToken ct = default)
    {
        var text = body is string s ? s : body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body, GuideJson.Options);
        using var content = new StringContent(text, Encoding.UTF8, "application/json");
        using var resp = await client.PostAsync(path, content, ct);
        return (resp.StatusCode, await ReadAsync(resp));
    }

    public static async Task<JsonNode?> ReadAsync(HttpResponseMessage resp)
    {
        var text = await resp.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    /// <summary>Problem Details: статус, код, traceId — и никаких stack trace.</summary>
    public static void AssertProblem(HttpStatusCode actual, JsonNode? body, int status, string code)
    {
        Assert.True((int)actual == status, $"ожидался {status}, получено {(int)actual}: {body?.ToJsonString()}");
        Assert.NotNull(body);
        Assert.Equal(code, body!["code"]!.GetValue<string>());
        Assert.Equal(status, body["status"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(body["traceId"]?.GetValue<string>()));
        Assert.DoesNotContain("   at ", body.ToJsonString());
    }
}

/// <summary>Демо-точки и фото. Координаты — демонстрационные (fixtures), не результаты геопоиска.</summary>
public static class Demo
{
    public static readonly GeoPoint Sofia = new(58.52218, 31.27598);
    public static readonly GeoPoint Center = new(58.52, 31.28);
    public const string SofiaColor = "#c83232", PalaceColor = "#3264c8", MillenniumColor = "#32b432", AmbiguousColor = "#404040", UnknownColor = "#000000";

    public static object SofiaRef => new { id = "demo:sofia", name = "Софийский собор" };

    /// <summary>Однотонное фото: mock визуального поиска сопоставляет средний цвет с demoPhotoColor.</summary>
    public static byte[] Photo(string hex, int w = 96, int h = 64, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var bmp = new SKBitmap(w, h);
        using (var c = new SKCanvas(bmp)) c.Clear(SKColor.Parse(hex));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, 90);
        return data.ToArray();
    }

    /// <summary>JPEG с вставленным APP1 Exif-сегментом (минимальный TIFF-заголовок).</summary>
    public static byte[] PhotoWithExif(string hex)
    {
        var jpeg = Photo(hex);
        byte[] app1 = [0xFF, 0xE1, 0x00, 0x10, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'I', (byte)'I', 0x2A, 0, 8, 0, 0, 0];
        return [.. jpeg[..2], .. app1, .. jpeg[2..]];
    }

    public static JsonObject ExampleContext() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "example-context.json")))!.AsObject();
}

/// <summary>Сбор всех логов приложения (уровень Trace) для проверки отсутствия секретов и персональных данных.</summary>
public sealed class LogCollector : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string category) => new L(this, category);
    public void Dispose() { }
    public string All => string.Join("\n", Lines);

    sealed class L(LogCollector owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            owner.Lines.Enqueue($"[scope] {state}");
            return null;
        }
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}

public static class JsonExt
{
    /// <summary>Предупреждения пользователю + служебные заметки из блока diagnostics (запрос с ?diagnostics=true).</summary>
    public static IEnumerable<string> AllNotes(this JsonNode? r) =>
        r?["warnings"].Strings().Concat(r["diagnostics"]?["service"]?["notes"]?.AsArray().Select(n => n!.GetValue<string>()) ?? []) ?? [];

    public static string S(this JsonNode? n) => n!.GetValue<string>();
    public static IEnumerable<JsonNode> Arr(this JsonNode? n) => n!.AsArray().Select(x => x!);
    public static List<string> Strings(this JsonNode? n) => n!.AsArray().Select(x => x!.GetValue<string>()).ToList();
}
