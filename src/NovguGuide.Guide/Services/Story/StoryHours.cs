using System.Text.RegularExpressions;
using NovguGuide.Guide.Providers.Real;

namespace NovguGuide.Guide.Services.Story;

/// <summary>
/// Режим работы точек «Куда дальше» — только из данных, без модели: тег opening_hours OpenStreetMap (переведён на русский),
/// иначе дословный фрагмент найденной страницы с часами (Tavily) с указанием сайта. Не нашли — поле пустое, ничего не придумываем.
/// </summary>
public static class StoryHours
{
    static readonly (string En, string Ru)[] Days =
        [("Mo", "пн"), ("Tu", "вт"), ("We", "ср"), ("Th", "чт"), ("Fr", "пт"), ("Sa", "сб"), ("Su", "вс"), ("PH", "праздники"), ("SH", "каникулы")];
    static readonly (string En, string Ru)[] Months =
        [("Jan", "янв"), ("Feb", "фев"), ("Mar", "мар"), ("Apr", "апр"), ("May", "мая"), ("Jun", "июн"), ("Jul", "июл"), ("Aug", "авг"), ("Sep", "сен"), ("Oct", "окт"), ("Nov", "ноя"), ("Dec", "дек")];

    /// <summary>opening_hours OSM → «пн–пт 10:00–18:00; сб, вс выходной». Непонятные части остаются как есть.</summary>
    public static string Human(string raw)
    {
        var t = raw.Trim();
        if (t == "24/7") return "круглосуточно";
        foreach (var (en, ru) in Days) t = Regex.Replace(t, $@"\b{en}\b", ru);
        foreach (var (en, ru) in Months) t = Regex.Replace(t, $@"\b{en}\b", ru);
        t = Regex.Replace(t, @"(\p{L}{2})\[-1\]", "последн. $1 месяца");
        t = Regex.Replace(t, @"(\p{L}{2})\[(\d)\]", "$2-й $1 месяца");
        t = Regex.Replace(t, @"\b(off|closed)\b", "выходной", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"(\p{L}{2})-(\p{L}{2})", "$1–$2");
        t = Regex.Replace(t, @"(\d{1,2}:\d{2})-(\d{1,2}:\d{2})", "$1–$2");
        t = Regex.Replace(t, @"\s*;\s*", "; ");
        t = Regex.Replace(t, @"""([^""]*)""", "($1)");
        return t;
    }

    static readonly Regex TimeRange = new(@"(?<!\d)([01]?\d|2[0-4])[:.][0-5]\d\s*(?:[–—-]|до)\s*([01]?\d|2[0-4])[:.][0-5]\d(?!\d)", RegexOptions.Compiled);
    static readonly Regex HoursWord = new(@"режим работы|часы работы|время работы|открыт|работает|ежедневно|выходн|понедельник|вторник|сред[аы]|четверг|пятниц|суббот|воскресен|пн|вт|ср|чт|пт|сб|вс", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex Strong = new(@"режим работы|часы работы|время работы|график работы|открыт|ежедневно|понедельник|\bпн\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Страница про нужный город: в тексте названы все значимые слова города (основы), либо адрес страницы содержит
    /// транслитерацию города целиком (veliky-novgorod, velikiy_novgorod…). Совпадения одной части («Новгород») мало — есть Нижний.
    /// </summary>
    public static bool InCity(string url, string text, string city)
    {
        var words = Regex.Matches(city.ToLowerInvariant(), @"\p{L}{3,}").Select(m => m.Value).ToList();
        if (words.Count == 0) return true;
        if (StoryChecks.Mentions(text, new KnowledgeSubject { Name = city })) return true;
        var u = Uri.UnescapeDataString(url).ToLowerInvariant();
        if (StoryChecks.Mentions(u.Replace('-', ' ').Replace('_', ' ').Replace('/', ' '), new KnowledgeSubject { Name = city })) return true;
        var tr = words.Select(Translit).ToList();
        // в адресе — основы всех слов города подряд или через разделитель
        return tr.All(t => u.Contains(t[..Math.Min(5, t.Length)]));
    }

    static string Translit(string w)
    {
        var map = new Dictionary<char, string>
        {
            ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e", ['ж'] = "zh", ['з'] = "z", ['и'] = "i", ['й'] = "y", ['к'] = "k",
            ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts",
            ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "sch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu", ['я'] = "ya",
        };
        return string.Concat(w.Select(c => map.TryGetValue(c, out var v) ? v : c.ToString()));
    }

    /// <summary>
    /// Поиск часов в сети: дословный фрагмент с промежутком времени и словами о режиме, со страницы, где названа сама точка.
    /// Возвращает (фрагмент, адрес страницы) или null.
    /// </summary>
    static readonly Regex OtherPlace = new(@"район|област|\bобл\.|деревн|\bсело\b|\bсела\b|\bд\.\s|пос[её]л|\bс\.\s\p{Lu}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<(string Text, string Url)?> WebAsync(TavilySource tavily, string name, string city, string? street, CancellationToken ct)
    {
        if (!tavily.IsConfigured) return null;
        var res = await tavily.SearchAsync($"{name} {city} режим работы часы работы", 5, ct, timeoutSeconds: 10);
        var subject = new KnowledgeSubject { Name = name };
        foreach (var hit in res.Value.OrderByDescending(h => h.Score))
        {
            var full = Regex.Replace(hit.Content ?? "", @"\s+", " ");
            if (!StoryChecks.Mentions(hit.Title + " " + full, subject)) continue;   // страница должна быть про эту точку
            if (!InCity(hit.Url, hit.Title + " " + full, city)) continue;           // и про этот город (одноимённые храмы есть в других городах)
            // страница-список (каталог мест): разделы по заголовкам и разрывам выдержки; если разделов несколько —
            // берём только те, где названа сама точка (иначе часы соседней записи припишутся ей)
            var parts = Regex.Split(hit.Content ?? "", @"(?m)^\s*#{1,6}\s|\[\.\.\.\]|\[…\]")
                .Select(x => Regex.Replace(x, @"\s+", " ").Trim()).Where(x => x.Length > 0).ToList();
            var sections = parts.Count <= 1 ? [full] : parts.Where(x => StoryChecks.Mentions(x, subject)).ToList();
            foreach (var text in sections)
            {
            // адрес точки известен — улица должна быть рядом (одноимённые храмы есть и в одном городе)
            if (street is { Length: > 0 } && !StoryChecks.Mentions(text, new KnowledgeSubject { Name = street })) continue;
            foreach (Match m in TimeRange.Matches(text))
            {
                var from = Math.Max(0, m.Index - 90);
                var to = Math.Min(text.Length, m.Index + m.Length + 70);
                var window = text[from..to];
                if (!HoursWord.IsMatch(window)) continue;
                if (OtherPlace.IsMatch(window)) continue;   // рядом с часами — другой район/деревня: это другое место
                // обрезаем по границам слов, без выдумок: фрагмент дословный
                // начинаем с ближайшего слова о режиме перед временем («Часы работы:», «ежедневно», «ПН:»), а не с середины чужой фразы
                var lead = Strong.Matches(text[from..m.Index]).LastOrDefault();
                if (lead is not null) { from += lead.Index; window = text[from..to]; }
                var start = from == 0 || lead is not null ? 0 : window.IndexOf(' ') + 1;
                // конец — на первой точке после последнего промежутка времени в окне (дальше обычно уже не про часы)
                var lastTime = TimeRange.Matches(window).Last();
                var dot = window.IndexOf(". ", lastTime.Index + lastTime.Length, StringComparison.Ordinal);
                var end = dot >= 0 ? dot : to == text.Length ? window.Length : window.LastIndexOf(' ');
                var cut = end < window.Length - 1;
                var snippet = window[start..Math.Max(start, end)].Trim(' ', ',', ';', '.', '|', '-');
                // фразы, верные только на день, когда страницу скачали («Открывается завтра в», «Сейчас открыто»), — убрать
                snippet = Regex.Replace(snippet, @"(?i)(открывается|откроется)\s+(завтра|сегодня|в понедельник|во вторник|в среду|в четверг|в пятницу|в субботу|в воскресенье)\s*(в\s+)?|сейчас (открыто|закрыто)[.,]?\s*", "").Trim();
                // хвост — начало следующего поля страницы («· Электронная почта:», «Адрес:») — убрать
                snippet = Regex.Replace(snippet, @"[\s·|,;]+[^.:·|]{0,40}:$", "").Trim(' ', '·', '|', ',', ';');
                if (snippet.Length > 0) snippet = char.ToUpperInvariant(snippet[0]) + snippet[1..];
                // в фрагменте началась другая запись списка («- Рейтинг:», «- Адрес:») — обрезать
                snippet = Regex.Replace(snippet, @"\s+-\s+[^.]{0,30}:.*$", "").Trim(' ', '-', ',', ';');
                return (TextNorm.Truncate((from > 0 && lead is null ? "…" : "") + snippet + (cut && dot < 0 ? "…" : ""), 200), hit.Url);
            }
            }
        }
        return null;
    }
}
