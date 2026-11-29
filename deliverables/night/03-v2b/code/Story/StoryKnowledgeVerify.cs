using System.Text.RegularExpressions;
using NovguGuide.Guide.Services.Fast;

namespace NovguGuide.Guide.Services.Story;

/// <summary>
/// Проверка знаний кодом сразу после извлечения (судья: критические ошибки шли из хронологии и «доп. фактов»).
/// Каждое событие, факт и предание должно опираться на место во фрагменте: все годы элемента и не меньше половины его основ слов
/// встречаются в окне из трёх соседних предложений. Номера источников исправляются по найденному месту; без опоры элемент выбрасывается.
/// Событие, похожее на предание (чудо, явление, «по преданию»), получает certainty = tradition.
/// </summary>
public static partial class StoryKnowledgeVerify
{
    [GeneratedRegex(@"\b1\d{3}\b|\b\d{3}\b")] private static partial Regex Year();
    [GeneratedRegex(@"предани|легенд|сказани|по житию|житие|чуд[оеау]\b|чудес|чудесн|исцел|слёзы|слезы|заступничеств", RegexOptions.IgnoreCase)] private static partial Regex TraditionCue();
    [GeneratedRegex(@"предположительно|по-видимому|возможно|вероятно|по одной из верси|есть версия|считается|как полагают|по мнению", RegexOptions.IgnoreCase)] private static partial Regex HypothesisCue();

    public sealed record Report(int Kept, int Fixed, int Dropped, int Traditions);

    public static Report Apply(ObjectKnowledge k, IReadOnlyList<StoryFragment> fragments)
    {
        var windows = fragments.ToDictionary(f => f.N, f => Windows(f.Text));
        int kept = 0, fixedIds = 0, dropped = 0, trad = 0;

        List<int>? Support(string text, List<int> given)
        {
            var years = Year().Matches(text).Select(m => m.Value).Distinct().ToList();
            var stems = FastText.Stems(text).Distinct().ToList();
            if (stems.Count == 0) return null; // без слов проверять нечего (пустой элемент)
            bool Ok(int n) => windows.TryGetValue(n, out var ws) && ws.Any(w =>
                years.All(y => w.Text.Contains(y)) && ((double)stems.Count(s => w.Stems.Contains(s)) / stems.Count >= 0.5));
            var good = given.Where(Ok).Distinct().ToList();
            if (good.Count > 0) { if (good.Count != given.Distinct().Count()) fixedIds++; return good; }
            var other = fragments.Select(f => f.N).Where(n => !given.Contains(n)).FirstOrDefault(Ok);
            if (other > 0) { fixedIds++; return [other]; }
            return null;
        }

        var events = new List<KnowledgeEvent>();
        foreach (var e in k.Events)
        {
            if (e.Text.Trim().Length == 0 || Support(e.Text + " " + YearOf(e), e.SourceIds) is not { } ids) { dropped++; continue; }
            e.SourceIds = ids;
            e.Certainty = Classify(e.Text, e.Certainty, fragments.Where(f => ids.Contains(f.N)));
            if (e.Certainty == "tradition") trad++;
            events.Add(e); kept++;
        }
        k.Events = events;

        var facts = new List<KnowledgeFact>();
        foreach (var f in k.Facts)
        {
            if (Support(f.Text, f.SourceIds) is not { } ids) { dropped++; continue; }
            f.SourceIds = ids;
            f.Certainty = Classify(f.Text, f.Certainty, fragments.Where(x => ids.Contains(x.N)));
            if (f.Certainty == "tradition") { k.Traditions.Add(f); trad++; continue; } // предание — не «факт»
            facts.Add(f); kept++;
        }
        k.Facts = facts;

        var traditions = new List<KnowledgeFact>();
        foreach (var t in k.Traditions)
        {
            if (Support(t.Text, t.SourceIds) is not { } ids) { dropped++; continue; }
            t.SourceIds = ids; t.Certainty = "tradition"; traditions.Add(t);
        }
        k.Traditions = traditions;
        return new Report(kept, fixedIds, dropped, trad);
    }

    /// <summary>tradition, если в самом элементе или в месте источника рядом есть признак предания; hypothesis — признак версии; иначе как сказала модель.</summary>
    static string Classify(string text, string modelCertainty, IEnumerable<StoryFragment> sources)
    {
        if (modelCertainty == "tradition" || TraditionCue().IsMatch(text)) return "tradition";
        // предложение источника, которое лучше всего совпадает с элементом: если именно оно подаёт сведения как предание — это предание
        var stems = FastText.Stems(text).Distinct().ToList();
        var best = sources.SelectMany(f => StoryChecks.Sentences(f.Text))
            .Select(x => (Text: x, Share: stems.Count == 0 ? 0 : (double)stems.Count(st => FastText.Stems(x).Contains(st)) / stems.Count))
            .Where(x => x.Share >= 0.5).OrderByDescending(x => x.Share).FirstOrDefault();
        if (best.Text is not null && TraditionCue().IsMatch(best.Text)) return "tradition";
        if (modelCertainty == "hypothesis" || HypothesisCue().IsMatch(text)) return "hypothesis";
        return "fact";
    }

    static string YearOf(KnowledgeEvent e) => e.Year is > 0 ? e.Year.Value.ToString() : "";

    sealed record Win(string Text, HashSet<string> Stems);

    static List<Win> Windows(string text)
    {
        var s = StoryChecks.Sentences(text);
        var list = new List<Win>();
        for (var i = 0; i < s.Count; i++)
        {
            var t = string.Join(" ", s.Skip(Math.Max(0, i - 1)).Take(3));
            list.Add(new Win(t, FastText.Stems(t).ToHashSet()));
        }
        return list;
    }
}
