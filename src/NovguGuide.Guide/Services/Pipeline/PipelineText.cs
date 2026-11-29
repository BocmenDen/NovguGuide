using System.Text;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Services.Pipeline;

/// <summary>Документ источника внутри конвейера: короткий ID для модели (s1…), стабильный источник, текст, надёжность.</summary>
public sealed record SourceDoc(string LocalId, Source Source, string Text, int Tier);

/// <summary>Факт, выписанный моделью из одного источника (до сведения).</summary>
public sealed class ExtractedFact
{
    public string Id { get; init; } = "";
    public SourceDoc Doc { get; init; } = null!;
    public string Text { get; init; } = "";
    public FactKind Kind { get; init; }
    public Topic Topic { get; init; }
    public string? DateLabel { get; init; }
    public int? YearFrom { get; init; }
    public int? YearTo { get; init; }
    public string Quote { get; init; } = "";
    public string? EventTitle { get; init; }
    public bool? Visible { get; init; }
    public int Order { get; init; }
}

/// <summary>Текстовые операции конвейера, которые считает код (без модели).</summary>
public static partial class PipelineText
{
    /// <summary>Для сравнения цитаты с источником: регистр, ё/е, тире, кавычки и пробелы не важны.</summary>
    public static string QuoteNorm(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant())
            sb.Append(ch switch
            {
                'ё' => 'е',
                '–' or '—' or '‑' or '−' => '-',
                '«' or '»' or '“' or '”' or '„' or '\'' => '"',
                _ when char.IsWhiteSpace(ch) => ' ',
                _ => ch,
            });
        return Spaces().Replace(sb.ToString(), " ").Trim(' ', '.', ',', ';');
    }

    /// <summary>Нормализация факта для склейки: нижний регистр, без пунктуации.</summary>
    public static string FactNorm(string s) => TextNorm.Normalize(s);

    public static string StripDigits(string s) => Digits().Replace(s, " ");

    /// <summary>Сходство по символьным триграммам (коэффициент Жаккара), 0..1.</summary>
    public static double Similarity(string a, string b)
    {
        var x = Trigrams(a);
        var y = Trigrams(b);
        if (x.Count == 0 || y.Count == 0) return 0;
        int inter = x.Count(y.Contains);
        return (double)inter / (x.Count + y.Count - inter);
    }

    static HashSet<string> Trigrams(string s)
    {
        var t = " " + s + " ";
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 3 <= t.Length; i++) set.Add(t.Substring(i, 3));
        return set;
    }

    /// <summary>Все числа из 3–4 цифр (годы, количества) в порядке появления.</summary>
    public static List<string> Numbers(string s) => Number().Matches(s).Select(m => m.Value).ToList();

    public static string ToRoman(int n)
    {
        (int V, string S)[] map = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var sb = new StringBuilder();
        foreach (var (v, r) in map) while (n >= v) { sb.Append(r); n -= v; }
        return sb.ToString();
    }

    public static int CenturyOf(int year) => year <= 0 ? 0 : (year - 1) / 100 + 1;

    /// <summary>«XI век» или «XI–XII века» по годам.</summary>
    public static string? CenturyLabel(int? from, int? to)
    {
        if (from is null && to is null) return null;
        int a = CenturyOf(from ?? to!.Value), b = CenturyOf(to ?? from!.Value);
        return a == b ? $"{ToRoman(a)} век" : $"{ToRoman(a)}–{ToRoman(b)} века";
    }

    /// <summary>Годы по подписи века: «XII век» → (1101, 1200), «XVI–XVII века» → (1501, 1700); иначе null.</summary>
    public static (int, int)? CenturyYears(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var c = Centuries(label).Select(FromRoman).Where(v => v is > 0 and < 30).ToList();
        if (c.Count == 0) return null;
        return ((c.Min() - 1) * 100 + 1, c.Max() * 100);
    }

    public static int FromRoman(string s)
    {
        int Val(char ch) => ch switch { 'I' => 1, 'V' => 5, 'X' => 10, 'L' => 50, 'C' => 100, 'D' => 500, 'M' => 1000, _ => 0 };
        int total = 0;
        for (int i = 0; i < s.Length; i++)
        {
            int v = Val(s[i]);
            total += i + 1 < s.Length && Val(s[i + 1]) > v ? -v : v;
        }
        return total;
    }

    /// <summary>Римские числа веков в тексте («XI век», «XVI–XVII веков»).</summary>
    public static IEnumerable<string> Centuries(string s) =>
        Century().Matches(s).SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }).Where(v => v.Length > 0);

    public static int WordCount(string s) => TextNorm.WordCount(s);

    /// <summary>Похоже ли, что сказанное видно глазами с места (для фактов без отметки модели).</summary>
    public static bool LooksVisible(string text) => VisibleCue().IsMatch(text);

    /// <summary>
    /// Короткое обращение без сведений: начинается с обращения/задания, до 12 слов, без чисел и имён собственных
    /// (кроме первого слова). Такое предложение не требует метки факта.
    /// </summary>
    public static bool IsAddress(string sentence)
    {
        var s = sentence.Trim();
        if (WordCount(s) > 12 || Digit().IsMatch(s) || !AddressStart().IsMatch(s)) return false;
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1);
        return !words.Any(w => w.Length > 1 && char.IsUpper(w.TrimStart('«', '"', '(')[0]));
    }

    /// <summary>Разбить длинный текст на куски ~size символов с перекрытием (по границе предложения, если можно).</summary>
    public static List<string> Chunk(string text, int size, int overlap)
    {
        size = Math.Max(500, size);
        overlap = Math.Clamp(overlap, 0, size / 2);
        if (text.Length <= size) return [text];
        var chunks = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int end = Math.Min(text.Length, start + size);
            if (end < text.Length)
            {
                int cut = text.LastIndexOfAny(['.', '!', '?', '\n'], end - 1, end - start);
                if (cut > start + size * 7 / 10) end = cut + 1;
            }
            chunks.Add(text[start..end].Trim());
            if (end >= text.Length) break;
            start = Math.Max(start + 1, end - overlap);
        }
        return chunks.Where(c => c.Length > 0).ToList();
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\d+")] private static partial Regex Digits();
    [GeneratedRegex(@"(?<![\d.,])\d{3,4}(?![\d,])")] private static partial Regex Number();
    [GeneratedRegex(@"\b([IVXL]{1,7})(?:\s*[–—-]\s*([IVXL]{1,7}))?\s+(?:век|века|веке|веков|векам|веками|столети)")] private static partial Regex Century();
    [GeneratedRegex(@"(?i)\b(фасад|глав(а|ы|у|е|ой)\b|купол|барабан|портал|двер(и|ь|ей|ях)\b|вход(е|а|у)?\b|окн|ок(но|на)\b|стен(а|ы|у|е|ами|ах)?\b|кладк|крест|звонниц|башн|арк(а|и|у|ой)\b|роспис|фреск|иконостас|рельеф|горельеф|фигур|скульптур|ворот(а|ами)?\b|апсид|закомар|кровл|шлем|позолот|золочён|белокамен|кирпич|ниш(а|и|ами)\b|свод(ы|ов|ами)?\b|постамент|гранит|бронз|силуэт)")] private static partial Regex VisibleCue();
    [GeneratedRegex(@"(?i)^(посмотрите|взгляните|обратите|представьте|встаньте|подойдите|поднимите|найдите|сосчитайте|посчитайте|подумайте|оглянитесь|присмотритесь|отыщите|попробуйте|угадайте|сравните|посмотри|найди|сосчитай|угадай|давайте|пойдём|идём|дальше)\b")] private static partial Regex AddressStart();
    [GeneratedRegex(@"\d")] private static partial Regex Digit();
}

/// <summary>Надёжность источника по адресу: 1 — музей/энциклопедия, 2 — Википедия, 3 — прочее.</summary>
public static class SourceTiers
{
    static readonly string[] Tier1Hosts =
    [
        "novgorodmuseum.ru", "bigenc.ru", "old.bigenc.ru", "culture.ru", "pravenc.ru", "rusneb.ru", "prlib.ru", "nlr.ru", "kremlin-novgorod.ru",
    ];

    public static int Classify(string url, int providerTier)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return Math.Clamp(providerTier, 1, 3);
        var host = u.Host.ToLowerInvariant();
        if (Tier1Hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal))) return 1;
        if (host.EndsWith("wikipedia.org", StringComparison.Ordinal)) return 2;
        return Math.Clamp(providerTier, 1, 3);
    }
}
