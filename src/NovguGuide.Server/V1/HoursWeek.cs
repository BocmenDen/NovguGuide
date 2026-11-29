using System.Text.RegularExpressions;

namespace NovguGuide.Server.V1;

/// <summary>
/// Разбор режима работы в дни недели (стандарт v1, Hours.week). Два входа: тег OSM <c>opening_hours</c> и русский текст,
/// найденный на сайте. Разбор консервативный: если хоть одна часть строки непонятна (сезоны, даты, «перерыв», восход…),
/// возвращается null — тогда у клиента есть только text. Ничего не додумывается: день без данных — null.
/// </summary>
public static class HoursWeek
{
    public static readonly string[] Keys = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
    static readonly string[] Osm = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];

    public sealed record Result(Dictionary<string, List<TimeSpanV1>?> Week, List<string> Exceptions);

    // ---------------- OSM opening_hours ----------------

    static readonly Regex OsmTime = new(@"^(\d{1,2}):(\d{2})-(\d{1,2}):(\d{2})$", RegexOptions.Compiled);
    static readonly Regex OsmDays = new(@"^(Mo|Tu|We|Th|Fr|Sa|Su)(-(Mo|Tu|We|Th|Fr|Sa|Su))?$", RegexOptions.Compiled);
    static readonly Regex OsmNth = new(@"^(Mo|Tu|We|Th|Fr|Sa|Su)\[(-?\d)\]$", RegexOptions.Compiled);

    /// <summary>opening_hours OSM → неделя и исключения; null — не удалось разобрать надёжно.</summary>
    public static Result? FromOsm(string? raw, string language = "ru")
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        var week = Keys.ToDictionary(k => k, _ => (List<TimeSpanV1>?)null);
        var exceptions = new List<string>();
        if (t == "24/7")
        {
            foreach (var k in Keys) week[k] = [new("00:00", "24:00")];
            return new(week, exceptions);
        }
        if (t.Contains("||") || t.Contains('"') || t.Contains('+')) return null;
        foreach (var ruleRaw in t.Split(';'))
        {
            var rule = ruleRaw.Trim();
            if (rule.Length == 0) continue;
            // «Mo-Fr 10:00-18:00», «Sa,Su off», «10:00-18:00», «PH off», «We[-1] off»
            var m = Regex.Match(rule, @"^(?:(?<days>[A-Z][A-Za-z\[\]\-,0-9]*)\s+)?(?<val>off|closed|(?:\d{1,2}:\d{2}-\d{1,2}:\d{2})(?:\s*,\s*\d{1,2}:\d{2}-\d{1,2}:\d{2})*)$");
            if (!m.Success) return null;
            var daysPart = m.Groups["days"].Success ? m.Groups["days"].Value.Trim().TrimEnd(':') : "";
            var val = m.Groups["val"].Value;
            List<TimeSpanV1>? ranges;
            if (val is "off" or "closed") ranges = [];
            else
            {
                ranges = [];
                foreach (var part in val.Split(',', StringSplitOptions.TrimEntries))
                {
                    var tm = OsmTime.Match(part);
                    if (!tm.Success || !ValidTime(tm.Groups[1].Value, tm.Groups[2].Value) || !ValidTime(tm.Groups[3].Value, tm.Groups[4].Value)) return null;
                    ranges.Add(new(Norm(tm.Groups[1].Value, tm.Groups[2].Value), Norm(tm.Groups[3].Value, tm.Groups[4].Value)));
                }
            }
            if (daysPart.Length == 0)
            {
                foreach (var k in Keys) week[k] = Copy(ranges);
                continue;
            }
            foreach (var sel in daysPart.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (sel == "PH") { exceptions.Add(Exception(language, "ph", null, ranges)); continue; }
                if (sel == "SH") { exceptions.Add(Exception(language, "sh", null, ranges)); continue; }
                if (OsmNth.Match(sel) is { Success: true } nth)
                {
                    exceptions.Add(Exception(language, "nth", (Array.IndexOf(Osm, nth.Groups[1].Value), int.Parse(nth.Groups[2].Value)), ranges));
                    continue;
                }
                var dm = OsmDays.Match(sel);
                if (!dm.Success) return null;   // месяцы, даты, недели — сезонный режим: только текст
                var from = Array.IndexOf(Osm, dm.Groups[1].Value);
                var to = dm.Groups[3].Success ? Array.IndexOf(Osm, dm.Groups[3].Value) : from;
                for (int i = from, n = 0; n < 7; i = (i + 1) % 7, n++)
                {
                    week[Keys[i]] = Copy(ranges);
                    if (i == to) break;
                }
            }
        }
        return new(week, exceptions);
    }

    static List<TimeSpanV1> Copy(List<TimeSpanV1> l) => [.. l];
    static bool ValidTime(string h, string m) => int.Parse(h) <= 24 && int.Parse(m) < 60 && !(int.Parse(h) == 24 && int.Parse(m) > 0);
    static string Norm(string h, string m) => $"{int.Parse(h):00}:{m}";

    static readonly string[] RuDayGen = ["понедельник", "вторник", "среда", "четверг", "пятница", "суббота", "воскресенье"];
    static readonly string[] EnDay = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];

    static string Exception(string lang, string kind, (int Day, int N)? nth, List<TimeSpanV1> ranges)
    {
        var en = lang == "en";
        var what = kind switch
        {
            "ph" => en ? "public holidays" : "праздничные дни",
            "sh" => en ? "school holidays" : "школьные каникулы",
            _ => nth!.Value.N == -1
                ? (en ? $"last {EnDay[nth.Value.Day]} of the month" : $"последн{(nth.Value.Day is 2 or 4 or 5 ? "яя" : nth.Value.Day == 6 ? "ее" : "ий")} {RuDayGen[nth.Value.Day]} месяца")
                : (en ? $"{Ordinal(nth.Value.N)} {EnDay[nth.Value.Day]} of the month" : $"{nth.Value.N}-{(nth.Value.Day is 2 or 4 or 5 ? "я" : nth.Value.Day == 6 ? "е" : "й")} {RuDayGen[nth.Value.Day]} месяца"),
        };
        var value = ranges.Count == 0 ? (en ? "closed" : "выходной") : string.Join(", ", ranges.Select(r => $"{r.Open}–{r.Close}"));
        return $"{what} — {value}";
    }

    static string Ordinal(int n) => n switch { 1 => "1st", 2 => "2nd", 3 => "3rd", _ => $"{n}th" };

    // ---------------- русский текст с сайта ----------------

    static readonly (string Rx, int Day)[] RuDays =
    [
        (@"понедельник\w*|пн\.?", 0), (@"вторник\w*|вт\.?", 1), (@"сред[аыу]|ср\.?", 2), (@"четверг\w*|чт\.?", 3),
        (@"пятниц\w*|пт\.?", 4), (@"суббот\w*|сб\.?", 5), (@"воскресень\w*|вс\.?", 6),
    ];

    static int? RuDay(string w)
    {
        foreach (var (rx, d) in RuDays)
            if (Regex.IsMatch(w, $"^(?:{rx})$", RegexOptions.IgnoreCase)) return d;
        return null;
    }

    const string DayWord = @"(?:понедельник\w*|вторник\w*|сред[аыу]|четверг\w*|пятниц\w*|суббот\w*|воскресень\w*|пн\.?|вт\.?|ср\.?|чт\.?|пт\.?|сб\.?|вс\.?)";
    static readonly Regex Time = new(@"(?<!\d)([01]?\d|2[0-4])[:.]([0-5]\d)(?!\d)", RegexOptions.Compiled);
    // слова, при которых текст не разбирается: сезонность, перерывы, кассы, особые дни
    static readonly Regex Unsafe = new(@"перерыв|обед|касс|сеанс|летн|зимн|летом|зимой|сезон|кроме|последн|санитарн|праздн|январ|феврал|март|апрел|ма[яй]\b|июн|июл|август|сентябр|октябр|ноябр|декабр|по записи|по предварит|экскурс|служб|богослуж|литурги|вечерн|утрен|\bдо \d+ (?:лет|чел)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Русский текст режима («Вт–Вс 10:00–18:00, пн — выходной») → неделя; null — разобрать надёжно не удалось.</summary>
    public static Result? FromRussian(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // обрезанный фрагмент страницы («…ежедневно», «18:00…») — неизвестно, что было рядом
        if (text.Contains('…') || text.Contains("...")) return null;
        var t = Regex.Replace(text.ToLowerInvariant().Replace('ё', 'е'), @"\s+", " ").Trim().Trim('.');
        if (Unsafe.IsMatch(t)) return null;
        t = Regex.Replace(t, @"^(?:режим работы|часы работы|время работы|график работы)\s*[:\-—–]?\s*", "");
        // разделы «дни: время» разделены «;», «,» перед днём, «.» перед днём
        var parts = Regex.Split(t, $@"\s*[;|]\s*|\s*[,.]\s*(?={DayWord}\b|ежедневно|без выходных)|\s+(?=выходн\w*\s*[:\-—–]\s*{DayWord})");
        var week = Keys.ToDictionary(k => k, _ => (List<TimeSpanV1>?)null);
        var anyTime = false;
        foreach (var raw in parts.Select(p => p.Trim(' ', ',', '.', ':')).Where(p => p.Length > 0))
        {
            var p = raw;
            List<int>? days = null;
            List<TimeSpanV1>? value = null;
            // «выходной: пн, вт» / «выходные — пн»
            var off = Regex.Match(p, $@"^выходн\w*\s*(?:день|дни)?\s*[:\-—–]?\s*(?<d>{DayWord}(?:\s*(?:,|и|[–—-])\s*{DayWord})*)$");
            if (off.Success) { days = Days(off.Groups["d"].Value); value = []; }
            else
            {
                var m = Regex.Match(p, $@"^(?<d>ежедневно|без выходных|(?:с\s+)?{DayWord}(?:\s*(?:,|и|[–—-]|по)\s*{DayWord})*)?\s*[:\-—–]?\s*(?<v>.*)$");
                if (!m.Success) return null;
                var dpart = m.Groups["d"].Value.Trim();
                var v = m.Groups["v"].Value.Trim(' ', ':', '-', '—', '–');
                days = dpart.Length == 0 || dpart is "ежедневно" or "без выходных" ? [0, 1, 2, 3, 4, 5, 6] : Days(dpart);
                if (dpart.Length == 0 && v.Length == 0) return null;
                if (Regex.IsMatch(v, @"^(?:—\s*)?(?:выходн\w*|закрыт\w*|не работает)(?:\s*д(?:ень|ни))?$")) value = [];
                else
                {
                    var times = Time.Matches(v);
                    if (times.Count == 0 || times.Count % 2 == 1) return null;
                    // остаток после времени — только связки «с», «до», тире, запятые
                    var rest = Time.Replace(v, " ");
                    if (!Regex.IsMatch(rest, @"^[\sсдо,–—\-и]*$")) return null;
                    value = [];
                    for (int i = 0; i < times.Count; i += 2)
                    {
                        string N(Match x) => $"{int.Parse(x.Groups[1].Value):00}:{x.Groups[2].Value}";
                        value.Add(new(N(times[i]), N(times[i + 1])));
                    }
                    anyTime = true;
                }
            }
            if (days is null || days.Count == 0 || value is null) return null;
            foreach (var d in days) week[Keys[d]] = Copy(value);
        }
        return anyTime ? new(week, []) : null;
    }

    static List<int>? Days(string s)
    {
        s = Regex.Replace(s.Trim(), @"^с\s+", "");
        var result = new List<int>();
        foreach (var chunk in Regex.Split(s, @"\s*(?:,|\sи\s)\s*"))
        {
            var range = Regex.Split(chunk.Trim(), @"\s*(?:[–—-]|\sпо\s)\s*");
            if (range.Length == 1) { if (RuDay(range[0]) is not { } d) return null; result.Add(d); continue; }
            if (range.Length != 2 || RuDay(range[0]) is not { } a || RuDay(range[1]) is not { } b) return null;
            for (int i = a, n = 0; n < 7; i = (i + 1) % 7, n++) { result.Add(i); if (i == b) break; }
        }
        return result.Distinct().ToList();
    }

    // ---------------- текст по-английски из OSM ----------------

    /// <summary>opening_hours OSM → «Mon–Fri 10:00–18:00; Sat, Sun closed» (для language=en).</summary>
    public static string HumanEn(string raw)
    {
        var t = raw.Trim();
        if (t == "24/7") return "open 24/7";
        string[] en = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
        for (int i = 0; i < 7; i++) t = Regex.Replace(t, $@"\b{Osm[i]}\b", en[i]);
        t = Regex.Replace(t, @"\bPH\b", "public holidays");
        t = Regex.Replace(t, @"\bSH\b", "school holidays");
        t = Regex.Replace(t, @"(\p{L}{3})\[-1\]", "last $1 of the month");
        t = Regex.Replace(t, @"(\p{L}{3})\[(\d)\]", "$1 #$2 of the month");
        t = Regex.Replace(t, @"\b(off|closed)\b", "closed", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"(\p{L}{3})-(\p{L}{3})", "$1–$2");
        t = Regex.Replace(t, @"(\d{1,2}:\d{2})-(\d{1,2}:\d{2})", "$1–$2");
        t = Regex.Replace(t, @"\s*;\s*", "; ");
        return t;
    }
}
