using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Providers.Real;
using NovguGuide.Guide.Services.Fast;

namespace NovguGuide.Guide.Services.Story;

/// <summary>
/// Обогащение после текста (10-PIPELINE §2.6): фото 3–5 упомянутых предметов (Wikidata P18 → Commons → PastVu),
/// хронология со старыми фото PastVu, факты вне текста. Текст не задерживает.
/// </summary>
public sealed class StoryEnrichment(HttpClient http, GuideOptions guide, string? cacheDir = null)
{
    readonly PastVuImages pastvu = new(http, guide);

    // Wikimedia отвечает 429 после ~10 частых запросов подряд (окно — секунды): запросы по одному на весь процесс с паузой;
    // на 429 пауза общая для всех (не каждый запрос ждёт сам по себе), растёт 2 → 4 → 8 с, и минуту после 429 запросы реже.
    static readonly SemaphoreSlim WmGate = new(1, 1);
    static DateTime wmNext = DateTime.MinValue, wmSlowUntil = DateTime.MinValue;
    static double wmBackoff;
    /// <summary>Пауза между запросами к Wikimedia, с (было 1,5 с — этап фото шёл ~3 мин).</summary>
    public static double WikimediaIntervalSeconds { get; set; } = 0.5;
    /// <summary>Пауза между запросами в течение минуты после 429, с.</summary>
    public static double WikimediaSlowIntervalSeconds { get; set; } = 1.2;
    /// <summary>Сколько хранить ответы Wikimedia на диске (в cacheDir/wm), дней. Тёплый рассказ не ходит в сеть за фото.</summary>
    public static int WikimediaCacheDays { get; set; } = 14;
    /// <summary>Лимит времени на поиск фото и на их проверку, с: что не успело — не показываем (отдаём то, что успело).</summary>
    public static double PhotoSearchSeconds { get; set; } = 25;
    public static double PhotoVerifySeconds { get; set; } = 20;
    /// <summary>До какого момента этапу фото можно ходить в сеть (свой у каждого рассказа). Ответы из кэша — всегда.</summary>
    static readonly AsyncLocal<DateTime?> Deadline = new();

    async Task<JsonNode> Wm(string provider, string url, CancellationToken ct)
    {
        string? file = null;
        if (cacheDir is not null && WikimediaCacheDays > 0)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..24];
            file = Path.Combine(cacheDir, "wm", hash[..2], hash + ".json");
            try
            {
                if (File.Exists(file) && File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddDays(-WikimediaCacheDays))
                    return JsonNode.Parse(await File.ReadAllTextAsync(file, ct))!;
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { }
        }
        for (var attempt = 1; ; attempt++)
        {
            if (Deadline.Value is { } dl && DateTime.UtcNow >= dl) throw ProviderException.Timeout(provider, "лимит времени этапа фото исчерпан");
            await WmGate.WaitAsync(ct);
            try
            {
                // очередь дошла бы только после лимита этапа — не ждём зря
                if (Deadline.Value is { } dl2 && wmNext >= dl2) throw ProviderException.Timeout(provider, "лимит времени этапа фото исчерпан");
                var wait = wmNext - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                var now = DateTime.UtcNow;
                wmNext = now.AddSeconds(now < wmSlowUntil ? Math.Max(WikimediaIntervalSeconds, WikimediaSlowIntervalSeconds) : WikimediaIntervalSeconds);
            }
            finally { WmGate.Release(); }
            try
            {
                var root = await HttpJson.GetAsync(http, provider, url, guide.Sources.TimeoutSeconds, ct);
                if (file is not null && root["error"] is null)
                {
                    try { Directory.CreateDirectory(Path.GetDirectoryName(file)!); await File.WriteAllTextAsync(file, root.ToJsonString(), ct); }
                    catch (IOException) { }
                }
                wmBackoff = 0;
                return root;
            }
            catch (ProviderException ex) when (ex.Code == "provider_rate_limited" && attempt < 5)
            {
                await WmGate.WaitAsync(ct);
                try
                {
                    var now = DateTime.UtcNow;
                    wmBackoff = Math.Min(8, Math.Max(2, wmBackoff * 2));
                    if (wmNext < now.AddSeconds(wmBackoff)) wmNext = now.AddSeconds(wmBackoff);
                    wmSlowUntil = now.AddSeconds(60);
                }
                finally { WmGate.Release(); }
            }
        }
    }
    const string WdApi = "https://www.wikidata.org/w/api.php";
    const string CommonsApi = "https://commons.wikimedia.org/w/api.php";

    public async Task RunAsync(StoryObject obj, StoryResult r, ObjectKnowledge? k, IReadOnlyList<string> seenFactIds, CancellationToken ct)
    {
        Deadline.Value = PhotoSearchSeconds > 0 ? DateTime.UtcNow.AddSeconds(PhotoSearchSeconds) : null;
        if (obj.Location is null && obj.Id.StartsWith("wd:")) obj.Location = await SafeAsync(() => WikidataLocation(obj.Id[3..], ct), r, "координаты Wikidata");
        var tl = obj;
        // объект не из Wikidata (например, из OSM): ищем его элемент Wikidata по названию с проверкой координат (не дальше 200 м)
        if (!obj.Id.StartsWith("wd:")) obj = await SafeAsync(() => ResolveWd(obj, ct), r, "элемент Wikidata") ?? obj;
        var coverTask = obj.Id.StartsWith("wd:") ? Cover(obj, r, ct) : Task.CompletedTask;
        var photosTask = k is null ? Task.CompletedTask : SubjectPhotos(obj, r, k, ct);
        var timelineTask = k is null ? Task.CompletedTask : Timeline(tl, r, k, ct);
        if (k is not null) ExtraFacts(r, k, seenFactIds);
        await Task.WhenAll(coverTask, photosTask, timelineTask);
        await BlockPhotos(obj, r, k, ct);
        // проверка — со своим лимитом: не проверенное вовремя не показываем
        Deadline.Value = PhotoVerifySeconds > 0 ? DateTime.UtcNow.AddSeconds(PhotoVerifySeconds) : null;
        await VerifyPhotos(obj, r, ct);
        Deadline.Value = null;
    }

    async Task<StoryObject?> ResolveWd(StoryObject obj, CancellationToken ct)
    {
        if (obj.Location is not { } loc) return null;
        var objSubject = new KnowledgeSubject { Name = obj.Name, Aliases = obj.Aliases };
        var search = await Wm("wikidata", $"{WdApi}?action=query&list=search&srlimit=5&format=json&formatversion=2&srsearch={HttpJson.Q(obj.Name + " haswbstatement:P625")}", ct);
        foreach (var hit in search["query"]?["search"]?.AsArray() ?? [])
        {
            var qid = hit?["title"]?.GetValue<string>();
            if (qid is null) continue;
            var e = (await Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=labels|claims&languages=ru&format=json", ct))["entities"]?[qid];
            var label = e?["labels"]?["ru"]?["value"]?.GetValue<string>() ?? "";
            if (label.Length == 0 || !(StoryChecks.Mentions(label, objSubject) || StoryChecks.Mentions(obj.Name, new KnowledgeSubject { Name = label }))) continue;
            var c = e?["claims"]?["P625"]?[0]?["mainsnak"]?["datavalue"]?["value"];
            if (c is null || Km(loc.Latitude, loc.Longitude, c["latitude"]!.GetValue<double>(), c["longitude"]!.GetValue<double>()) > 0.2) continue;
            return new StoryObject { Id = "wd:" + qid, Name = obj.Name, Aliases = obj.Aliases, Type = obj.Type, City = obj.City, WikipediaTitle = obj.WikipediaTitle, Location = obj.Location, Hint = obj.Hint };
        }
        return null;
    }

    static string NormFile(string t) { t = t.Replace('_', ' ').Trim(); return (t.StartsWith("File:", StringComparison.OrdinalIgnoreCase) ? t[5..] : t).ToLowerInvariant(); }

    /// <summary>Имя файла Commons из ссылки на страницу файла или из адреса картинки (в том числе миниатюры).</summary>
    static string? CommonsTitle(StoryMedia m)
    {
        if (m.PageUrl is { } pu && pu.Contains("/wiki/File:")) return Uri.UnescapeDataString(pu[(pu.IndexOf("/wiki/File:") + 6)..]).Replace('_', ' ');
        if (m.Url is not { } u || !u.Contains("upload.wikimedia.org")) return null;
        var seg = new Uri(u).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        var i = seg.IndexOf("commons");
        if (i < 0) return null;
        if (i + 1 < seg.Count && seg[i + 1] == "thumb") i++;
        return i + 3 < seg.Count ? "File:" + Uri.UnescapeDataString(seg[i + 3]).Replace('_', ' ') : null;
    }

    /// <summary>
    /// Проверка принадлежности (ложь не выдаём): снимок остаётся, только если доказано, что он про этот объект —
    /// файл из категории объекта (или снят рядом и назван его именем); иллюстрация статьи об объекте, подпись которой
    /// не называет другое здание; файл, у которого на Commons есть категория объекта, или координаты не дальше 300 м
    /// и в названии — объект или предмет снимка. Файл, в имени которого названо другое здание, убирается всегда.
    /// Снимки не с Commons (PastVu — «тогда/сейчас») проверяются своим поиском по месту и здесь не трогаются.
    /// </summary>
    async Task VerifyPhotos(StoryObject obj, StoryResult r, CancellationToken ct)
    {
        var cat = await SafeAsync(() => CategoryFiles(obj, ct), r, "проверка фото") ?? [];
        var own = cat.Where(f => !f.File.StartsWith('#')).Select(f => NormFile(f.File)).ToHashSet();
        var allowed = cat.Where(f => f.File == "#cat").Select(f => f.Label).Concat(cat.Where(f => !f.File.StartsWith('#')).Select(f => f.Label)).Where(l => l.Length > 0)
            .Select(l => "category:" + l.ToLowerInvariant().Replace('_', ' ')).ToHashSet();
        var article = (await SafeAsync(() => ArticleImages(obj, ct), r, "проверка фото") ?? []).GroupBy(a => NormFile(a.File)).ToDictionary(g => g.Key, g => g.First().Caption);
        var objSubject = new KnowledgeSubject { Name = obj.Name, Aliases = obj.Aliases };
        var memo = new Dictionary<string, bool>();
        async Task<bool> Ok(StoryMedia m)
        {
            if (m.Url is null) return false;
            var title = CommonsTitle(m);
            if (title is null) return !m.Url.Contains("wikimedia.org");   // не Commons (PastVu) — своя проверка по месту
            var key = NormFile(title);
            if (memo.TryGetValue(key, out var known)) return known;
            var ok = await Check();
            return memo[key] = ok;
            async Task<bool> Check()
            {
                if (Foreign(obj, title, "", cat)) return false;
                if (own.Contains(key)) return true;
                var subj = new KnowledgeSubject { Name = m.Subject };
                if (article.TryGetValue(key, out var caption))
                    return !(BuildingRx.IsMatch(caption) && !OwnWords(obj, cat).Any(w => caption.Contains(w, StringComparison.OrdinalIgnoreCase))
                             && !(m.Subject.Length > 0 && StoryChecks.Mentions(caption, subj)));
                var root = await Wm("commons", $"{CommonsApi}?action=query&format=json&formatversion=2&prop=categories|coordinates&cllimit=100&titles={HttpJson.Q("File:" + title.Replace("File:", ""))}", ct);
                var page = root["query"]?["pages"]?[0];
                var cats = (page?["categories"]?.AsArray() ?? []).Select(c => c?["title"]?.GetValue<string>()?.ToLowerInvariant().Replace('_', ' ')).OfType<string>();
                if (cats.Any(allowed.Contains)) return true;
                var co = page?["coordinates"]?[0];
                if (co is not null && obj.Location is { } loc
                    && Km(loc.Latitude, loc.Longitude, co["lat"]!.GetValue<double>(), co["lon"]!.GetValue<double>()) <= 0.3
                    && (StoryChecks.Mentions(FileCaption(title), objSubject) || (m.Subject.Length > 0 && StoryChecks.Mentions(FileCaption(title) + " " + m.Caption, subj))))
                    return true;
                return false;
            }
        }
        var dropped = new List<string>();
        foreach (var st in r.Steps)
        {
            foreach (var m in st.Media.ToList())
                if (!await SafeOk(m)) { st.Media.Remove(m); dropped.Add(m.Caption); }
            foreach (var it in st.Items ?? [])
                if (it.Photo is { } ip && !await SafeOk(ip)) { it.Photo = null; dropped.Add(ip.Caption); }
        }
        foreach (var m in r.Gallery.ToList())
            if (!await SafeOk(m)) { r.Gallery.Remove(m); dropped.Add(m.Caption); }
        if (dropped.Count > 0) r.Warnings.Add($"Фото без доказанной связи с объектом убраны ({dropped.Count}): " + string.Join("; ", dropped.Select(d => TextNorm.Truncate(d, 60))) + ".");

        // ошибка проверки (сеть) — снимок не показываем: недоказанное не выдаём
        async Task<bool> SafeOk(StoryMedia m)
        {
            try { return await Ok(m); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
        }
    }

    static readonly HashSet<string> HintStop = ["the", "and", "with", "view", "detail", "details", "close", "closeup", "from", "inside", "outside", "part", "old", "of"];
    static readonly HashSet<string> HintGeneric = ["church", "cathedral", "monastery", "kremlin", "building", "temple", "monument", "museum", "fortress", "house"];
    static readonly Regex InteriorRx = new(@"interior|innen|inside|интерьер|внутр|iconostas|иконостас|fresco|фреск|mural|роспис|altar|алтар|nave", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex InteriorTextRx = new(@"внутр|интерьер|фреск|роспис|иконостас|алтар|своды|под куполом|в храме|в зале", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex OldRx = new(@"стар|old|histor|\b1[89]\d\d\b|plan|план|map|карт|drawing|рисун|scheme|схем|\.svg", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ExteriorRx = new(@"facade|фасад|exterior|apse|апсид|portal|портал|west|south|north|east|запад|южн|северн|восточн|dome|купол|drum|барабан|wall|стен", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static string FileCaption(string title) => Regex.Replace(title, @"^File:|\.[a-zA-Z]{3,4}$", "").Replace('_', ' ');

    /// <summary>
    /// Фото к элементам блоков (карточки, задания, словарь): сначала снимки самого объекта — иллюстрации статьи с подписью
    /// про этот элемент, затем файлы категории объекта на Commons по английской подсказке модели или по русскому названию;
    /// затем предмет из знаний общим поиском (с проверкой связи с местом). Блок «Внутри» / «Архитектура» без единого фото
    /// получает 1–2 снимка интерьера / вида снаружи из категории объекта.
    /// </summary>
    async Task BlockPhotos(StoryObject obj, StoryResult r, ObjectKnowledge? k, CancellationToken ct)
    {
        var used = r.Steps.SelectMany(s => s.Media).Select(m => m.Url ?? "").Append(r.Cover?.Url ?? "").ToHashSet();
        var objSubject = new KnowledgeSubject { Name = obj.Name, Aliases = obj.Aliases };
        var budget = 14; // запросов к поиску на карточку — Wikimedia отвечает 429 на частые запросы
        foreach (var st in r.Steps.Where(s => s.Items is { Count: > 0 } && s.Form is "cards" or "tasks" or "glossary"))
            foreach (var it in st.Items!)
            {
                if (budget <= 0) break;
                var ru = st.Form == "tasks" ? it.Title + " " + it.Answer : it.Title + " " + it.Text;
                var subj = k?.Subjects.Where(x => x.Type is not "person" && !StoryChecks.Mentions(x.Name, objSubject)).FirstOrDefault(x => StoryChecks.Mentions(ru, x));
                if (it.PhotoHint.Length == 0 && subj is null && st.Form != "glossary") continue;
                budget--;
                var m = await SafeAsync(() => ItemPhoto(obj, st, it, subj, used, ct), r, "фото к карточке");
                if (m?.Url is null) continue;
                it.Photo = m; used.Add(m.Url);
            }
        // «на что смотреть» (👁) — по подписям иллюстраций статьи об объекте (снимки заведомо этого места)
        foreach (var st in r.Steps.Where(s => s.Look is { Count: > 0 } && s.Media.Count == 0))
            foreach (var look in st.Look!)
            {
                var ls = new KnowledgeSubject { Name = look };
                var hit = (await SafeAsync(() => ArticleImages(obj, ct), r, "фото шага") ?? []).FirstOrDefault(a => LooseMatch(a.Caption, ls));
                if (hit.File is null) continue;
                var info = await SafeAsync(() => CommonsInfo("File:" + hit.File, ct), r, "фото шага");
                if (info?.Url is null || used.Contains(info.Url)) continue;
                st.Media.Add(new StoryMedia { Subject = look, Url = info.Url, PageUrl = info.Page, Caption = hit.Caption, Source = "иллюстрация статьи Википедии об объекте", Match = "verified", License = info.License });
                used.Add(info.Url);
                break;
            }
        // шаг без единого снимка: общий снимок объекта по теме шага (внутри / снаружи) из категории объекта; не больше 4 на карточку
        var catAll = await SafeAsync(() => CategoryFiles(obj, ct), r, "фото блока") ?? [];
        var fill = 4;
        var usedFiles = new HashSet<string>();
        foreach (var st in r.Steps)
        {
            if (fill <= 0) break;
            if (st.Media.Count > 0 || (st.Items?.Any(i => i.Photo is not null) ?? false)) continue;
            if (st.Form is "timeline" or "numbers" or "quote") continue;   // у ленты событий, цифр и цитат своя наглядность
            var inside = st.Block == "inside" || (st.Block != "architecture" && InteriorTextRx.IsMatch(st.Text));
            var rx = inside ? InteriorRx : ExteriorRx;
            fill--;
            bool Ok((string File, string Label) f) => !f.File.StartsWith('#') && !usedFiles.Contains(f.File) && !Foreign(obj, f.File, f.Label, catAll);
            var files = catAll.Where(f => Ok(f) && rx.IsMatch(f.File + " " + f.Label)).Take(4).ToList();
            // нет подкатегорий «внутри/снаружи» (снимки лежат прямо в категории объекта) — общий современный снимок объекта,
            // кроме исторических, планов и рисунков; для «Внутри» общий вид снаружи не подставляем
            if (files.Count == 0 && st.Block != "inside")
                files = catAll.Where(f => Ok(f) && f.Label.Length == 0 && !OldRx.IsMatch(f.File)).Take(4).ToList();
            foreach (var (file, label) in files)
            {
                usedFiles.Add(file);
                var info = await SafeAsync(() => CommonsInfo(file, ct), r, "фото блока");
                if (info?.Url is null || used.Contains(info.Url)) continue;
                st.Media.Add(new StoryMedia { Subject = st.Title ?? "", Url = info.Url, PageUrl = info.Page, Caption = label.Length > 0 ? label : FileCaption(file), Source = "Wikimedia Commons (категория объекта)", Match = "verified", License = info.License });
                used.Add(info.Url);
                if (st.Media.Count >= (st.Block is "inside" or "architecture" ? 2 : 1)) break;
            }
        }
    }

    static readonly Regex BuildingRx = new(@"church|cathedral|chapel|monastery|convent|tower|palace|церк|собор|храм|часовн|монастыр|башн|палат", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> NameGeneric = ["saint", "holy", "church", "cathedral", "chapel", "monastery", "convent", "tower", "palace", "the", "and"];

    /// <summary>
    /// Снимок из категории объекта, на котором по имени файла — другое здание (в категориях «… exterior» лежат и соседние храмы):
    /// в имени файла есть слово-здание, но нет ни одного отличительного слова объекта (из имени категории до « in »/« (» и из русского названия).
    /// </summary>
    static bool Foreign(StoryObject obj, string file, string label, List<(string File, string Label)> catFiles)
    {
        var name = FileCaption(file);
        if (!BuildingRx.IsMatch(name)) return false;
        var own = OwnWords(obj, catFiles);
        return own.Count > 0 && !own.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Отличительные слова объекта: из имени категории Commons до « in »/« (» и из русского названия (основы), без слов-зданий.</summary>
    static List<string> OwnWords(StoryObject obj, List<(string File, string Label)> catFiles)
    {
        var cat = catFiles.FirstOrDefault(f => f.File == "#cat").Label ?? "";
        var head = Regex.Split(cat, @" in | \(")[0];
        return Regex.Matches(head.ToLowerInvariant(), "[a-z]{4,}").Select(m => m.Value).Where(w => !NameGeneric.Contains(w))
            .Concat(obj.Aliases.Prepend(obj.Name).SelectMany(n => Regex.Matches(n.ToLowerInvariant(), @"\p{L}{4,}").Select(m => m.Value[..Math.Min(5, m.Value.Length)])).Where(w => !BuildingRx.IsMatch(w)))
            .Distinct().ToList();
    }

    async Task<StoryMedia?> ItemPhoto(StoryObject obj, StoryStep st, StoryBlockItem it, KnowledgeSubject? subj, HashSet<string> used, CancellationToken ct)
    {
        var title = it.Title.Trim();
        var titleSubj = title.Length is > 2 and < 60 && FastText.WordCount(title) <= 5 ? new KnowledgeSubject { Name = title } : null;
        StoryMedia Of(CommonsFile f, string caption, string source) => new() { Subject = title, Url = f.Url, PageUrl = f.Page, Caption = caption, Source = source, Match = "verified", License = f.License };
        // 1. иллюстрации статьи об объекте: подпись по-русски и заведомо про это место
        foreach (var (file, caption) in await ArticleImages(obj, ct))
        {
            var hit = (subj is not null && (StoryChecks.Mentions(caption, subj) || LooseMatch(caption, subj))) || (titleSubj is not null && StoryChecks.Mentions(caption, titleSubj));
            if (!hit) continue;
            var ai = await CommonsInfo("File:" + file, ct);
            if (ai?.Url is null || used.Contains(ai.Url)) continue;
            return Of(ai, caption, "иллюстрация статьи Википедии об объекте");
        }
        // 2. файлы категории объекта: английская подсказка модели (все значимые слова) или русское название
        var files = await CategoryFiles(obj, ct);
        var catFiles = files;
        var words = System.Text.RegularExpressions.Regex.Matches(it.PhotoHint.ToLowerInvariant(), "[a-z]{3,}").Select(m => m.Value).Where(w => !HintStop.Contains(w)).Distinct().ToList();
        var key = words.Where(w => !HintGeneric.Contains(w)).ToList();
        foreach (var (file, label) in files)
        {
            if (file.StartsWith('#') || Foreign(obj, file, label, catFiles)) continue;
            var name = (FileCaption(file) + " " + label).ToLowerInvariant();
            // основа слова (5 букв): «frescoes» ~ «Frescos», «portals» ~ «portal»
            bool Has(string w) => Regex.IsMatch(name, $@"(?<![a-z]){w[..Math.Min(5, w.Length)]}");
            var byHint = key.Count > 0 && key.All(Has);
            var byRu = !byHint && ((subj is not null && StoryChecks.Mentions(name, subj)) || (titleSubj is not null && StoryChecks.Mentions(name, titleSubj)));
            if (!byHint && !byRu) continue;
            var info = await CommonsInfo(file, ct);
            if (info?.Url is null || used.Contains(info.Url)) continue;
            return Of(info, label.Length > 0 ? label + " · " + FileCaption(file) : FileCaption(file), "Wikimedia Commons (категория объекта)");
        }
        // 3. предмет из знаний — общий поиск с проверкой связи с местом (кэшируется)
        if (subj is not null && await FindPhoto(obj, subj, ct) is { Url: { } u } m && !used.Contains(u)) return m;
        return null;
    }

    /// <summary>Общее фото объекта (Wikidata P18) — «вот что перед вами»: с этого места ведётся рассказ.</summary>
    async Task Cover(StoryObject obj, StoryResult r, CancellationToken ct)
    {
        var qid = obj.Id[3..];
        var ent = await SafeAsync(() => Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=claims&format=json", ct), r, "фото объекта");
        var p18 = ent?["entities"]?[qid]?["claims"]?["P18"]?[0]?["mainsnak"]?["datavalue"]?["value"]?.GetValue<string>();
        if (p18 is null) return;
        var info = await SafeAsync(() => CommonsInfo("File:" + p18, ct), r, "фото объекта");
        if (info is null) return;
        r.Cover = new StoryMedia { Subject = obj.Name, Url = info.Url, PageUrl = info.Page, Caption = obj.Name, Source = "Wikidata P18 / Wikimedia Commons", Match = "verified", License = info.License };
    }

    /// <summary>
    /// Фото предметов: опорные предметы шагов (anchors) и предметы из знаний, упомянутые в тексте. Фото прикрепляется к шагу,
    /// который держится этого предмета (anchors), иначе — к первому шагу, где предмет упомянут; в визуализаторе название предмета в тексте ведёт к фото.
    /// </summary>
    async Task SubjectPhotos(StoryObject obj, StoryResult r, ObjectKnowledge k, CancellationToken ct)
    {
        var objSubject = new KnowledgeSubject { Name = obj.Name, Aliases = obj.Aliases };
        var fromAnchors = r.Steps.SelectMany(st => st.Anchors ?? []).Distinct()
            .Where(a => !StoryChecks.Mentions(a, objSubject))
            .Select(a => k.Subjects.FirstOrDefault(s => StoryChecks.Mentions(a, s) || StoryChecks.Mentions(s.Name, new KnowledgeSubject { Name = a })) ?? new KnowledgeSubject { Name = a, Type = "other" })
            .Where(s => s.Type is not "person");
        var mentioned = k.Subjects.Where(s => s.Type is not "person" and not "building")
            .Select(s => (S: s, N: StoryChecks.Mentions(r.Steps, s))).Where(x => x.N > 0)
            .OrderByDescending(x => x.N).Select(x => x.S);
        var candidates = fromAnchors.Concat(mentioned).DistinctBy(s => s.Name).Take(6).ToList();
        // по очереди: Wikimedia отвечает 429 на пачку параллельных запросов
        var found = new List<(KnowledgeSubject S, StoryMedia? M)>();
        foreach (var s in candidates) found.Add((s, await SafeAsync(() => FindPhoto(obj, s, ct), r, "фото предмета")));
        foreach (var (s, m) in found)
        {
            if (m is null || r.Steps.Any(st => st.Media.Any(x => x.Url == m.Url))) continue;
            var step = r.Steps.FirstOrDefault(st => (st.Anchors ?? []).Any(a => StoryChecks.Mentions(a, s) || a == s.Name))
                       ?? r.Steps.FirstOrDefault(st => StoryChecks.Sentences(st.Text).Any(x => StoryChecks.Mentions(x, s)));
            if (step is not null) step.Media.Add(m); else r.Gallery.Add(m);
        }
    }

    /// <summary>Фото предмета с кэшем по объекту и предмету (повторные карточки не ходят в Wikimedia).</summary>
    async Task<StoryMedia?> FindPhoto(StoryObject obj, KnowledgeSubject s, CancellationToken ct)
    {
        string? file = null;
        if (cacheDir is not null)
        {
            var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes("v5|" + obj.Id + "|" + s.Name))).ToLowerInvariant();
            file = Path.Combine(cacheDir, "photos", key + ".json");
            if (File.Exists(file)) return System.Text.Json.JsonSerializer.Deserialize<StoryMedia?>(File.ReadAllText(file));
        }
        var m = await FindPhotoLive(obj, s, ct);
        if (file is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(m));
        }
        return m;
    }

    /// <summary>
    /// Фото предмета: в запросе всегда предмет + объект/город (09 §Q3). Фото принимается, только если доказана связь с местом:
    /// координаты элемента не дальше 15 км от объекта, либо в подписи/описании есть город или название объекта.
    /// Совпадение названия само по себе не доказывает, что это тот же предмет (одноимённые храмы есть во многих городах).
    /// </summary>
    async Task<StoryMedia?> FindPhotoLive(StoryObject obj, KnowledgeSubject s, CancellationToken ct)
    {
        // 0а. Иллюстрации статьи Википедии об объекте: подпись к рисунку — по-русски и заведомо про это место
        // подписи в статье короткие («Голубь», «Корсунские врата»): достаточно совпадения значимого слова предмета —
        // иллюстрации статьи заведомо про это место, поэтому мягкое сравнение не приводит к чужим фото
        foreach (var (file, caption) in await ArticleImages(obj, ct))
        {
            if (!StoryChecks.Mentions(caption, s) && !LooseMatch(caption, s)) continue;
            var ai = await CommonsInfo("File:" + file, ct);
            if (ai?.Url is null) continue;
            return new StoryMedia { Subject = s.Name, Url = ai.Url, PageUrl = ai.Page, Caption = caption, Source = "иллюстрация статьи Википедии об объекте", Match = "verified", License = ai.License };
        }
        // 0. Категория объекта на Commons (P373) и её подкатегории: файл оттуда заведомо относится к этому месту,
        //    достаточно, чтобы в названии файла был предмет
        foreach (var (title, label) in await CategoryFiles(obj, ct))
        {
            var name = Regex.Replace(title, @"^File:|\.[a-zA-Z]{3,4}$", "").Replace('_', ' ');
            if (!StoryChecks.Mentions(name + " " + label, s)) continue;
            var info = await CommonsInfo(title, ct);
            if (info?.Url is null) continue;
            return new StoryMedia { Subject = s.Name, Url = info.Url, PageUrl = info.Page, Caption = name, Source = "Wikimedia Commons (категория объекта)", Match = "verified", License = info.License };
        }
        var cityStem = obj.City.Split(' ').Last();
        cityStem = cityStem[..Math.Min(cityStem.Length, 6)];
        // Нужен город: одноимённые объекты есть во многих городах, поэтому одного названия объекта мало
        bool Local(string text) => text.Contains(cityStem, StringComparison.OrdinalIgnoreCase);

        // 1. Wikidata: элемент с P18, найденный поиском по названию предмета и городу
        var q = $"{s.Name} {obj.City.Split(' ').Last()} haswbstatement:P18";
        var search = await Wm("wikidata", $"{WdApi}?action=query&list=search&srlimit=5&format=json&formatversion=2&srsearch={HttpJson.Q(q)}", ct);
        foreach (var hit in search["query"]?["search"]?.AsArray() ?? [])
        {
            var qid = hit?["title"]?.GetValue<string>();
            if (qid is null) continue;
            var ent = await Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=labels|descriptions|aliases|claims&languages=ru&format=json", ct);
            var e = ent["entities"]?[qid];
            var label = e?["labels"]?["ru"]?["value"]?.GetValue<string>() ?? "";
            var desc = e?["descriptions"]?["ru"]?["value"]?.GetValue<string>() ?? "";
            var p18 = e?["claims"]?["P18"]?[0]?["mainsnak"]?["datavalue"]?["value"]?.GetValue<string>();
            if (p18 is null) continue;
            var subj = new KnowledgeSubject { Name = s.Name, Aliases = s.Aliases };
            if (!StoryChecks.Mentions(label, subj)) continue;
            var coord = e?["claims"]?["P625"]?[0]?["mainsnak"]?["datavalue"]?["value"];
            bool? near = coord is not null && obj.Location is { } loc
                ? Km(loc.Latitude, loc.Longitude, coord["latitude"]!.GetValue<double>(), coord["longitude"]!.GetValue<double>()) <= 15 : null;
            if (near == false) continue;                              // координаты есть и далеко — другой предмет
            if (near is null && !Local(label + " " + desc)) continue; // без координат — нужен город или объект в описании
            var exact = FastText.Jaccard(label, s.Name) >= 0.6 || s.Aliases.Any(a => FastText.Jaccard(label, a) >= 0.6);
            var info = await CommonsInfo("File:" + p18, ct);
            return new StoryMedia
            {
                Subject = s.Name, Url = info?.Url, PageUrl = $"https://www.wikidata.org/wiki/{qid}", Caption = $"{label}{(desc.Length > 0 ? " — " + desc : "")}",
                Source = "Wikidata P18 / Wikimedia Commons", Match = exact && near == true ? "verified" : "probable", License = info?.License,
            };
        }
        // 2. Commons: поиск файлов по предмету и объекту; в названии или описании файла — и предмет, и место
        var cq = $"{s.Name} {obj.Name}";
        var cs = await Wm("commons", $"{CommonsApi}?action=query&list=search&srnamespace=6&srlimit=5&format=json&formatversion=2&srsearch={HttpJson.Q(cq)}", ct);
        foreach (var hit in cs["query"]?["search"]?.AsArray() ?? [])
        {
            var title = hit?["title"]?.GetValue<string>();
            if (title is null || !Regex.IsMatch(title, @"\.(jpe?g|png|tiff?|webp)$", RegexOptions.IgnoreCase)) continue;
            var info = await CommonsInfo(title, ct);
            if (info is null) continue;
            var text = title + " " + info.Description;
            if (!StoryChecks.Mentions(text, s) || !Local(text)) continue;
            return new StoryMedia
            {
                Subject = s.Name, Url = info.Url, PageUrl = info.Page, Caption = TextNorm.Truncate(info.Description.Length > 0 ? info.Description : title.Replace("File:", ""), 200),
                Source = "Wikimedia Commons (поиск)", Match = "probable", License = info.License,
            };
        }
        return null;
    }

    static double Km(double lat1, double lon1, double lat2, double lon2)
    {
        static double R(double d) => d * Math.PI / 180;
        var a = Math.Pow(Math.Sin(R(lat2 - lat1) / 2), 2) + Math.Cos(R(lat1)) * Math.Cos(R(lat2)) * Math.Pow(Math.Sin(R(lon2 - lon1) / 2), 2);
        return 6371 * 2 * Math.Asin(Math.Sqrt(a));
    }

    sealed record CommonsFile(string Url, string Page, string Description, string? License);

    static readonly HashSet<string> Generic = ["собор", "церко", "храм", "здани", "фасад", "стена", "стены", "общий", "внутр", "вид"];
    static bool LooseMatch(string caption, KnowledgeSubject s)
    {
        static IEnumerable<string> Stems(string x) => Regex.Matches(x.ToLowerInvariant(), @"\p{L}{5,}").Select(m => m.Value[..5]);
        var cap = Stems(caption).ToHashSet();
        return s.Aliases.Prepend(s.Name).SelectMany(Stems).Where(w => !Generic.Contains(w)).Any(cap.Contains);
    }

    readonly Dictionary<string, Task<List<(string File, string Caption)>>> articleImages = [];
    /// <summary>Иллюстрации статьи русской Википедии об объекте: файл и подпись (один раз на объект).</summary>
    Task<List<(string File, string Caption)>> ArticleImages(StoryObject obj, CancellationToken ct)
    {
        lock (articleImages) return articleImages.TryGetValue(obj.Id, out var t) ? t : articleImages[obj.Id] = LoadArticleImages(obj, ct);
    }

    async Task<List<(string File, string Caption)>> LoadArticleImages(StoryObject obj, CancellationToken ct)
    {
        var list = new List<(string, string)>();
        try
        {
            var title = obj.WikipediaTitle;
            if (title is null && obj.Id.StartsWith("wd:"))
            {
                var qid = obj.Id[3..];
                var e = await Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=sitelinks&sitefilter=ruwiki&format=json", ct);
                title = e["entities"]?[qid]?["sitelinks"]?["ruwiki"]?["title"]?.GetValue<string>();
            }
            if (title is null) return list;
            var page = await Wm("wikipedia", $"https://ru.wikipedia.org/w/api.php?action=parse&page={HttpJson.Q(title)}&prop=text&format=json&formatversion=2&redirects=1", ct);
            var html = page["parse"]?["text"]?.GetValue<string>() ?? "";
            var blocks = Regex.Matches(html, @"<figure[^>]*>.*?</figure>|<li class=""gallerybox"".*?</li>", RegexOptions.Singleline);
            foreach (Match b in blocks)
            {
                var fn = Regex.Match(b.Value, @"href=""/wiki/(?:%D0%A4%D0%B0%D0%B9%D0%BB|File|Файл):([^""#?]+)""");
                var cap = Regex.Match(b.Value, @"<figcaption>(.*?)</figcaption>|class=""gallerytext"">(.*?)</div>", RegexOptions.Singleline);
                if (!fn.Success || !cap.Success) continue;
                var text = System.Net.WebUtility.HtmlDecode(Regex.Replace(cap.Groups[1].Success && cap.Groups[1].Length > 0 ? cap.Groups[1].Value : cap.Groups[2].Value, "<[^>]+>", "")).Trim();
                var file = Uri.UnescapeDataString(fn.Groups[1].Value).Replace('_', ' ');
                if (text.Length > 0 && !Regex.IsMatch(file, @"\.(svg|png)$", RegexOptions.IgnoreCase)) list.Add((file, text));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return list;
    }

    readonly Dictionary<string, Task<List<(string File, string Label)>>> categoryFiles = [];
    /// <summary>Файлы категории объекта на Commons и её подкатегорий первого уровня (один раз на объект).</summary>
    Task<List<(string File, string Label)>> CategoryFiles(StoryObject obj, CancellationToken ct)
    {
        lock (categoryFiles) return categoryFiles.TryGetValue(obj.Id, out var t) ? t : categoryFiles[obj.Id] = LoadCategoryFiles(obj, ct);
    }

    async Task<List<(string File, string Label)>> LoadCategoryFiles(StoryObject obj, CancellationToken ct)
    {
        var files = new List<(string File, string Label)>();
        if (!obj.Id.StartsWith("wd:") && obj.Location is null) return files;
        string? cache = cacheDir is null ? null : Path.Combine(cacheDir, "photos", "cat4-" + Regex.Replace(obj.Id, @"[^\w]", "_") + ".json");
        if (cache is not null && File.Exists(cache) && File.GetLastWriteTimeUtc(cache) > DateTime.UtcNow.AddDays(-30))
            return System.Text.Json.JsonSerializer.Deserialize<List<string[]>>(File.ReadAllText(cache))!.Select(x => (x[0], x[1])).ToList();
        try
        {
            if (obj.Location is { } gl)
            {
                // снимки, сделанные рядом (до 100 м) и названные именем объекта: соседние дома отсекаются по имени
                var objSubject = new KnowledgeSubject { Name = obj.Name, Aliases = obj.Aliases };
                var coord = FormattableString.Invariant($"{gl.Latitude}|{gl.Longitude}");
                var g = await Wm("commons", $"{CommonsApi}?action=query&list=geosearch&gscoord={HttpJson.Q(coord)}&gsradius=100&gsnamespace=6&gslimit=50&format=json&formatversion=2", ct);
                files.AddRange((g["query"]?["geosearch"]?.AsArray() ?? []).Select(x => x?["title"]?.GetValue<string>()).OfType<string>()
                    .Where(t => Regex.IsMatch(t, @"\.(jpe?g|png|webp)$", RegexOptions.IgnoreCase) && StoryChecks.Mentions(FileCaption(t), objSubject)).Select(t => (t, "")));
            }
            var qid = obj.Id.StartsWith("wd:") ? obj.Id[3..] : null;
            var ent = qid is null ? null : await Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=claims&format=json", ct);
            var cat = ent?["entities"]?[qid!]?["claims"]?["P373"]?[0]?["mainsnak"]?["datavalue"]?["value"]?.GetValue<string>();
            if (cat is null) return Save(files);
            files.Insert(0, ("#cat", cat));
            var cats = new List<string> { "Category:" + cat };
            async Task<List<string>> Subs(string c) => (await Wm("commons", $"{CommonsApi}?action=query&list=categorymembers&cmtype=subcat&cmlimit=30&format=json&formatversion=2&cmtitle={HttpJson.Q(c)}", ct))
                ["query"]?["categorymembers"]?.AsArray().Select(x => x?["title"]?.GetValue<string>()).OfType<string>().ToList() ?? [];
            var level1 = (await Subs(cats[0])).Take(15).ToList();
            cats.AddRange(level1);
            // второй уровень: подкатегории частей объекта («… exterior details», «… interior» → фрески, двери, приделы) —
            // названия подкатегорий осмысленные, а имена файлов часто нет; исторические и «в искусстве» не раскрываем
            foreach (var c in level1.Where(c => !Regex.IsMatch(c, @"histor|in art|postcard|graffiti|map|plan|drawing", RegexOptions.IgnoreCase)).Take(6))
                cats.AddRange((await Subs(c)).Where(x => !cats.Contains(x)).Take(8));
            foreach (var c in cats)
            {
                var m = await Wm("commons", $"{CommonsApi}?action=query&list=categorymembers&cmtype=file&cmlimit=200&format=json&formatversion=2&cmtitle={HttpJson.Q(c)}", ct);
                // название подкатегории — тоже подпись предмета: файлы из неё получают имя категории
                var label = c == cats[0] ? "" : c["Category:".Length..];
                files.AddRange((m["query"]?["categorymembers"]?.AsArray() ?? []).Select(x => x?["title"]?.GetValue<string>()).OfType<string>()
                    .Where(t => Regex.IsMatch(t, @"\.(jpe?g|png|webp)$", RegexOptions.IgnoreCase)).Select(t => (t, label)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return files.DistinctBy(f => f.File).ToList(); }
        return Save(files);

        List<(string File, string Label)> Save(List<(string File, string Label)> list)
        {
            var result = list.DistinctBy(f => f.File).ToList();
            if (cache is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                File.WriteAllText(cache, System.Text.Json.JsonSerializer.Serialize(result.Select(f => new[] { f.File, f.Label })));
            }
            return result;
        }
    }

    async Task<CommonsFile?> CommonsInfo(string title, CancellationToken ct)
    {
        var root = await Wm("commons", $"{CommonsApi}?action=query&format=json&formatversion=2&prop=imageinfo&iiprop=url|extmetadata&iiurlwidth=1024&titles={HttpJson.Q(title)}", ct);
        var info = root["query"]?["pages"]?[0]?["imageinfo"]?[0];
        if (info is null) return null;
        string M(string key) => info["extmetadata"]?[key]?["value"]?.GetValue<string>() is { } v ? Regex.Replace(Regex.Replace(v, "<[^>]+>", " "), @"\s+", " ").Trim() : "";
        return new CommonsFile(info["thumburl"]?.GetValue<string>() ?? info["url"]?.GetValue<string>() ?? "", info["descriptionurl"]?.GetValue<string>() ?? "", M("ImageDescription"), M("LicenseShortName") is { Length: > 0 } l ? l : null);
    }

    async Task<GeoPoint?> WikidataLocation(string qid, CancellationToken ct)
    {
        var ent = await Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=claims&format=json", ct);
        var v = ent["entities"]?[qid]?["claims"]?["P625"]?[0]?["mainsnak"]?["datavalue"]?["value"];
        return v is null ? null : new GeoPoint(v["latitude"]!.GetValue<double>(), v["longitude"]!.GetValue<double>());
    }

    /// <summary>Хронология из знаний + старые фото PastVu, привязанные к этапу по году снимка.</summary>
    async Task Timeline(StoryObject obj, StoryResult r, ObjectKnowledge k, CancellationToken ct)
    {
        var events = k.Events.Where(e => e.Text.Length > 0 && e.SourceIds.Count > 0).OrderBy(e => e.Year is > 0 ? e.Year : int.MaxValue).ToList();
        r.Timeline = events.Where(e => e.SourceIds.Count > 0).Select(e => new StoryTimelineItem { Date = e.Date, Text = e.Text, Certainty = e.Certainty, SourceIds = MapIds(e.SourceIds, k, r) }).ToList();
        if (obj.Location is null) return;
        var refObj = obj.ToRef();
        var photos = await SafeAsync(() => pastvu.FindAsync(refObj, null, null, 12, ct), r, "PastVu") ?? [];
        var years = events.Select((e, i) => (I: i, Y: e.Year is > 0 ? e.Year : null)).Where(x => x.Y is not null).ToList();
        foreach (var ph in photos.Where(p => p.YearFrom is not null))
        {
            var media = new StoryMedia { Subject = obj.Name, Url = ph.Url, PageUrl = ph.PageUrl, Caption = ph.Caption, Source = ph.Attribution ?? "PastVu", Match = "probable" };
            // этап, к которому ближе всего по году снизу; иначе — «как было» в галерее
            var stage = years.Where(x => x.Y <= ph.YearFrom).OrderByDescending(x => x.Y).FirstOrDefault();
            if (stage.Y is not null && r.Timeline[stage.I].OldPhoto is null) r.Timeline[stage.I].OldPhoto = media;
            else if (r.Gallery.Count < 6) r.Gallery.Add(media);
        }
    }

    /// <summary>Факты, которых нет в тексте и в seenFactIds (без повторов рассказа).</summary>
    static void ExtraFacts(StoryResult r, ObjectKnowledge k, IReadOnlyList<string> seen)
    {
        var sentences = r.Steps.SelectMany(s => StoryChecks.Sentences(StoryChecks.StripCites(s.Text))).ToList();
        bool InText(string fact)
        {
            var nums = Regex.Matches(fact, @"\d{3,4}").Select(m => m.Value).ToList();
            return sentences.Any(s => FastText.Jaccard(s, fact) >= 0.25 || (nums.Count > 0 && nums.All(s.Contains) && FastText.Jaccard(s, fact) >= 0.12));
        }
        r.ExtraFacts = k.Facts.Where(f => f.SourceIds.Count > 0 && f.Certainty != "tradition" && !seen.Contains(f.Id) && !InText(f.Text))
            .OrderBy(f => f.Certainty == "fact" ? 0 : 1).Take(3)
            .Select(f => new KnowledgeFact { Id = f.Id, Text = f.Text, Certainty = f.Certainty, SourceIds = MapIds(f.SourceIds, k, r) }).ToList();
    }

    /// <summary>
    /// Номера источников знаний → номера фрагментов рассказа (по URL). Источник, которого нет среди фрагментов рассказа,
    /// добавляется в список источников карточки со своим текстом — чтобы каждую дату хронологии и доп. факт можно было проверить.
    /// </summary>
    static List<int> MapIds(IEnumerable<int> ids, ObjectKnowledge k, StoryResult r)
    {
        var result = new List<int>();
        lock (r.Fragments)
            foreach (var i in ids)
            {
                if (i < 1 || i > k.SourceUrls.Count) continue;
                var url = k.SourceUrls[i - 1];
                var n = r.Fragments.FirstOrDefault(f => f.Url == url)?.N;
                if (n is null && k.Sources.FirstOrDefault(f => f.Url == url) is { } src)
                {
                    n = r.Fragments.Count == 0 ? 1 : r.Fragments.Max(f => f.N) + 1;
                    r.Fragments.Add(src with { N = n.Value });
                }
                if (n is int v && !result.Contains(v)) result.Add(v);
            }
        return result;
    }

    static async Task<T?> SafeAsync<T>(Func<Task<T>> f, StoryResult r, string what)
    {
        try { return await f(); }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or TaskCanceledException or InvalidOperationException or NullReferenceException)
        {
            r.Warnings.Add($"Обогащение ({what}) не удалось: {(ex as ProviderException)?.Code ?? ex.GetType().Name}.");
            return default;
        }
    }
}
