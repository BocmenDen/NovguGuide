using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>
/// Разбор потокового ответа модели в формате меток: «@hook», «@text key | Заголовок», «@facts | …», «@end».
/// Текстовые блоки отдаются по предложениям прямо во время генерации, пункты — по строкам.
/// Каждое предложение проходит <see cref="SentenceChecker"/>; повторы уже сказанного отбрасываются.
/// </summary>
public sealed partial class BlockStreamParser(SentenceChecker checker, IReadOnlyList<FastPlanBlock> plan, Func<double> clock, Action<FastCardEvent>? onEvent = null)
{
    public List<FastBlock> Blocks { get; } = [];
    public List<FastRemoved> Removed { get; } = [];
    public List<FastRedirect> Redirects { get; } = [];
    public List<(string From, string To)> Trims { get; } = [];
    public double? FirstShown { get; private set; }

    FastBlock? cur;
    string pending = "";
    bool partial;
    readonly List<string> seen = [];

    static readonly Dictionary<string, FastBlockKind> Kinds = new()
    {
        ["hook"] = FastBlockKind.Hook, ["summary"] = FastBlockKind.Summary, ["dating"] = FastBlockKind.Dating, ["text"] = FastBlockKind.Text,
        ["legend"] = FastBlockKind.Legend, ["facts"] = FastBlockKind.Facts, ["look"] = FastBlockKind.Look,
        ["question"] = FastBlockKind.Question, ["timeline"] = FastBlockKind.Timeline, ["items"] = FastBlockKind.Items,
    };
    static bool IsProse(FastBlockKind k) => k is FastBlockKind.Hook or FastBlockKind.Summary or FastBlockKind.Text or FastBlockKind.Legend;

    [GeneratedRegex(@"^@(\w+)(?:\s+([\w-]+))?\s*(?:\|\s*(.*))?$")] private static partial Regex Mark();
    [GeneratedRegex(@"[.!?…]»?((?:\s*\[\d+(?:\s*[,;]\s*\d+)*\])*)(?=\s*[^\s\[])")] private static partial Regex End();
    [GeneratedRegex(@"(?:\b(?:в|вв|г|гг|т\.\s?е|т\.\s?к|др|ок|св|им|ст|н\.\s?э|тыс|млн|млрд|руб|км|см|прим|кн|митр|еп|свящ|оз|ул|пл|наб|пер|рис)|\b[А-ЯЁ])\.$")] private static partial Regex Abbr();
    [GeneratedRegex(@"[А-ЯЁа-яё]{2}")] private static partial Regex Letters();
    [GeneratedRegex(@"^[-•*]\s*")] private static partial Regex Bullet();
    [GeneratedRegex(@"^(.+?)\s*[|—–-]\s+(.+)$")] private static partial Regex TimelineLine();
    [GeneratedRegex(@"\s*\[\d+(?:\s*[,;]\s*\d+)*\]")] private static partial Regex CiteStrip();
    [GeneratedRegex(@"\s+—.*$")] private static partial Regex HeadingTail();
    [GeneratedRegex(@"^@(\w+)(?:\s+([\w-]+))?\s*(?:\|\s*([^—(]*?))?\s*(?:\([^)]*\))?\s*[—:]\s+(.+)$")] private static partial Regex InlineMark();
    [GeneratedRegex(@"(?<=\])\.?\s*-\s+|^-\s+")] private static partial Regex InlineItems();
    [GeneratedRegex(@"(?<=\])\.?\s+-\s+")] private static partial Regex ItemsAfterCite();
    [GeneratedRegex(@"\s*\([^)]*\)\s*$")] private static partial Regex TrailingParens();
    // маркеры списка в связном тексте (облачные модели пишут разделы и предания пунктами): «- », «* », «• »
    [GeneratedRegex(@"^[-*•]\s+|(?<=[.!?…\]])\s+[-*•]\s+")] private static partial Regex ProseBullets();
    [GeneratedRegex(@"^@text\s+([\w-]+)")] private static partial Regex TextKey();
    [GeneratedRegex(@"(?<=[.!?…]»?(?:\s*\[\d+(?:\s*[,;]\s*\d+)*\])+)\s+(?=[А-ЯЁA-Z«])")] private static partial Regex ItemSentences();

    /// <summary>Очередной кусок потока модели.</summary>
    public void Feed(string piece)
    {
        pending += piece;
        int nl;
        while ((nl = pending.IndexOf('\n')) >= 0)
        {
            var line = pending[..nl]; pending = pending[(nl + 1)..];
            if (partial && line.Trim().Length == 0) { partial = false; continue; }
            if (partial) { cur!.Buffer += line + " "; Drain(); partial = false; continue; }
            LineIn(line);
        }
        if (pending.Length > 0 && cur is not null && IsProse(cur.Kind) && (partial || !pending.TrimStart().StartsWith('@')))
        {
            var cut = pending.LastIndexOf(' ');
            if (cut > 0)
            {
                cur.Buffer += pending[..(cut + 1)]; pending = pending[(cut + 1)..]; Drain(); partial = true;
            }
        }
    }

    /// <summary>Конец потока: дописать хвост и закрыть блок.</summary>
    public void Complete()
    {
        if (pending.Length > 0) { if (partial && cur is not null) cur.Buffer += pending; else LineIn(pending); pending = ""; }
        CloseBlock();
    }

    void LineIn(string line)
    {
        var s = line.Trim();
        if (s.Length == 0)
        {
            if (cur is not null && IsProse(cur.Kind)) cur.Buffer += "\n\n";
            return;
        }
        // метка и текст на одной строке: «@hook — текст», «@facts | Факты — - a [1] - b [2]»
        var mi = InlineMark().Match(s);
        if (mi.Success && Kinds.ContainsKey(mi.Groups[1].Value))
        {
            LineIn("@" + mi.Groups[1].Value + (mi.Groups[2].Success ? " " + mi.Groups[2].Value : "") + (mi.Groups[3].Success ? " | " + mi.Groups[3].Value.Trim() : ""));
            var rest = mi.Groups[4].Value.Trim();
            if (cur is not null && !IsProse(cur.Kind))
            {
                foreach (var part in InlineItems().Split(rest)) if (part.Trim().Length > 0) LineIn(part.Trim());
            }
            else LineIn(rest);
            return;
        }
        if (s.StartsWith('@')) s = TrailingParens().Replace(s, "");
        var m = Mark().Match(s);
        if (m.Success && (Kinds.ContainsKey(m.Groups[1].Value) || m.Groups[1].Value == "end"))
        {
            var k = m.Groups[1].Value;
            if (k == "end") { CloseBlock(); return; }
            var kind = Kinds[k];
            var keyed = kind is FastBlockKind.Text or FastBlockKind.Items or FastBlockKind.Legend;
            var key = kind == FastBlockKind.Text && TextKey().Match(s) is { Success: true } tk ? tk.Groups[1].Value : keyed && m.Groups[2].Success ? m.Groups[2].Value : k;
            var head = m.Groups[3].Success ? m.Groups[3].Value.Trim(' ', '—', '-') : "";
            OpenBlock(key, kind, HeadingTail().Replace(head, ""));
            return;
        }
        if (cur is null) OpenBlock("hook", FastBlockKind.Hook, "");
        if (!IsProse(cur!.Kind)) { foreach (var part in ItemsAfterCite().Split(s)) Item(part); }
        else { cur.Buffer += ProseBullets().Replace(s, m => m.Index == 0 ? "" : " ") + " "; Drain(); }
    }

    void OpenBlock(string key, FastBlockKind kind, string heading)
    {
        CloseBlock();
        var single = kind is not (FastBlockKind.Text or FastBlockKind.Items) && !(kind == FastBlockKind.Legend && key != "legend");   // «@legend n3» — абзац-предание режима рассказа
        var pl = plan.FirstOrDefault(b => b.Key == key || (single && b.Kind == kind));
        if (single && pl is not null) key = pl.Key;   // ключ блока — из плана («legends»), а не из метки
        // Раздел: заголовок придумывает модель; если оставила заглушку или пусто — заголовок темы из плана.
        if (heading.Length == 0 || heading.Contains("ЗАГОЛОВОК", StringComparison.OrdinalIgnoreCase) || heading.Contains('<') || heading.Length > 90)
            heading = pl?.Heading ?? "";
        cur = new FastBlock { Key = key, Kind = kind, Heading = heading };
        onEvent?.Invoke(new("block", cur.Key, cur.Kind, cur.Heading));
    }

    void CloseBlock()
    {
        if (cur is null) return;
        Drain(final: true);
        cur.Paragraphs = cur.Paragraphs.Where(p => p.Count > 0).ToList();
        cur.DoneAt = Math.Round(clock(), 2);
        if (!cur.IsEmpty) Blocks.Add(cur);
        onEvent?.Invoke(new("close", cur.Key, cur.Kind));
        cur = null;
    }

    void Accept(FastEntry e, List<FastEntry> into)
    {
        cur!.FirstAt ??= e.At;
        FirstShown ??= e.At;
        into.Add(e);
        onEvent?.Invoke(new("entry", cur.Key, cur.Kind, Entry: e));
    }

    void Reject(string text, string reason)
    {
        Removed.Add(new(cur!.Key, text.Trim(), reason, Math.Round(clock(), 2)));
        onEvent?.Invoke(new("removed", cur.Key, cur.Kind, Reason: reason));
    }

    string? RepeatOf(string body) => seen.FirstOrDefault(prev => FastText.Jaccard(prev, body) >= 0.5);

    CheckResult Run(string text, bool legend)
    {
        var r = checker.Check(text, legend, prose: cur is not null && IsProse(cur.Kind));
        if (r.TrimmedFrom is not null) Trims.Add((r.TrimmedFrom, r.Text));
        if (r.Ok && r.RedirectedTo is int to) Redirects.Add(new(r.Text, r.Reason ?? "", to));
        return r;
    }

    void Sentence(string text)
    {
        if (!Letters().IsMatch(text)) return;
        var r = Run(text, cur!.Kind == FastBlockKind.Legend);
        if (r.Ok && RepeatOf(r.Text) is not null) { Reject(text, "повтор уже сказанного"); return; }
        if (!r.Ok) { Reject(text, r.Reason ?? "не прошло проверку"); return; }
        seen.Add(r.Text);
        Accept(new FastEntry { Text = r.Text, Cites = r.Cites, At = Math.Round(clock(), 2) }, cur.Paragraphs[^1]);
    }

    void Item(string line)
    {
        line = Bullet().Replace(line.Trim(), "");
        var c = cur!;
        if (!Letters().IsMatch(line) && !(c.Kind == FastBlockKind.Dating && Regex.IsMatch(line, @"\d{3,4}"))) return;
        if (c.Kind == FastBlockKind.Timeline)
        {
            var m = TimelineLine().Match(line);
            var (date, ev) = m.Success ? (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()) : ("", line);
            var r = Run(date.Length > 0 ? $"{date} | {ev}" : ev, false); // «|» — событие начинается с заглавной, это не имя
            if (r.Ok) Accept(new FastEntry { Date = date, Text = CiteStrip().Replace(ev, "").Trim(), Cites = r.Cites, At = Math.Round(clock(), 2) }, c.Items);
            else Reject(line, r.Reason ?? "");
            return;
        }
        if (c.Kind == FastBlockKind.Items) { FocusItem(line, c); return; }
        if (c.Kind is FastBlockKind.Question or FastBlockKind.Dating)
        {
            var r = Run(line, false);
            if (r.Ok) Accept(new FastEntry { Text = r.Text, Cites = r.Cites, At = Math.Round(clock(), 2) }, c.Items);
            else Reject(line, r.Reason ?? "");
            return;
        }
        var res = Run(line, c.Kind == FastBlockKind.Legend);
        if (res.Ok && c.Kind != FastBlockKind.Look && RepeatOf(res.Text) is not null) { Reject(line, "повтор уже сказанного"); return; }
        if (!res.Ok) { Reject(line, res.Reason ?? ""); return; }
        seen.Add(res.Text);
        Accept(new FastEntry { Text = res.Text, Cites = res.Cites, At = Math.Round(clock(), 2) }, c.Items);
    }

    /// <summary>
    /// Элемент фокус-блока «название ¦ где ¦ дата ¦ текст»: каждое предложение текста проходит проверку
    /// (первое — вместе с датой, как строка хронологии), непрошедшие вырезаются; без единого проверенного предложения элемент отбрасывается.
    /// </summary>
    void FocusItem(string line, FastBlock c)
    {
        var parts = line.Split('¦').Select(x => x.Trim()).ToList();
        var text = parts[^1];
        var title = parts.Count > 1 ? parts[0] : "";
        var where = parts.Count > 2 ? parts[1] : "";
        var date = parts.Count > 3 ? parts[2] : "";
        if (date is "—" or "-" or "–") date = "";
        title = CiteStrip().Replace(title, "").Trim(' ', '.', '«', '»');
        where = CiteStrip().Replace(where, "").Trim(' ', '.');
        date = CiteStrip().Replace(date, "").Trim(' ', '.');
        var legend = c.Key == "items-legends";
        var ok = new List<string>(); var cites = new List<int>();
        foreach (var sent in ItemSentences().Split(text).Where(x => Letters().IsMatch(x)))
        {
            var withDate = ok.Count == 0 && Regex.IsMatch(date, @"\d{3,4}");
            var r = Run(withDate ? $"{date} | {sent}" : sent, legend);
            if (!r.Ok) { Reject(sent, r.Reason ?? ""); if (withDate) date = ""; continue; }
            var body = withDate && r.Text.IndexOf('|') is var bar and >= 0 ? r.Text[(bar + 1)..].Trim() : r.Text;
            if (RepeatOf(body) is not null) { Reject(sent, "повтор уже сказанного"); continue; }
            ok.Add(body); cites.AddRange(r.Cites);
        }
        if (ok.Count == 0) { Reject(line, "в элементе нет проверенных предложений"); return; }
        seen.AddRange(ok);
        Accept(new FastEntry
        {
            Title = title.Length > 0 ? title : null, Where = where.Length > 0 ? where : null, Date = date.Length > 0 ? date : null,
            Text = string.Join(" ", ok), Cites = cites.Distinct().ToList(), At = Math.Round(clock(), 2),
        }, c.Items);
    }

    void Drain(bool final = false)
    {
        var c = cur!;
        while (true)
        {
            var b = c.Buffer.TrimStart();
            if (b.Length != c.Buffer.Length)
            {
                var lead = c.Buffer[..(c.Buffer.Length - b.Length)].Replace(" ", "");
                if (lead.Contains("\n\n") && c.Paragraphs[^1].Count > 0) c.Paragraphs.Add([]);
                c.Buffer = b;
            }
            Match? hit = null;
            foreach (Match mm in End().Matches(c.Buffer))
            {
                if (Abbr().IsMatch(c.Buffer[..(mm.Index + 1)]) && mm.Groups[1].Length == 0) continue;
                hit = mm; break;
            }
            if (hit is null) break;
            var end = hit.Index + hit.Length;
            Sentence(c.Buffer[..end]);
            c.Buffer = c.Buffer[end..];
        }
        if (final && c.Buffer.Trim().Length > 0) { Sentence(c.Buffer); c.Buffer = ""; }
    }
}
