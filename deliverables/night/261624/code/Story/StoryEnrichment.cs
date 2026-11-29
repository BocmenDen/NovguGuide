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

    // Wikimedia отвечает 429 на частые запросы: не чаще одного в секунду на весь процесс и повтор после паузы
    static readonly SemaphoreSlim WmGate = new(1, 1);
    static DateTime wmNext = DateTime.MinValue;

    async Task<JsonNode> Wm(string provider, string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await WmGate.WaitAsync(ct);
            try
            {
                var wait = wmNext - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                wmNext = DateTime.UtcNow.AddSeconds(1.5);
            }
            finally { WmGate.Release(); }
            try { return await HttpJson.GetAsync(http, provider, url, guide.Sources.TimeoutSeconds, ct); }
            catch (ProviderException ex) when (ex.Code == "provider_rate_limited" && attempt < 5) { await Task.Delay(TimeSpan.FromSeconds(6 * attempt), ct); }
        }
    }
    const string WdApi = "https://www.wikidata.org/w/api.php";
    const string CommonsApi = "https://commons.wikimedia.org/w/api.php";

    public async Task RunAsync(StoryObject obj, StoryResult r, ObjectKnowledge? k, IReadOnlyList<string> seenFactIds, CancellationToken ct)
    {
        if (obj.Location is null && obj.Id.StartsWith("wd:")) obj.Location = await SafeAsync(() => WikidataLocation(obj.Id[3..], ct), r, "координаты Wikidata");
        var coverTask = obj.Id.StartsWith("wd:") ? Cover(obj, r, ct) : Task.CompletedTask;
        var photosTask = k is null ? Task.CompletedTask : SubjectPhotos(obj, r, k, ct);
        var timelineTask = k is null ? Task.CompletedTask : Timeline(obj, r, k, ct);
        if (k is not null) ExtraFacts(r, k, seenFactIds);
        await Task.WhenAll(coverTask, photosTask, timelineTask);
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
            var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes("v4|" + obj.Id + "|" + s.Name))).ToLowerInvariant();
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

    Task<List<(string File, string Caption)>>? articleImages;
    /// <summary>Иллюстрации статьи русской Википедии об объекте: файл и подпись (один раз на объект).</summary>
    Task<List<(string File, string Caption)>> ArticleImages(StoryObject obj, CancellationToken ct) => articleImages ??= LoadArticleImages(obj, ct);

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

    Task<List<(string File, string Label)>>? categoryFiles;
    /// <summary>Файлы категории объекта на Commons и её подкатегорий первого уровня (один раз на объект).</summary>
    Task<List<(string File, string Label)>> CategoryFiles(StoryObject obj, CancellationToken ct) => categoryFiles ??= LoadCategoryFiles(obj, ct);

    async Task<List<(string File, string Label)>> LoadCategoryFiles(StoryObject obj, CancellationToken ct)
    {
        var files = new List<(string File, string Label)>();
        if (!obj.Id.StartsWith("wd:")) return files;
        try
        {
            var qid = obj.Id[3..];
            var ent = await Wm("wikidata", $"{WdApi}?action=wbgetentities&ids={qid}&props=claims&format=json", ct);
            var cat = ent["entities"]?[qid]?["claims"]?["P373"]?[0]?["mainsnak"]?["datavalue"]?["value"]?.GetValue<string>();
            if (cat is null) return files;
            var cats = new List<string> { "Category:" + cat };
            var sub = await Wm("commons", $"{CommonsApi}?action=query&list=categorymembers&cmtype=subcat&cmlimit=30&format=json&formatversion=2&cmtitle={HttpJson.Q("Category:" + cat)}", ct);
            cats.AddRange((sub["query"]?["categorymembers"]?.AsArray() ?? []).Select(x => x?["title"]?.GetValue<string>()).OfType<string>().Take(15));
            foreach (var c in cats)
            {
                var m = await Wm("commons", $"{CommonsApi}?action=query&list=categorymembers&cmtype=file&cmlimit=200&format=json&formatversion=2&cmtitle={HttpJson.Q(c)}", ct);
                // название подкатегории — тоже подпись предмета: файлы из неё получают имя категории
                var label = c == cats[0] ? "" : c["Category:".Length..];
                files.AddRange((m["query"]?["categorymembers"]?.AsArray() ?? []).Select(x => x?["title"]?.GetValue<string>()).OfType<string>()
                    .Where(t => Regex.IsMatch(t, @"\.(jpe?g|png|webp)$", RegexOptions.IgnoreCase)).Select(t => (t, label)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return files.DistinctBy(f => f.File).ToList();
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
