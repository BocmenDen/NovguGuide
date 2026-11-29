using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>Итог проверки одного предложения или пункта.</summary>
public sealed record CheckResult(bool Ok, string Text, List<int> Cites, string? Reason = null, int? RedirectedTo = null, string? TrimmedFrom = null);

/// <summary>
/// Проверка кодом каждого предложения карточки против пронумерованных фрагментов:
/// числа, века, имена, доля слов источника, легенды, дословные цепочки, склейки.
/// Ссылка [n] на неверный фрагмент переадресуется на подходящий, иначе предложение вырезается.
/// </summary>
public sealed partial class SentenceChecker
{
    readonly IReadOnlyDictionary<int, string> fragments;
    readonly Dictionary<int, string> normalized;
    readonly HashSet<string> known;
    readonly HashSet<string> objectStems;
    readonly bool strictVerbatim;
    readonly string style;
    int bridges;
    /// <summary>Сколько связок без фактов и без [n] пропускать на карточку (рассказ, дети).</summary>
    public const int MaxBridges = 5;

    static readonly string[] Generic = ["собор", "новго", "храма", "церко", "посмо", "обрат", "внима", "взгля", "преда", "леген", "гласи"];
    public const int MaxWords = 42;

    public SentenceChecker(IReadOnlyDictionary<int, string> fragments, string objectName, string city, bool strictVerbatim, string style = "story")
    {
        this.style = style;
        this.fragments = fragments;
        normalized = fragments.ToDictionary(kv => kv.Key, kv => FastText.NormalizeSource(kv.Value));
        known = Regex.Matches($"{objectName} {city} Ответ Вопрос", @"\w+").Select(m => m.Value.ToLowerInvariant()[..Math.Min(5, m.Value.Length)]).ToHashSet();
        objectStems = FastText.Stems(objectName).ToHashSet();
        this.strictVerbatim = strictVerbatim;
    }

    [GeneratedRegex(@"\b[IVXLC]{1,6}\b")] private static partial Regex Roman();
    [GeneratedRegex(@"\d+")] private static partial Regex Digits();
    [GeneratedRegex(@"[А-ЯЁA-Z][а-яёa-z]{3,}")] private static partial Regex Capitalized();
    [GeneratedRegex(@"^\W*([А-ЯЁA-Za-zа-яё]+)")] private static partial Regex FirstWord();
    [GeneratedRegex(@"легенд|предани|сказани|по поверью|чудом|чудесн", RegexOptions.IgnoreCase)] public static partial Regex Legend();
    [GeneratedRegex(@"по преданию|по легенде|согласно преданию|согласно легенде|легенда гласит|предание гласит|рассказывают|говорят|верят|считается", RegexOptions.IgnoreCase)] private static partial Regex LegendOk();
    [GeneratedRegex(@"\[(\d+(?:\s*[,;]\s*\d+)*)\]")] private static partial Regex CiteGroup();
    [GeneratedRegex(@"\s*\[\d+(?:\s*[,;]\s*\d+)*\]")] private static partial Regex CiteStrip();
    [GeneratedRegex(@"словно|будто|к небесам|рассказывает историю|дыхание (?:веков|истории)|хранит (?:память|тайны|историю)|молчаливы\w* свидетел|величи\w+ и красот|поражает воображение|не оставит равнодушн", RegexOptions.IgnoreCase)] private static partial Regex Cliche();
    [GeneratedRegex(@",\s*(?:подч[её]ркивая|демонстрируя|словно|создавая|напоминая|являясь|служа|что (?:подч[её]ркивает|придаёт|придает|делает|усилил[оа]?|позволяет|отражает|привело))[^.!?]*")] private static partial Regex Flourish();

    static bool AfterSentenceEnd(string text, int index)
    {
        var i = index - 1;
        while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
        return i >= 0 && ".!?…|".Contains(text[i]); // «|» — граница даты и события в хронологии
    }

    /// <summary>Подтверждает ли текст фрагмента утверждение <paramref name="body"/>; null — да, иначе причина.</summary>
    public string? Against(string body, int fragment, bool legendBlock) => Against(body, fragments[fragment], normalized[fragment], legendBlock);

    string? Against(string body, string src, string srcNorm, bool legendBlock)
    {
        var srcNums = Digits().Matches(src).Select(m => m.Value).ToHashSet();
        var missNums = Digits().Matches(body).Select(m => m.Value).Distinct().Where(n => !srcNums.Contains(n)).OrderBy(n => n).ToList();
        if (missNums.Count > 0) return $"числа нет в источнике: {string.Join(", ", missNums)}";
        foreach (var r in Roman().Matches(body).Select(m => m.Value).Distinct())
            if (!src.Contains(r, StringComparison.Ordinal) && !Regex.IsMatch(src, $@"\b{FastText.RomanToInt(r)}\b"))
                return $"века {r} нет в источнике";
        var first = FirstWord().Match(body);
        // слово с заглавной сразу после «.», «!», «?» — начало следующего предложения, а не имя
        var missNames = Capitalized().Matches(body).Where(m => !AfterSentenceEnd(body, m.Index)).Select(m => m.Value)
            .Where(w => !(first.Success && w == first.Groups[1].Value))
            .Where(w => !known.Contains(w.ToLowerInvariant()[..Math.Min(5, w.Length)]))
            .Where(w => !FastText.NameIn(w, srcNorm)).Distinct().ToList();
        if (missNames.Count > 0) return $"имени нет в источнике: {string.Join(", ", missNames)}";
        var st = FastText.Stems(body).Where(w => !objectStems.Contains(w) && !Generic.Contains(w)).ToList();
        if (st.Count > 0)
        {
            var ratio = st.Count(w => srcNorm.Contains(w, StringComparison.Ordinal)) / (double)st.Count;
            if (ratio < MinOverlap) return $"мало совпадений со словами источника ({ratio:P0})";
        }
        if ((legendBlock || Legend().IsMatch(body)) && !Legend().IsMatch(src)) return "в источнике это не предание";
        if (Legend().IsMatch(body) && !legendBlock && !LegendOk().IsMatch(body)) return "легенда без оговорки «по преданию»";
        // предание, пересказанное как факт: ближайшее по словам предложение источника — из легенды
        if (!legendBlock && !LegendOk().IsMatch(body) && BestSentence(body, src) is { } best && Legend().IsMatch(best))
            return "легенда без оговорки «по преданию»";
        return null;
    }

    bool IsBridge(string body)
    {
        var words = FastText.WordCount(body);
        if (words == 0 || words > 14 || Digits().IsMatch(body) || Roman().IsMatch(body) || Legend().IsMatch(body) || Cliche().IsMatch(body)) return false;
        var first = FirstWord().Match(body);
        if (Capitalized().Matches(body).Any(m => !AfterSentenceEnd(body, m.Index) && !(first.Success && m.Value == first.Groups[1].Value))) return false;
        // Связка не должна пересказывать фрагмент: «Если эта птица улетит, городу придёт конец» — это предание без номера, а не обращение.
        var st = FastText.Stems(body).Where(w => !objectStems.Contains(w) && !Generic.Contains(w)).Distinct().ToList();
        return st.Count < 3 || !normalized.Values.Any(src => st.Count(w => src.Contains(w, StringComparison.Ordinal)) >= 0.6 * st.Count);
    }

    /// <summary>Доля слов предложения, найденных в источнике: детский пересказ простыми словами совпадает меньше — порог ниже.</summary>
    double MinOverlap => style == "kids" ? 0.25 : style == "story" ? 0.33 : 0.4;

    static string? BestSentence(string body, string src)
    {
        var stems = FastText.Stems(body).ToHashSet();
        if (stems.Count == 0) return null;
        return SentenceSplit().Split(src).Select(x => (x, n: FastText.Stems(x).Count(stems.Contains)))
            .Where(t => t.n > 0).OrderByDescending(t => t.n).Select(t => t.x).FirstOrDefault();
    }

    [GeneratedRegex(@"(?<=[.!?…])\s+")] private static partial Regex SentenceSplit();

    /// <summary>Проверить предложение с номерами [n]: срезать «красивости», сверить с фрагментами, при нужде переадресовать.</summary>
    /// <param name="prose">Повествовательный блок: только к нему применяется запрет дословных цепочек (короткие факты и даты могут совпадать с источником).</param>
    public CheckResult Check(string text, bool legendBlock = false, bool prose = true)
    {
        var cites = CiteGroup().Matches(text).SelectMany(m => Digits().Matches(m.Groups[1].Value)).Select(m => int.Parse(m.Value)).Distinct().Order().ToList();
        var body = CiteStrip().Replace(text, "").Trim();
        string? trimmedFrom = null;
        var t2 = Flourish().Replace(body, "");
        if (t2 != body) { trimmedFrom = body; body = t2; }
        // Связка рассказа («Посмотрите наверх!», «Представьте…») — без дат, чисел, имён и преданий: проверять в ней нечего.
        if (cites.Count == 0 && style is "story" or "kids" && bridges < MaxBridges && IsBridge(body))
        {
            bridges++;
            return new(true, body, []);
        }
        string? why = cites.Count == 0 ? "нет ссылки [n]" : null;
        var valid = cites.Where(fragments.ContainsKey).ToList();
        if (cites.Count > 0 && valid.Count < cites.Count)
            why = $"ссылка на несуществующий фрагмент [{string.Join(", ", cites.Except(valid))}]";
        if (!legendBlock && Cliche().IsMatch(body)) return new(false, body, cites, "клише/украшательство", TrimmedFrom: trimmedFrom);
        if (why is null && FastText.WordCount(body) > MaxWords)
            return new(false, body, cites, "слишком длинное предложение (склейка?)", TrimmedFrom: trimmedFrom);
        if (why is null && strictVerbatim && prose)
        {
            // Порог по стилю: в сухой и академичной подаче точные формулировки источника допустимы длиннее (термины не перескажешь).
            // Вырезаем только переписанный кусок источника целиком (20+ слов подряд): короче — это точная формулировка, а не копия,
            // и выкидывать её из середины абзаца хуже (рассказ рвётся).
            int n = 20;
            var src = valid.SelectMany(k => FastText.Grams(fragments[k], n)).ToHashSet();
            if (FastText.Grams(body, n).Overlaps(src)) return new(false, body, cites, $"дословно: {n}+ слов подряд из источника", TrimmedFrom: trimmedFrom);
        }
        if (why is null)
        {
            var joined = string.Join(" ", valid.Select(n => fragments[n]));
            why = Against(body, joined, FastText.NormalizeSource(joined), legendBlock);
            if (why is null) return new(true, body, valid, TrimmedFrom: trimmedFrom);
        }
        foreach (var (n, src) in fragments)
        {
            if (valid.Contains(n)) continue;
            if (Against(body, src, normalized[n], legendBlock) is null)
                return new(true, body, [n], why, RedirectedTo: n, TrimmedFrom: trimmedFrom);
        }
        return new(false, body, cites, why, TrimmedFrom: trimmedFrom);
    }
}
