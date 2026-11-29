using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>Страница-кандидат: Википедия (по API) или текст страницы из Tavily extract / фрагменты Tavily search.</summary>
public sealed record FastPage(string Url, string Title, string Query, double SearchScore, List<string> Chunks, bool IsWikipedia = false, List<string>? AllWindows = null);

/// <summary>Отказ от источника и причина (диагностика).</summary>
public sealed record FastRejected(string Url, string Reason);

/// <summary>
/// Отбор фрагментов кодом: надёжность сайта, совпадение с интересами, отсев «про другой храм», повторов и
/// второго блога; добор окна Википедии под интерес, если его не закрыл ни один фрагмент.
/// </summary>
public static partial class FragmentSelector
{
    public static readonly Dictionary<string, string[]> Lexicon = new()
    {
        ["architecture"] = ["архитект", "кладк", "купол", "глав", "апсид", "барабан", "стен", "свод", "фасад", "портал", "двер", "врат", "галере",
                            "притвор", "паперт", "столп", "хоры", "известняк", "плинф", "цемянк", "лопатк", "закомар", "башн", "нефов", "крестово", "сруб", "изб"],
        ["icons"] = ["икон", "фреск", "роспис", "живопис", "мозаик", "образ", "знамен", "вседерж", "пророк", "иконостас", "святых", "лик", "богоматер", "феофан"],
        ["history"] = ["постро", "заложен", "освящ", "век", "летопис", "войн", "пожар", "разруш", "реставр", "возвращ", "музей", "кремл", "детин",
                       "князь", "князя", "епископ", "архиеп", "владык", "мастер", "зодч", "царь"],
        ["people"] = ["князь", "князя", "владимир", "ярослав", "епископ", "архиеп", "владык", "митропол", "мастер", "иконопис", "зодч", "царь", "иван", "борис"],
        ["legends"] = ["легенд", "предани", "сказани", "чудо", "чудес", "голуб", "рука", "сжат", "десниц", "знамен", "спасл", "рассказ", "поверь"],
        ["views"] = ["виден", "видно", "посмотр", "купол", "золот", "глав", "крест", "врат", "двер", "голуб", "вход", "панорам"],
    };

    static readonly string[] Tier1 = ["novgorodmuseum.ru", "museum", "wikipedia.org", "cerkov.ru", "pushkinskijdom", "archaeolog.ru", "cyberleninka", "heritage-institute",
                                      "ras.ru", "novsu.ru", "elibrary", "culture.ru", "pravenc.ru", "sofia-novgorod", "sobory.ru", "pstgu.ru", "drevlit"];
    static readonly string[] Low = ["livejournal", "dzen", "otzovik", "travel", "trip", "kp.ru", "aif.ru", "rbcrealty", "naukatv", "news", "ria.ru", "tass.ru"];
    static readonly string[] Overview = ["wikipedia.org", "novgorodmuseum.ru", "cerkov.ru", "culture.ru", "pravenc.ru", "sobory.ru"];
    static readonly string[] OtherCities = ["киев", "вологд", "полоцк", "тобольск", "стамбул", "болгар"];
    static readonly string[] OtherTemples = ["георгиевск", "николо-дворищенск", "никольск", "благовещен", "спаса", "юрьев", "антониев", "нередиц", "успенск",
                                             "знаменск", "ильин", "софийск", "параскев", "федора стратилат"];
    public static readonly string[] Mirrors = ["dic.academic.ru", "ruwiki.ru", "wiki2.org", "wikiwand.com", "wiki5.ru", "books.google"];

    public static string Host(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        var h = u.Host.ToLowerInvariant();
        if (h.StartsWith("www.")) h = h[4..];
        if (h.StartsWith("m.")) h = h[2..];
        return h;
    }

    public static double TierBonus(string url)
    {
        var h = Host(url);
        if (Tier1.Any(x => h.Contains(x) || url.Contains(x))) return 0.3;
        if (Low.Any(h.Contains)) return -0.4;
        return 0;
    }

    public static int Hits(string text, string interest) =>
        Lexicon.TryGetValue(interest, out var lex) ? FastText.Stems(text).Count(w => lex.Any(l => w.StartsWith(l[..Math.Min(5, l.Length)]) || l.StartsWith(w))) : 0;

    public static double InterestScore(string text, IReadOnlyList<string> interests)
    {
        var lex = interests.SelectMany(i => Lexicon.GetValueOrDefault(i, [])).ToList();
        var s = FastText.Stems(text);
        return s.Count(w => lex.Any(l => w.StartsWith(l[..Math.Min(5, l.Length)]) || l.StartsWith(w))) / Math.Sqrt(Math.Max(s.Count, 1));
    }

    /// <summary>Окна ~900 символов из абзацев длиннее 80 символов (абзацы чистятся и отсеиваются как мусор).</summary>
    public static List<string> Windows(string text, int size = 900)
    {
        var paras = text.Split('\n').Select(FastText.Clean).Where(p => p.Length > 80 && !FastText.Junk(p)).ToList();
        var windows = new List<string>(); var cur = "";
        foreach (var p in paras)
        {
            if (cur.Length + p.Length > size && cur.Length > 0) { windows.Add(cur); cur = ""; }
            cur += (cur.Length > 0 ? " " : "") + p;
        }
        if (cur.Length > 0) windows.Add(cur);
        return windows;
    }

    public static string NormalizeUrl(string url) => Uri.UnescapeDataString(url).Split('#')[0].TrimEnd('/');

    /// <summary>Выбрать до <paramref name="maxFragments"/> фрагментов и пронумеровать их с 1.</summary>
    public static (List<FastFragment> Picked, List<FastRejected> Rejected) Select(
        IReadOnlyList<FastPage> pages, Regex ours, IReadOnlyList<string> interests, bool needLegends, int maxFragments = 6, int fragmentChars = 1500,
        IReadOnlyList<string>? cover = null)
    {
        var rejected = new List<FastRejected>();
        var byUrl = new Dictionary<string, FastFragment>();
        var wikiKey = pages.FirstOrDefault(p => p.IsWikipedia) is { } w ? NormalizeUrl(w.Url) : null;
        foreach (var p in pages)
        {
            var url = wikiKey is not null && p.Url.Contains("wikipedia.org") ? wikiKey : NormalizeUrl(p.Url);
            if (byUrl.TryGetValue(url, out var b))
            {
                b.TavilyScore = Math.Max(b.TavilyScore, p.SearchScore);
                b.Chunks.AddRange(p.Chunks.Where(x => b.Chunks.All(y => FastText.Jaccard(x, y) < 0.5)));
            }
            else byUrl[url] = new FastFragment { Url = url, Title = p.Title, Query = p.Query, TavilyScore = p.SearchScore, Chunks = [.. p.Chunks], AllWindows = p.AllWindows ?? [] };
        }
        var pool = new List<FastFragment>();
        foreach (var c in byUrl.Values)
        {
            var all = string.Join(" ", c.Chunks).ToLowerInvariant();
            if (OtherCities.Any(x => c.Title.ToLowerInvariant().Contains(x)) || !ours.IsMatch(c.Title.ToLowerInvariant() + " " + all))
            { rejected.Add(new(c.Url, "не про этот объект")); continue; }
            var chunks = c.Query == "wikipedia"
                ? c.Chunks.Take(1).Concat(c.Chunks.Skip(1).OrderByDescending(x => InterestScore(x, interests))).ToList()
                : c.Chunks.OrderByDescending(x => InterestScore(x, interests)).ToList();
            var text = "";
            foreach (var ch in chunks.Take(Math.Max(2, fragmentChars / 700)))
            {
                var room = fragmentChars - text.Length;
                if (room < 300) break;
                text += (text.Length > 0 ? "\n…\n" : "") + ch[..Math.Min(room, ch.Length)];
            }
            var lower = text.ToLowerInvariant();
            var oursCount = ours.Matches(lower).Count;
            var others = OtherTemples.Where(x => !ours.IsMatch(x)).ToList();
            var othersCount = others.Count == 0 ? 0 : Regex.Matches(lower, "(?:" + string.Join("|", others.Select(Regex.Escape)) + @")\w*\s+(?:собор|церк|монастыр|храм)").Count;
            if (othersCount > oursCount) { rejected.Add(new(c.Url, $"фрагмент о другом храме ({othersCount} против {oursCount})")); continue; }
            c.Text = text;
            c.Score = Math.Round(c.TavilyScore + TierBonus(c.Url) + 0.5 * InterestScore(text, interests) + (c.Query == "wikipedia" ? 0.4 : 0), 3);
            c.IsOverview = Overview.Any(c.Url.Contains);
            c.Host = Host(c.Url);
            pool.Add(c);
        }
        pool = pool.OrderByDescending(c => c.Score).ToList();
        var picked = new List<FastFragment>();
        foreach (var c in pool)
        {
            if (picked.Any(p => p.Host == c.Host)) { rejected.Add(new(c.Url, $"уже есть источник с {c.Host}")); continue; }
            var dup = picked.FirstOrDefault(p => FastText.Jaccard(p.Text, c.Text) >= 0.30);
            if (dup is not null) { rejected.Add(new(c.Url, $"повтор {dup.Host}")); continue; }
            if (TierBonus(c.Url) < 0 && picked.Any(p => TierBonus(p.Url) < 0)) { rejected.Add(new(c.Url, "уже есть один блог/СМИ")); continue; }
            if (picked.Count >= maxFragments) { rejected.Add(new(c.Url, "ниже порога отбора")); continue; }
            picked.Add(c);
        }
        // покрытие интересов: окно Википедии под интерес или замена слабого фрагмента
        var need = interests.Concat(needLegends && !interests.Contains("legends") ? ["legends"] : Array.Empty<string>()).ToList();
        foreach (var it in need)
        {
            if (picked.Any(p => Hits(p.Text, it) >= 2)) continue;
            var wp = picked.FirstOrDefault(p => p.AllWindows.Count > 0);
            if (wp is not null)
            {
                var best = wp.AllWindows.OrderByDescending(x => Hits(x, it)).First();
                if (Hits(best, it) >= 2 && !wp.Text.Contains(best)) { wp.Text += "\n…\n" + best[..Math.Min(900, best.Length)]; continue; }
            }
            var alt = pool.FirstOrDefault(c => !picked.Contains(c) && Hits(c.Text, it) >= 2 && TierBonus(c.Url) >= 0 && picked.All(p => FastText.Jaccard(c.Text, p.Text) < 0.30));
            if (alt is null) continue;
            var drop = picked.Where(p => !p.IsOverview).OrderBy(p => p.Score).FirstOrDefault();
            if (drop is not null && picked.Count >= maxFragments)
            {
                rejected.Add(new(drop.Url, $"заменён ради интереса «{it}»"));
                picked[picked.IndexOf(drop)] = alt;
            }
            else picked.Add(alt);
        }
        // остальные темы карточки (не фокус): только окно Википедии, без замены фрагментов, отобранных под фокус
        foreach (var it in (cover ?? []).Where(t => !need.Contains(t) && Lexicon.ContainsKey(t)))
        {
            if (picked.Any(p => Hits(p.Text, it) >= 2)) continue;
            var wp = picked.FirstOrDefault(p => p.AllWindows.Count > 0);
            var best = wp?.AllWindows.OrderByDescending(x => Hits(x, it)).First();
            if (wp is not null && best is not null && Hits(best, it) >= 2 && !wp.Text.Contains(best)) wp.Text += "\n…\n" + best[..Math.Min(700, best.Length)];
        }
        for (var i = 0; i < picked.Count; i++) picked[i].N = i + 1;
        return (picked, rejected);
    }

    /// <summary>Покрытие темы отобранными фрагментами по числу слов словаря темы: ≥8 high, ≥3 medium, иначе low.</summary>
    public static Dictionary<string, string> Coverage(IReadOnlyList<FastFragment> picked, IEnumerable<string> topics) =>
        topics.Distinct().ToDictionary(t => t, t => picked.Sum(p => Hits(p.Text, t)) switch { >= 8 => "high", >= 3 => "medium", _ => "low" });

    /// <summary>Шаблон «свой объект» из названия: отличительные основы слов («софийск», «спаса», «ильин»).</summary>
    public static Regex OursPattern(string name, IEnumerable<string>? aliases = null)
    {
        string[] generic = ["собор", "церковь", "церкви", "храм", "музей", "великий", "новгород", "улице", "улица", "монастырь", "памятник", "деревянного", "зодчества"];
        var stems = new[] { name }.Concat(aliases ?? []).SelectMany(n => Regex.Matches(n.ToLowerInvariant(), @"[а-яё]{4,}").Select(m => m.Value))
            .Where(w => !generic.Contains(w)).Select(w => w[..Math.Min(w.Length, w.Length >= 7 ? 6 : 5)]).Distinct().ToList();
        if (stems.Count == 0) stems.Add(Regex.Escape(name.ToLowerInvariant()));
        return new Regex(string.Join("|", stems.Select(Regex.Escape)), RegexOptions.IgnoreCase);
    }
}
