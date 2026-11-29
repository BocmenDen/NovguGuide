using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services.Story;

// Стенд эндпоинта «рассказ» (docs/research/10-PIPELINE.md). Ключи — только из secrets.json, не печатаются.
//   probe                                  — дают ли бесплатные Gemini два параллельных запроса
//   prepare [obj…]                         — источники под все профили + знания (кэш cache/story)
//   run --out DIR [--objects a,b] [--profiles p1,p2] [--variants steps,paragraphs]
//   cold --out DIR --objects a [--variant steps] [--scheme A|B]   — холодный путь с пустым кэшем (реальные Tavily и Gemini)
//   judgepack --out DIR                    — пакеты для GPT-судьи (пары вариантов, порядок перемешан)
Console.OutputEncoding = Encoding.UTF8;
var root = FindRoot();
var secrets = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "secrets.json")))!;
var options = new StoryOptions
{
    GeminiApiKey = (string?)secrets["gemini_api_key"] ?? "",
    TavilyApiKey = (string?)secrets["tavily_api_key"] ?? "",
    CacheDir = Path.Combine(root, "cache", "story"),
};
// --provider gemini (по умолчанию) | ollama (облако Ollama, ключ ollama_api_key) — один адрес и ключ на все вызовы LLM
if (Opt("--provider") == "ollama")
{
    options.BaseUrl = "https://ollama.com/v1";
    options.GeminiApiKey = (string?)secrets["ollama_api_key"] ?? "";
    options.Model = options.FastModel = "gemma4:31b";
    options.NarratorReasoning = options.QueryReasoning = options.KnowledgeReasoning = "";
    StoryLlm.MinIntervalSeconds = 0.5;
}
if (Opt("--model") is { } model) options.Model = options.FastModel = model;
options.Routes = args.Contains("--routes");
if (Opt("--reasoning") is { } reasoning) options.NarratorReasoning = reasoning;
var guide = new GuideOptions();
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
http.DefaultRequestHeaders.UserAgent.ParseAdd(guide.UserAgent);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

var objects = new Dictionary<string, StoryObject>
{
    ["sofia"] = new() { Id = "wd:Q303756", Name = "Софийский собор", Aliases = ["собор Святой Софии", "Святая София"], Type = StoryObjectType.Church, WikipediaTitle = "Софийский собор (Великий Новгород)" },
    ["granovitaya"] = new() { Id = "wd:Q4113390", Name = "Грановитая палата", Aliases = ["Владычная палата", "Владычная (Грановитая) палата"], Type = StoryObjectType.Museum, WikipediaTitle = "Владычная палата", Hint = "Новгородский кремль, Детинец" },
    ["klopsky"] = new() { Id = "wd:Q4224095", Name = "Михайло-Клопский монастырь", Aliases = ["Клопский монастырь", "Клопский Свято-Троицкий монастырь"], Type = StoryObjectType.Monastery, WikipediaTitle = "Клопский Свято-Троицкий монастырь", Hint = "за городом, у Волхова, Михаил Клопский" },
    ["chaburin"] = new() { Id = "osm:way/30212652", Name = "Дом Чабурина", Aliases = ["дом Н. И. Чабурина", "дом Чабуриных"], Type = StoryObjectType.Civil, Hint = "Большая Московская улица, 50/8; объект культурного наследия; середина XIX века; купцы Чабурины, бакалейная лавка",
        Location = new GeoPoint(58.5252968, 31.2919608) },
};
var profiles = new Dictionary<string, StoryProfile>
{
    ["icons-medium"] = new() { Interests = ["icons", "frescoes"], Style = "guide", Depth = "medium" },
    ["arch-detailed"] = new() { Interests = ["architecture", "architecture_details"], Style = "guide", Depth = "detailed", Knowledge = "familiar", Legends = "none" },
    ["kids8-short"] = new() { Interests = ["curiosities", "legends"], Style = "kids", Depth = "short", WithChild = true, ChildAge = 8, Legends = "more" },
    ["none-short"] = new() { Style = "basic", Depth = "short" },
    ["kids8-detailed"] = new() { Interests = ["curiosities", "legends"], Style = "kids", Depth = "detailed", WithChild = true, ChildAge = 8, Legends = "more" },
    ["none-detailed"] = new() { Style = "basic", Depth = "detailed" },
    // вариант blocks: новые роли и параметры
    ["architect-medium"] = new() { Interests = ["architecture", "creation"], Style = "architect", Depth = "medium", Knowledge = "familiar", Legends = "none" },
    ["school-medium"] = new() { Interests = ["creation", "people"], Style = "school", Depth = "medium", Legends = "some" },
    ["art-medium"] = new() { Interests = ["architecture", "frescoes"], Style = "art", Depth = "medium", Knowledge = "familiar", Legends = "none" },
    ["chronicle-medium"] = new() { Interests = ["creation", "people"], Style = "chronicle", Depth = "medium", Legends = "some" },
    // демо «стиль × интерес»: пять стилей команды и разные интересы
    ["d-basic-arch"] = new() { Interests = ["architecture"], Style = "basic", Depth = "medium", Legends = "none" },
    ["d-guide-icons"] = new() { Interests = ["icons", "frescoes"], Style = "guide", Depth = "medium" },
    ["d-guide-war"] = new() { Interests = ["war", "restoration"], Style = "guide", Depth = "medium" },
    ["d-kids-legends"] = new() { Interests = ["legends", "curiosities"], Style = "kids", Depth = "short", WithChild = true, ChildAge = 9, Legends = "more" },
    ["d-art-frescoes"] = new() { Interests = ["frescoes", "icons"], Style = "art", Depth = "medium", Knowledge = "familiar" },
    ["d-art-arch"] = new() { Interests = ["architecture", "architecture_details"], Style = "art", Depth = "medium", Knowledge = "familiar", Legends = "none" },
    ["d-chronicle-people"] = new() { Interests = ["people", "creation"], Style = "chronicle", Depth = "medium", Legends = "some" },
    ["expert-detailed"] = new() { Interests = ["icons", "creation"], Style = "art", Depth = "detailed", Knowledge = "expert" },
    ["icons-short"] = new() { Interests = ["icons"], Style = "guide", Depth = "short" },
    ["kids6-short"] = new() { Interests = ["curiosities"], Style = "kids", Depth = "short", WithChild = true, ChildAge = 6, Legends = "some" },
};
var service = new StoryService(http, guide, options);
var cmd = args.FirstOrDefault() ?? "help";
var objKeys = (Opt("--objects") ?? string.Join(",", objects.Keys)).Split(',');
var profKeys = (Opt("--profiles") ?? string.Join(",", profiles.Keys)).Split(',');
var variants = (Opt("--variants") ?? "paragraphs").Split(',');
var outDir = Opt("--out") is { } o ? Path.GetFullPath(Path.Combine(root, o)) : Path.Combine(root, "deliverables", "story-lab", "run");

switch (cmd)
{
    case "probe": await Probe(); break;
    case "prepare": await Prepare(); break;
    case "run": await Run(); break;
    case "cold": await Cold(); break;
    case "judgepack": JudgePack(); break;
    default: Console.WriteLine("probe | prepare | run | cold | judgepack (см. комментарий в Program.cs)"); break;
}
return 0;

async Task Probe()
{
    var llm = new StoryLlm(http, options);
    var schema = StoryLlm.Obj(new JsonObject { ["answer"] = StoryLlm.Str() });
    var sw = Stopwatch.StartNew();
    double Now() => Math.Round(sw.Elapsed.TotalSeconds, 2);
    async Task<string> One(int i)
    {
        var t0 = Now();
        try
        {
            var c = await llm.JsonAsync(options.Model, "low", "Отвечай JSON.", $"Напиши три предложения о Новгороде (вариант {i}).", schema, "probe", 2000, 0.3, Now, CancellationToken.None);
            return $"запрос {i}: старт {t0} с, конец {Now()} с, первый токен {c.Stats.FirstTokenAt} с, попыток {c.Attempts}, итог {c.Stats.DoneReason} {c.Stats.StreamError} {llm.LastError} символов {c.Text.Length}";
        }
        catch (Exception ex) { return $"запрос {i}: ошибка {ex.GetType().Name} {ex.Message} {ex.StackTrace?.Split((char)10).FirstOrDefault(l => l.Contains("Story") || l.Contains("Lab"))} {(ex as NovguGuide.Guide.ProviderException)?.Code}"; }
    }
    var single = await One(0);
    Console.WriteLine("одиночный: " + single);
    sw.Restart();
    var res = await Task.WhenAll(One(1), One(2));
    foreach (var x in res) Console.WriteLine("параллельно: " + x);
    sw.Restart();
    var res3 = await Task.WhenAll(One(3), One(4), One(5));
    foreach (var x in res3) Console.WriteLine("три параллельно: " + x);
}

async Task Prepare()
{
    foreach (var key in objKeys)
    {
        var obj = objects[key];
        foreach (var pk in profKeys)
        {
            var r = new StoryResult();
            var sw = Stopwatch.StartNew();
            await service.Sources.EnsureAsync(obj, profiles[pk], () => Math.Round(sw.Elapsed.TotalSeconds, 2), r, CancellationToken.None);
            Console.WriteLine($"{key}/{pk}: кэш={r.SourcesFromCache}, запросы LLM {r.Timings.GetValueOrDefault("queries")} с, всего {sw.Elapsed.TotalSeconds:F1} с, Tavily {r.TavilyCredits} кр.; " +
                              $"{string.Join(" | ", r.Queries)} {string.Join(" ", r.Warnings)}");
        }
        // знания: одна сборка, не по профилю (как на холодном пути — фоном, здесь заранее, чтобы оба варианта получили одинаковый вход)
        var (k, probe) = await service.PrepareKnowledgeAsync(obj, profKeys.Select(x => profiles[x]), CancellationToken.None);
        Console.WriteLine($"{key}: знания {$"извлечены за {probe.Timings.GetValueOrDefault("knowledgeSeconds")} с, источников {k?.SourceUrls.Count}"}: " +
                          $"предметов {k?.Subjects.Count}, фактов {k?.Facts.Count}, событий {k?.Events.Count}, преданий {k?.Traditions.Count}, противоречий {k?.Conflicts.Count}; {string.Join(" ", probe.Warnings)}");
    }
}

async Task Run()
{
    Directory.CreateDirectory(outDir);
    var summary = new List<string> { "| объект | профиль | вариант | слов | шагов | проблем (крит.) | 1-й шаг, с | текст, с | всего, с | вызовов |", "|---|---|---|---|---|---|---|---|---|---|" };
    foreach (var key in objKeys)
        foreach (var pk in profKeys)
            foreach (var v in variants)
            {
                var r = await service.BuildAsync(objects[key], profiles[pk], v, pk, CancellationToken.None);
                Save(r, key);
                var line = $"| {key} | {pk} | {v} | {r.Words} | {r.Steps.Count} | {r.Issues.Count} ({r.Issues.Count(i => i.Critical)}) | " +
                           $"{T(r, "firstStep")} | {T(r, "text")} | {T(r, "done")} | {r.LlmCalls} |";
                summary.Add(line);
                Console.WriteLine(line + (r.Warnings.Count > 0 ? "  ⚠ " + string.Join(" ", r.Warnings) : ""));
                await Task.Delay(TimeSpan.FromSeconds(StoryLlm.MinIntervalSeconds < 1 ? 1 : 4)); // бесплатный Gemini: не упираться в лимит в минуту
            }
    File.AppendAllLines(Path.Combine(outDir, "SUMMARY.md"), summary);
}

async Task Cold()
{
    var scheme = Opt("--scheme") ?? "A";
    var variant = Opt("--variant") ?? "steps";
    Directory.CreateDirectory(outDir);
    foreach (var key in objKeys)
    {
        var coldOptions = new StoryOptions
        {
            GeminiApiKey = options.GeminiApiKey, TavilyApiKey = options.TavilyApiKey, BaseUrl = options.BaseUrl, Model = options.Model, FastModel = options.FastModel, NarratorReasoning = options.NarratorReasoning, QueryReasoning = options.QueryReasoning, KnowledgeReasoning = options.KnowledgeReasoning,
            CacheDir = Path.Combine(root, "cache", "story-cold", $"{key}-{scheme}-{variant}-{DateTime.Now:HHmmss}"),
        };
        var coldService = new StoryService(http, guide, coldOptions);
        var pk = profKeys[0];
        var r = await coldService.BuildAsync(objects[key], profiles[pk], variant, pk + "-cold" + scheme, CancellationToken.None, parallelKnowledge: scheme == "A");
        Save(r, key, suffix: $"-cold{scheme}");
        var line = $"| {key} | {pk} | {variant} | {scheme} | {T(r, "queries")} | {T(r, "sources")} | {T(r, "firstToken")} | {T(r, "firstStep")} | {T(r, "text")} | {T(r, "knowledgeReady")} | {T(r, "done")} | {r.LlmCalls} | {r.TavilyCredits} |";
        Console.WriteLine(line + (r.Warnings.Count > 0 ? "  ⚠ " + string.Join(" ", r.Warnings) : ""));
        File.AppendAllLines(Path.Combine(outDir, "COLD.md"), [line]);
    }
}

void Save(StoryResult r, string key, string suffix = "")
{
    var name = $"{key}__{r.ProfileName}__{r.Variant}{suffix}";
    File.WriteAllText(Path.Combine(outDir, name + ".json"), JsonSerializer.Serialize(r, json));
    File.WriteAllText(Path.Combine(outDir, name + ".md"), Render(r));
}

static string T(StoryResult r, string k) => r.Timings.TryGetValue(k, out var v) ? v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "—";

// Рассказ в виде, который видит владелец и судья: шаги (заголовок, суть) + текст, затем блоки обогащения и замечания проверок.
static string Render(StoryResult r, bool forJudge = false)
{
    var sb = new StringBuilder();
    if (!forJudge)
    {
        sb.AppendLine($"# {r.ObjectName} · {r.ProfileName} · {r.Variant}");
        sb.AppendLine($"Слов: {r.Words}; шагов/абзацев: {r.Steps.Count}; время: первый шаг {T(r, "firstStep")} с, текст {T(r, "text")} с, всего {T(r, "done")} с; вызовов LLM {r.LlmCalls}; источники {(r.SourcesFromCache ? "из кэша" : "поиск")}, знания {(r.KnowledgeFromCache ? "из кэша" : "извлечены")}.");
        sb.AppendLine();
    }
    if (r.Header is { } hd)
    {
        sb.AppendLine("## Шапка");
        sb.AppendLine($"**{hd.Title}** · {hd.Type}" + (hd.Date.Length > 0 ? $" · {hd.Date}" : "") + (hd.Status.Length > 0 ? $" · охрана: {hd.Status}" : ""));
        if (r.Essence is { Length: > 0 }) sb.AppendLine($"\n**Суть:** {r.Essence}");
        sb.AppendLine();
    }
    if (r.Cover is { } cv) sb.AppendLine($"Обложка «Вы стоите здесь»: {cv.Caption} ({cv.PageUrl})\n");
    sb.AppendLine("## Рассказ");
    foreach (var s in r.Steps)
    {
        sb.AppendLine();
        if (s.Title is { Length: > 0 }) sb.AppendLine($"### [{s.Id}] {s.Title}" + (s.Gist is { Length: > 0 } ? $"\n_Суть: {s.Gist}_" : ""));
        else sb.AppendLine($"[{s.Id}]");
        if (s.Block is { Length: > 0 }) sb.AppendLine((s.ForWhom is { Length: > 0 } ? $"🏷 Для вас — {s.ForWhom}" : "🏷 Основной блок") + $" (блок «{s.Block}», форма {s.Form})");
        if (s.Focus is { Length: > 0 }) sb.AppendLine($"_Интерес шага: {s.Focus}_");
        sb.AppendLine(s.Text);
        foreach (var it in s.Items ?? [])
            sb.AppendLine((it.Photo is { } iph ? $"  📷 [{iph.Caption}]({iph.PageUrl}) ({iph.Source}{(it.PhotoHint.Length > 0 ? ", подсказка: " + it.PhotoHint : "")})\n" : it.PhotoHint.Length > 0 ? $"  📷 фото не найдено (подсказка: {it.PhotoHint})\n" : "") + s.Form switch
            {
                "timeline" => $"- 🕰 **{it.Date}** — {it.Text}",
                "numbers" => $"- 🔢 **{it.Value}** — {it.Text}",
                "tasks" => $"- 🔎 {it.Title}" + (it.Answer.Length > 0 ? $" _(ответ: {it.Answer})_" : ""),
                "glossary" => $"- 📐 {(it.Title.Length > 0 ? $"**{it.Title}** — " : "")}{it.Text}",
                "quote" => $"> 💬 «{it.Text}» — {it.Title}",
                _ => $"- 🃏 {(it.Mark == "tradition" ? "[по преданию] " : it.Mark == "document" ? "[документально] " : "")}**{it.Title}** — {it.Text}",
            });
        foreach (var l in s.Look ?? []) sb.AppendLine($"👁 {l}");
        if (s.Question is { Length: > 0 }) sb.AppendLine($"❓ {s.Question}");
        foreach (var e in s.Extras ?? [])
        {
            var ids = e.SourceIds.Count > 0 ? $" [{string.Join(", ", e.SourceIds)}]" : "";
            sb.AppendLine(e.Type switch
            {
                "quote" => $"> 💬 Цитата: «{e.Text}» — {e.Who}{ids}",
                "number" => $"> 🔢 Цифра: **{e.Value}** — {e.Caption}{ids}",
                "compare" => $"> ⚖ Сравнение: {e.LeftTitle}: {e.Left} | {e.RightTitle}: {e.Right}{ids}",
                "timeline" => $"> 🕰 Мини-хронология: " + string.Join("; ", (e.Items ?? []).Select(i => $"{i.Date} — {i.Text}")) + ids,
                "riddle" => $"> 🧩 Загадка: {e.Text} (ответ: {e.Answer})",
                "then_now" => $"> 📷 Тогда и сейчас: {e.Caption} ({e.Then?.PageUrl}) / сейчас: {e.Now?.Caption}",
                _ => $"> {e.Type}: {e.Text}",
            });
        }
        foreach (var m in s.Media) sb.AppendLine($"> 🖼 [{m.Subject}] {m.Caption} — {m.Source}, совпадение {m.Match}: {m.Url} (стр. {m.PageUrl})");
    }
    if (r.Note is { Length: > 0 }) sb.AppendLine($"\n> ℹ {r.Note}");
    if (!forJudge && r.BlockPlan is { } bp)
        sb.AppendLine($"\n_План блоков от кода: {string.Join(", ", bp.Blocks.Select(b => b.Title + (b.Mandatory ? " (обяз.)" : "")))}; выпали: {(bp.Dropped.Count > 0 ? string.Join("; ", bp.Dropped) : "—")}; " +
                      (bp.MissingInterests.Count > 0 ? $"нет данных: {string.Join(", ", bp.MissingInterests)}; " : "") + (bp.ScarceInterests.Count > 0 ? $"мало: {string.Join(", ", bp.ScarceInterests)}; " : "") + $"цель {bp.WordsMin}–{bp.WordsMax} слов, {bp.StepsMin}–{bp.StepsMax} шагов_");
    if (r.ExtraFacts.Count > 0)
    {
        sb.AppendLine("\n## Факты (вне текста)");
        foreach (var f in r.ExtraFacts) sb.AppendLine($"- {Mark(f.Certainty)}{f.Text} [{string.Join(",", f.SourceIds)}]");
    }
    if (r.Timeline.Count > 0)
    {
        sb.AppendLine("\n## Хронология");
        foreach (var t in r.Timeline) sb.AppendLine($"- {t.Date}: {Mark(t.Certainty)}{t.Text} [{string.Join(",", t.SourceIds)}]" + (t.OldPhoto is { } ph ? $" — старое фото: {ph.Caption} ({ph.PageUrl})" : ""));
    }
    if (r.Gallery.Count > 0)
    {
        sb.AppendLine("\n## Галерея «как было» / прочие фото");
        foreach (var m in r.Gallery) sb.AppendLine($"- {m.Caption} — {m.Source} ({m.PageUrl})");
    }
    if (r.Routes is { Count: > 0 })
    {
        sb.AppendLine("\n## Куда дальше (одна карта: точки интереса и предлагаемый маршрут)");
        foreach (var rt in r.Routes)
        {
            sb.AppendLine(rt.Blurb + (rt.Why.Length > 0 ? $"\nЧем хорош маршрут: {rt.Why}" : ""));
            foreach (var pt in rt.Points)
                sb.AppendLine($"- {(pt.OnRoute ? $"[маршрут {pt.Order}] " : "[на карте] ")}{new string('★', pt.Interest)}{new string('☆', 3 - pt.Interest)} **{pt.Name}** ({pt.Kind}, ~{pt.Meters} м; {pt.Reason}) — {(pt.See.Length > 0 ? pt.See : "описания нет")}" + (pt.SourceUrl is { } u ? $" ({u})" : "")
                    + $"\n  🕘 {(pt.Hours.Length > 0 ? $"{pt.Hours} (источник: {pt.HoursSource}{(pt.HoursChecked is { } hc ? ", проверено " + hc : "")})" : "режим работы не найден")}");
        }
    }
    sb.AppendLine("\n## Источники");
    foreach (var f in r.Fragments) sb.AppendLine($"[{f.N}] {f.Title} — {f.Url}");
    if (!forJudge)
    {
        if (r.Issues.Count > 0)
        {
            sb.AppendLine("\n## Замечания проверки кодом");
            foreach (var i in r.Issues) sb.AppendLine($"- {(i.Critical ? "**КРИТ** " : "")}{i.StepId} · {i.Kind}: {i.Detail} — «{i.Sentence}»");
        }
        if (r.Repairs.Count > 0)
        {
            sb.AppendLine("\n## Правки редактора");
            foreach (var x in r.Repairs) sb.AppendLine($"- {x.StepId} · {x.Kind}: «{x.Before}» → «{(x.After.Length > 0 ? x.After : "(убрано)")}»");
        }
        if (r.Warnings.Count > 0) sb.AppendLine("\n## Предупреждения\n" + string.Join("\n", r.Warnings.Select(w => "- " + w)));
        sb.AppendLine("\n## Замеры\n" + string.Join(", ", r.Timings.Select(kv => $"{kv.Key} {kv.Value:F1}")));
        if (r.Queries.Count > 0) sb.AppendLine("\nЗапросы: " + string.Join(" | ", r.Queries));
    }
    return sb.ToString();
}

// Пометка достоверности в хронологии и доп. фактах (то же увидит пользователь)
static string Mark(string certainty) => certainty switch { "tradition" => "По преданию: ", "hypothesis" => "Предположительно: ", _ => "" };

// Пакет судьи: промпт GPT (Q-followup §6.3) + попарное сравнение A/B + данные. Порядок A/B — по хэшу случая, чтобы снять смещение к позиции.
void JudgePack()
{
    var judgeDir = Path.Combine(outDir, "judge");
    Directory.CreateDirectory(judgeDir);
    var prompt = File.ReadAllText(Path.Combine(root, "docs", "research", "judge", "JUDGE-PROMPT.md"));
    var index = new List<string>();
    foreach (var key in objKeys)
        foreach (var pk in profKeys)
        {
            // --compare DIR: «было» (тот же вариант из другого прогона) против «стало» (этот прогон); иначе — варианты этого прогона
            var compare = Opt("--compare") is { } cd ? Path.GetFullPath(Path.Combine(root, cd)) : null;
            var files = compare is null ? variants.Select(v => Path.Combine(outDir, $"{key}__{pk}__{v}.json")).ToList()
                : [Path.Combine(compare, $"{key}__{pk}__{Opt("--compare-variant") ?? variants[0]}.json"), Path.Combine(outDir, $"{key}__{pk}__{variants[0]}.json")];
            if (!files.All(File.Exists)) continue;
            var rs = files.Select(f => JsonSerializer.Deserialize<StoryResult>(File.ReadAllText(f), json)!).ToList();
            var labels = compare is null ? rs.Select(x => x.Variant).ToList() : ["old", "new"];
            if ((key + pk).Sum(c => c) % 2 == 1) { rs.Reverse(); labels.Reverse(); }
            var obj = objects[key];
            var sb = new StringBuilder(prompt);
            sb.AppendLine("\n\n# ДАННЫЕ ДЛЯ ОЦЕНКИ\n");
            sb.AppendLine($"## Profile\n{JsonSerializer.Serialize(rs[0].Profile, json)}\n");
            sb.AppendLine($"## Context\nПрисутствие и маршрут не заданы; история посещений пуста.{(rs[0].Profile.WithChild ? $" С ребёнком {rs[0].Profile.ChildAge} лет." : "")}\n");
            sb.AppendLine($"## ObjectType\n{StoryPrompts.TypeName(obj.Type)} — {obj.Name}, {obj.City}\n");
            sb.AppendLine($"## BasicRequirements\n{StoryPrompts.BasicMinimum(obj.Type)}\n");
            sb.AppendLine("## Sources (одинаковые для A и B)");
            foreach (var f in rs.OrderByDescending(x => x.Fragments.Count).First().Fragments) sb.AppendLine($"\n[{f.N}] {f.Title} — {f.Url}\n{f.Text}");
            for (var i = 0; i < rs.Count; i++)
            {
                sb.AppendLine($"\n## Response {(char)('A' + i)}\n");
                sb.AppendLine(Render(rs[i], forJudge: true));
                sb.AppendLine("### ValidationReport (автоматические проверки кода, могут ошибаться)");
                foreach (var iss in rs[i].Issues) sb.AppendLine($"- {iss.StepId} · {iss.Kind}{(iss.Critical ? " (крит.)" : "")}: {iss.Detail} — «{iss.Sentence}»");
                if (rs[i].Issues.Count == 0) sb.AppendLine("- замечаний нет");
            }
            var golden = (key, pk) switch { ("sofia", "icons-medium") => "medium-icons.md", ("sofia", "none-short") => "medium-none.md", _ => null };
            sb.AppendLine("\n## Reference");
            if (golden is not null)
                sb.AppendLine("Рукописный эталон (написан по ДРУГОМУ набору фрагментов «G» того же объекта, номера [n] в нём не совпадают с Sources; " +
                              (pk == "none-short" ? "профиль эталона — medium без фокуса, глубже текущего short; " : "") +
                              "используй как образец качества, а не текста):\n\n" + File.ReadAllText(Path.Combine(root, "deliverables", "guide-narrative", "golden", golden)));
            else sb.AppendLine("Эталона для этого случая нет: сравни A и B между собой по тем же правилам.");
            if (compare is null)
                sb.AppendLine("\n## GeneratorPrompt\nСистемный промпт рассказчика (часть «ФОРМАТ» различается у A и B):\n" + StoryPrompts.NarratorSystem(rs[0].Variant) +
                              "\n\nЧасть «ФОРМАТ» второго ответа:\n" + StoryPrompts.NarratorSystem(rs[1].Variant).Split("ФОРМАТ.")[1]);
            else
                sb.AppendLine("\n## GeneratorPrompt\nA и B — две версии одного конвейера (до и после правок: проверка хронологии и доп. фактов по источникам, пометки преданий, " +
                              "редактор отмеченных предложений, проверка фото); какая из них новая, не сообщается. Текущий системный промпт рассказчика:\n" + StoryPrompts.NarratorSystem(variants[0]));
            var name = $"{key}__{pk}.md";
            File.WriteAllText(Path.Combine(judgeDir, name), sb.ToString());
            index.Add($"{name}\tA={labels[0]}\tB={labels[1]}\t{sb.Length} симв.");
        }
    File.WriteAllLines(Path.Combine(judgeDir, "INDEX.tsv"), index);
    Console.WriteLine(string.Join("\n", index));
}

string? Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

static string FindRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d is not null && !File.Exists(Path.Combine(d.FullName, "NovguGuide.slnx"))) d = d.Parent;
    return d?.FullName ?? Directory.GetCurrentDirectory();
}
