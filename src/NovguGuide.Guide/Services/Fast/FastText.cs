using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>
/// Текстовые помощники быстрой карточки: основы слов, сходство, n-граммы, римские числа, сравнение имён.
/// Всё — кодом, без LLM и без сети.
/// </summary>
public static partial class FastText
{
    static readonly HashSet<string> Stop = new(
        "который которая которые также этого этой этом были было была быть более после через между перед своей своих время годы года году".Split(' '));

    [GeneratedRegex(@"[а-яёa-z]{5,}")] private static partial Regex LongWord();
    [GeneratedRegex(@"\w+")] private static partial Regex Word();
    [GeneratedRegex(@"([а-яё])-\s?([а-яё])")] private static partial Regex Hyphen();

    /// <summary>Основы слов длиной от 5 букв (первые <paramref name="n"/> символов), без стоп-слов.</summary>
    public static List<string> Stems(string text, int n = 5) =>
        LongWord().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => !Stop.Contains(w)).Select(w => w[..Math.Min(n, w.Length)]).ToList();

    /// <summary>Коэффициент Жаккара по основам слов.</summary>
    public static double Jaccard(string a, string b)
    {
        var x = Stems(a).ToHashSet(); var y = Stems(b).ToHashSet();
        var union = x.Union(y).Count();
        return union == 0 ? 0 : (double)x.Intersect(y).Count() / union;
    }

    /// <summary>Множество цепочек из <paramref name="n"/> слов подряд (для проверки дословности).</summary>
    public static HashSet<string> Grams(string text, int n = 8)
    {
        var w = Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        var set = new HashSet<string>();
        for (var i = 0; i + n <= w.Count; i++) set.Add(string.Join(' ', w.Skip(i).Take(n)));
        return set;
    }

    public static int WordCount(string text) => Word().Matches(text).Count;

    /// <summary>Нижний регистр и склейка переносов из PDF («Ца-ряграда» → «царяграда»).</summary>
    public static string NormalizeSource(string text) => Hyphen().Replace(text.ToLowerInvariant(), "$1$2");

    public static int RomanToInt(string s)
    {
        int Val(char c) => c switch { 'I' => 1, 'V' => 5, 'X' => 10, 'L' => 50, 'C' => 100, _ => 0 };
        var total = 0;
        for (var i = 0; i < s.Length; i++)
            total += i + 1 < s.Length && Val(s[i]) < Val(s[i + 1]) ? -Val(s[i]) : Val(s[i]);
        return total;
    }

    /// <summary>
    /// Есть ли имя в источнике с учётом падежа: сначала основа (до 5 букв), затем похожее слово
    /// с теми же первыми буквами («Анна» ~ «Анны», «Царьграда» ~ «Царяграда»).
    /// </summary>
    public static bool NameIn(string name, string normalizedSource)
    {
        var w = name.ToLowerInvariant();
        var stem = w[..(w.Length <= 4 ? Math.Min(3, w.Length) : w.Length <= 6 ? 4 : 5)];
        if (normalizedSource.Contains(stem, StringComparison.Ordinal)) return true;
        var head = w[..Math.Min(3, w.Length)];
        foreach (Match m in Regex.Matches(normalizedSource, @"[а-яёa-z]{3,}"))
        {
            if (!m.Value.StartsWith(head, StringComparison.Ordinal)) continue;
            if (Similarity(w[..Math.Min(6, w.Length)], m.Value[..Math.Min(6, m.Value.Length)]) >= 0.75) return true;
        }
        return false;
    }

    /// <summary>Сходство строк 2·LCS/(|a|+|b|) — аналог difflib.SequenceMatcher.ratio для коротких слов.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length + b.Length == 0) return 1;
        var dp = new int[a.Length + 1, b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                dp[i, j] = a[i - 1] == b[j - 1] ? dp[i - 1, j - 1] + 1 : Math.Max(dp[i - 1, j], dp[i, j - 1]);
        return 2.0 * dp[a.Length, b.Length] / (a.Length + b.Length);
    }

    [GeneratedRegex(@"Фильтр|Пушкинская карта|Купить билет|Экскурси[ия]\s*$|cookie", RegexOptions.IgnoreCase)] private static partial Regex Boiler();

    /// <summary>Чистка куска страницы: служебные строки, заголовки markdown, мягкие переносы.</summary>
    public static string Clean(string chunk)
    {
        chunk = chunk.Replace("­", "").Replace(' ', ' ');
        var lines = new List<string>();
        foreach (var raw in chunk.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l.StartsWith('#') || (l.Length < 25 && !l.EndsWith('.'))) continue;
            if (Boiler().IsMatch(l)) continue;
            lines.Add(l);
        }
        return string.Join(' ', lines);
    }

    /// <summary>Мусор: мало букв, разрядка «С о б о р», сноски и номера страниц.</summary>
    public static bool Junk(string chunk)
    {
        if (chunk.Length == 0) return true;
        var letters = chunk.Count(char.IsLetter) / (double)chunk.Length;
        var spaced = Regex.IsMatch(chunk, @"(?:\b[А-ЯЁа-яё] ){4,}");
        var refs = Regex.Matches(chunk, @"\bстр\.|\bСм\.|№ ?\d+|\bРис\. ?\d").Count;
        return letters < 0.72 || spaced || refs >= 3;
    }
}
