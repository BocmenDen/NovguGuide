// Пример: получение контента карточки объекта на NovguGuide.Sdk.
//
//   dotnet run --project src/NovguGuide.Sdk.Example -- --name "Софийский собор" [--lat 58.5222 --lon 31.2760]
//   dotnet run --project src/NovguGuide.Sdk.Example -- --photo samples/sofia.jpg --lat 58.5220 --lon 31.2760
//   dotnet run --project src/NovguGuide.Sdk.Example -- --name "Часозвоня" --agent      (режим «агент с функциями»)
//   общие ключи: [--config secrets.json] [--out card.json]
//
// Ключи берутся только из файла конфигурации (по умолчанию secrets.json рядом с текущей папкой).

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using NovguGuide.Sdk;
using NovguGuide.Sdk.Example;
using NovguGuide.Sdk.Llm;
using NovguGuide.Sdk.Yandex;

Console.OutputEncoding = System.Text.Encoding.UTF8;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
double? Num(string name) => Arg(name) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : null;

var configPath = Arg("--config") ?? "secrets.json";
if (!File.Exists(configPath))
{
    Console.Error.WriteLine($"Нет файла конфигурации {configPath}. Скопируйте secrets.example.json → secrets.json и впишите ключи.");
    return 2;
}
var config = NovguGuideConfig.Load(configPath);
var name = Arg("--name");
var photoPath = Arg("--photo");
double? lat = Num("--lat"), lon = Num("--lon");
if (name is null && photoPath is null)
{
    Console.Error.WriteLine("Укажите --name \"Название объекта\" или --photo путь_к_фото.jpg");
    return 2;
}
var problems = config.Validate(needYandex: name is null).ToList();
if (problems.Count > 0) { Console.Error.WriteLine(string.Join("\n", problems)); return 2; }

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
var llm = new LlmClient(http, config.Llm);
llm.Log += s => Console.WriteLine("  llm: " + s);
var sources = new OpenSources(http, config.Sources.TavilyApiKey);
var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));

// --- 1. Распознавание (если задано фото) ---
if (name is null)
{
    var yandex = new YandexSearchClient(http, config.Yandex);
    var hits = await yandex.SearchByImageAsync(await File.ReadAllBytesAsync(photoPath!), cts.Token);
    Console.WriteLine($"Поиск по изображению: {hits.Count} страниц");
    foreach (var h in hits.Take(5)) Console.WriteLine($"  - {h.PageTitle} ({h.Host})");
    var best = Recognition.Best(hits, lat, lon);
    if (best is null) { Console.Error.WriteLine("Объект не найден в справочнике."); return 1; }
    name = best.Value.Landmark.Name;
    lat ??= best.Value.Landmark.Lat; lon ??= best.Value.Landmark.Lon;
    Console.WriteLine($"Распознано: {name} (оценка {best.Value.Score:F1})");
}
var lm = Recognition.Landmarks.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
lat ??= lm?.Lat ?? 58.5215; lon ??= lm?.Lon ?? 31.2757;

// --- 2. Исторические фото рядом (PastVu) ---
List<HistoricalPhoto> photos = [];
try
{
    var key = name.Split(' ')[0].ToLowerInvariant()[..Math.Min(6, name.Split(' ')[0].Length)];
    photos = (await sources.PastVuAsync(lat.Value, lon.Value, 40, cts.Token))
        .Where(p => p.Title.Contains(key, StringComparison.OrdinalIgnoreCase)).GroupBy(p => p.Year / 10).Select(g => g.First()).Take(12).ToList();
    Console.WriteLine($"PastVu: подходящих снимков {photos.Count}");
}
catch (Exception ex) { Console.WriteLine("PastVu недоступен: " + ex.Message); }

// --- 3. Контент ---
var sw = System.Diagnostics.Stopwatch.StartNew();
JsonNode cardJson;
if (args.Contains("--agent"))
{
    // Режим агента: модель сама вызывает функции поиска (цикл tools → результат → модель).
    LlmFunction[] tools =
    [
        new() { Name = "wiki_search", Description = "Поиск статей русской Википедии. Возвращает названия и фрагменты.",
            Parameters = JsonNode.Parse("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""")!.AsObject(),
            Handler = (a, ct) => sources.WikiSearchAsync(a["query"]!.GetValue<string>(), ct) },
        new() { Name = "wiki_page", Description = "Текст статьи Википедии по названию (до 6000 символов).",
            Parameters = JsonNode.Parse("""{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}""")!.AsObject(),
            Handler = async (a, ct) => (await sources.WikipediaAsync(a["title"]!.GetValue<string>(), 6000, ct))?.Text ?? "Не найдено" },
        new() { Name = "fetch_url", Description = "Текст веб-страницы по адресу (до 6000 символов).",
            Parameters = JsonNode.Parse("""{"type":"object","properties":{"url":{"type":"string"}},"required":["url"]}""")!.AsObject(),
            Handler = (a, ct) => sources.PageTextAsync(a["url"]!.GetValue<string>(), 6000, ct) },
    ];
    var final = new LlmFunction { Name = "submit_card", Description = "Сдать итоговую карточку объекта.", Parameters = Schemas.Card() };
    var r = await llm.RunToolsAsync(Prompts.Agent, $"Объект: {name}, Великий Новгород.", tools, final, maxSteps: 8, ct: cts.Token);
    cardJson = r.Json;
}
else
{
    var pipeline = new ContentPipeline(llm, sources);
    pipeline.Log += s => Console.WriteLine(s);
    var card = await pipeline.RunAsync(name, photos, StoryOptions.Guide, cts.Token);
    cardJson = JsonSerializer.SerializeToNode(card)!;
}

var json = cardJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });
var outPath = Arg("--out") ?? "card.json";
await File.WriteAllTextAsync(outPath, json);
Console.WriteLine();
Console.WriteLine(json);
Console.WriteLine($"\nГотово за {sw.Elapsed.TotalSeconds:F0} с, карточка сохранена в {Path.GetFullPath(outPath)}");
return 0;
