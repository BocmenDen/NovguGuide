using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using NovguGuide.Core.Models;
using NovguGuide.Core.Services;

// Консольная проверка цепочки без телефона:
//   dotnet run --project src/NovguGuide.Cli -- --models   (список моделей LLM)
//   dotnet run --project src/NovguGuide.Cli -- photo.jpg [--lat 58.5222 --lon 31.2760] [--secrets secrets.json] [--no-llm]
//   … --style guide|story|kids|chronicle|brief  --detail short|medium|long
//   … --name "Софийский собор"   — не вызывать платный поиск по фото, сразу в LLM
// Ответы поиска по фото кэшируются в samples/.cache по хэшу снимка (повторный прогон бесплатный).
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length == 0)
{
    Console.WriteLine("Использование: NovguGuide.Cli <фото.jpg> [--lat N --lon N] [--secrets путь] [--no-llm]");
    return 1;
}

string photoPath = args[0];
string secretsPath = Opt("--secrets") ?? FindUp("secrets.json") ?? "secrets.json";
GeoPoint? location = Opt("--lat") is { } lat && Opt("--lon") is { } lon
    ? new GeoPoint(double.Parse(lat, CultureInfo.InvariantCulture), double.Parse(lon, CultureInfo.InvariantCulture))
    : null;

if (!File.Exists(secretsPath))
{
    Console.Error.WriteLine($"Нет файла {secretsPath}. Скопируйте secrets.example.json → secrets.json и заполните.");
    return 2;
}
var options = GuideOptions.Load(secretsPath);
var problems = options.Validate().ToList();
if (problems.Count > 0) { problems.ForEach(Console.Error.WriteLine); return 2; }

var json = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

if (args.Contains("--models"))
{
    // GET {base}/models — у шлюза Orbit в расширении orbit.caps видно, какие модели умеют tools.
    using var req = new HttpRequestMessage(HttpMethod.Get, options.LlmBaseUrl.TrimEnd('/') + "/models");
    req.Headers.Authorization = new("Bearer", options.LlmApiKey);
    using var resp = await http.SendAsync(req);
    var body = await resp.Content.ReadAsStringAsync();
    if (!resp.IsSuccessStatusCode) { Console.Error.WriteLine($"{(int)resp.StatusCode} {body}"); return 3; }
    foreach (var m in System.Text.Json.Nodes.JsonNode.Parse(body)?["data"]?.AsArray() ?? [])
        Console.WriteLine($"{m?["id"],-40} free={m?["orbit"]?["free"]} caps={m?["orbit"]?["caps"]?.ToJsonString()}");
    return 0;
}

var photo = await File.ReadAllBytesAsync(photoPath);
var cacheDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(photoPath))!, ".cache");

if (args.Contains("--no-llm"))
{
    var recognizer = new ImageRecognitionService(http, options) { CacheDirectory = cacheDir };
    recognizer.Log += Console.WriteLine;
    var rec = await recognizer.RecognizeAsync(photo, location);
    Console.WriteLine(rec.ToPromptText(20));
    return 0;
}

var pipeline = new GuidePipeline(options, http) { RecognitionCacheDirectory = cacheDir, MultiStage = !args.Contains("--agent") };
pipeline.Log += s => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");
var sw = System.Diagnostics.Stopwatch.StartNew();
var (recognition, card) = await pipeline.RunAsync(photo, location, knownName: Opt("--name"),
    story: new StoryOptions(StoryStyle.Get(Opt("--style")), StoryDetail.Get(Opt("--detail"))));

Console.WriteLine();
Console.WriteLine(recognition.ToPromptText());
Console.WriteLine();
var cardJson = JsonSerializer.Serialize(card, json);
Console.WriteLine(cardJson);
var outPath = Path.ChangeExtension(photoPath, ".card.json");
await File.WriteAllTextAsync(outPath, cardJson);
Console.WriteLine($"\nГотово за {sw.Elapsed.TotalSeconds:F0} с, карточка сохранена в {outPath}");
return 0;

string? Opt(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static string? FindUp(string file)
{
    for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir != null; dir = dir.Parent)
    {
        var p = Path.Combine(dir.FullName, file);
        if (File.Exists(p)) return p;
    }
    return null;
}
