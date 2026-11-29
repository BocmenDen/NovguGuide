using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Названия мест на английском без модели: OSM name:en, иначе подпись Wikidata (en), иначе транслитерация (BGN/PCGN, упрощённо).
/// Каталог регистрирует name:en и Wikidata ID при загрузке; подписи Wikidata подставляет сервер через <see cref="LabelLookup"/>.
/// </summary>
public static partial class PlaceNames
{
    static readonly ConcurrentDictionary<string, (string? En, string? Qid)> byId = new();
    static readonly ConcurrentDictionary<string, string> byName = new();   // русское имя → id (для остановок без id)

    /// <summary>Английская подпись Wikidata по Q-ID, если её знает сервер.</summary>
    public static Func<string, string?>? LabelLookup { get; set; }

    public static void Register(string id, string name, string? nameEn, string? qid)
    {
        byId[id] = (string.IsNullOrWhiteSpace(nameEn) ? null : nameEn.Trim(), qid);
        byName.TryAdd(name, id);
    }

    /// <summary>Город каталога (настройка сервера): его название срезается с хвоста английских имён.</summary>
    public static string City { get; set; } = "";

    /// <summary>Английское имя места: name:en → Wikidata → транслитерация с переводом родового слова. Латиница остаётся как есть.</summary>
    public static string En(string? id, string name)
    {
        if (!HasCyrillic(name)) return name;
        if (id is null && byName.TryGetValue(name, out var found)) id = found;
        if (id is not null && byId.TryGetValue(id, out var known))
        {
            if (known.En is { } en && !HasCyrillic(en)) return StripCity(en);
            if (known.Qid is { } q && LabelLookup?.Invoke(q) is { } label && !HasCyrillic(label)) return StripCity(label);
        }
        return TranslitName(name);
    }

    /// <summary>«Dvortsovaya Tower of Veliky Novgorod Detinets» → «Dvortsovaya Tower», «Church of St. Paraskevi, Novgorod» → «Church of St. Paraskevi».</summary>
    public static string StripCity(string en)
    {
        var stem = City.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (stem is null) return en;
        var lat = Translit(stem);
        // транслит и привычное написание расходятся в окончаниях: сравниваем по основе
        var root = Regex.Escape(lat.Length > 5 ? lat[..5] : lat);
        var m = Regex.Match(en, $@"^(.{{3,}}?)(?:,| in| of)(?: the)? [^,]*\b{root}\w*\b[^,]*$");
        return m.Success ? m.Groups[1].Value.Trim() : en;
    }

    /// <summary>Родовые слова названия — по-английски, остальное транслитом: «Церковь Власия» → «Church of Vlasiya», «Знаменский собор» → «Znamenskiy Cathedral».</summary>
    public static string TranslitName(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count == 0) return name;
        string? prefix = Lead.TryGetValue(words[0].ToLowerInvariant(), out var lead) && words.Count > 1 ? lead : null;
        if (prefix is not null) words.RemoveAt(0);
        var parts = words.Select(w => Generic.TryGetValue(w.ToLowerInvariant(), out var g) ? g : Capital(Translit(w))).ToList();
        var body = string.Join(' ', parts);
        return prefix is null ? body : $"{prefix} {body}";
    }

    static string Capital(string s) => s.Length > 0 && char.IsLower(s[0]) && !Small.Contains(s) ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    static readonly HashSet<string> Small = ["na", "v", "vo", "i", "u", "s", "pod", "za", "pri"];

    /// <summary>Родовое слово в начале: «Церковь X» → «Church of X».</summary>
    static readonly Dictionary<string, string> Lead = new()
    {
        ["церковь"] = "Church of", ["храм"] = "Church of", ["часовня"] = "Chapel of", ["памятник"] = "Monument to",
        ["музей"] = "Museum of", ["собор"] = "Cathedral of", ["монастырь"] = "Monastery of", ["башня"] = "Tower", ["мост"] = "Bridge",
    };

    /// <summary>Родовое слово в середине или в конце: «Знаменский собор» → «Znamenskiy Cathedral».</summary>
    static readonly Dictionary<string, string> Generic = new()
    {
        ["собор"] = "Cathedral", ["церковь"] = "Church", ["монастырь"] = "Monastery", ["башня"] = "Tower", ["мост"] = "Bridge",
        ["кремль"] = "Kremlin", ["ворота"] = "Gate", ["палата"] = "Chamber", ["звонница"] = "Belfry", ["часовня"] = "Chapel",
        ["музей"] = "Museum", ["памятник"] = "Monument", ["площадь"] = "Square", ["набережная"] = "Embankment", ["парк"] = "Park",
        ["улица"] = "Street", ["двор"] = "Court", ["дворище"] = "Court",
    };

    public static bool HasCyrillic(string? s) => s is not null && Cyrillic().IsMatch(s);

    [GeneratedRegex("[А-Яа-яЁё]")] private static partial Regex Cyrillic();

    static readonly Dictionary<char, string> Map = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "yo", ['ж'] = "zh", ['з'] = "z",
        ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r",
        ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch",
        ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu", ['я'] = "ya",
    };

    /// <summary>Транслитерация кириллицы латиницей (BGN/PCGN без диакритики): «Софийский собор» → «Sofiyskiy sobor».</summary>
    public static string Translit(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            var lower = char.ToLowerInvariant(ch);
            if (!Map.TryGetValue(lower, out var lat)) { sb.Append(ch); continue; }
            if (lat.Length == 0) continue;
            if (char.IsUpper(ch))
            {
                // «ЩИ» → «SHCHI», «Щука» → «Shchuka»
                bool nextUpper = i + 1 < s.Length && char.IsUpper(s[i + 1]);
                lat = nextUpper ? lat.ToUpperInvariant() : char.ToUpperInvariant(lat[0]) + lat[1..];
            }
            sb.Append(lat);
        }
        return sb.ToString().Replace('«', '"').Replace('»', '"').Replace('№', '#');
    }
}
