using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>
/// Режим «рассказ» (Guide:Fast:CloudNarrative, эксперимент по deliverables/gpt-research): скелет карточки постоянный при любой персонализации,
/// фокус — роль рассказчика, объём — глубина раскрытия опорных предметов. Модель пишет один рассказ абзацами;
/// роль абзаца (focus/main/topic) код вычисляет после проверки по тегам тем.
/// Варианты: «single» — рассказ одной строкой (B1), «paragraphs» — абзацы с темами (B2), «anchors» — сначала опорные предметы, затем абзацы (B3).
/// </summary>
public static partial class NarrativeCard
{
    public static readonly string[] Variants = ["single", "paragraphs", "anchors"];
    static readonly string[] TopicEnum = ["history", "architecture", "icons", "legends", "views", "general"];

    static readonly Dictionary<string, string> TopicText = new()
    {
        ["history"] = "история и люди", ["architecture"] = "архитектура и устройство здания", ["icons"] = "иконы, фрески и их история",
        ["legends"] = "предания", ["views"] = "что посмотреть снаружи и откуда",
    };
    static readonly Dictionary<string, string> Specialist = new()
    {
        ["history"] = "историке, знающем людей и события этого места", ["architecture"] = "архитектуре и устройстве древних зданий",
        ["icons"] = "древнерусской живописи", ["legends"] = "преданиях и их исторической основе", ["views"] = "том, что и откуда смотреть",
    };

    public static string SystemPrompt(FastProfile p, string variant) =>
        "Ты — персональный экскурсовод в Великом Новгороде. Ты знакомишь слушателя с достопримечательностью, опираясь только на пронумерованные фрагменты источников. " +
        "Твоя задача — провести одну содержательную экскурсию, а не составить справку, каталог предметов или набор тематических разделов.\n\n" +
        "КОМПОЗИЦИЯ. Одно повествование с началом, развитием и завершением. Начни с конкретной особенности объекта, которую можно увидеть или о которой интересно узнать. " +
        "Затем объясни происхождение объекта, его контекст и значение; по мере рассказа раскрывай связанные события, людей, архитектуру, произведения искусства. " +
        "Порядок выбирай сам по материалу. Каждый следующий абзац развивает предыдущий: объясняет его, показывает последствия, приближает к конкретной детали или продолжает начатую историю. " +
        "Не анонсируй главы и не откладывай тему «на потом» — рассказывай о ней там, где она естественно возникает. Заверши содержательным итогом об объекте, без фраз о завершении экскурсии.\n\n" +
        "ПЕРСОНАЛИЗАЦИЯ. Интересы слушателя определяют, какие подробности выбирать. Фокус определяет взгляд рассказчика: связанное с ним раскрывай подробнее, " +
        "а историю, архитектуру и другие темы используй как контекст. Не исключай важное об объекте только потому, что оно не про фокус. Не делай отдельную главу на тему фокуса.\n\n" +
        "ГЛУБИНА. Сначала выбери немного опорных предметов — конкретное произведение, элемент здания, человека или событие, о которых во фрагментах больше всего сведений. " +
        "Раскрой предмет, прежде чем переходить к следующему: что это и как выглядит, кто и когда создал, почему здесь, чем примечателен, что с ним было потом, что можно заметить на месте — только подтверждённое фрагментами. " +
        "Больший объём — это больше раскрытых сторон тех же предметов, а не больше предметов. Не называй предметы списком, если не рассказываешь о них. " +
        "Если материала мало — пиши короче, без повторов и общих слов.\n\n" +
        $"МАНЕРА. {Manner(p)} Не используй слова «словно», «будто», «величественный», «поражает», «к небесам», «дыхание веков», «хранит историю», «оживают». " +
        "Не придумывай погоду, свет, звуки, чувства посетителя. Не пиши «рядом», «напротив», «справа» и подобное, если взаимное расположение не сказано во фрагменте.\n\n" +
        "ДОСТОВЕРНОСТЬ. Каждое предложение с фактом заканчивается номером подтверждающего фрагмента перед точкой: «…в 1050 году [1].» Даты, числа и имена — только из фрагмента, номер которого ставишь. " +
        "Не добавляй знаний, которых нет во фрагментах; не придумывай причинных связей. Сохраняй неопределённость источника: «предположительно», «как считают исследователи», «по разным летописям». " +
        "Если источники противоречат друг другу, скажи об этом или не используй спорное. Не выдавай прошлое состояние объекта за нынешнее (что было «до войны» или «до сих пор» в старом тексте). " +
        "Предания отделяй от фактов: начинай со слов «По преданию» или «Легенда гласит». Короткие обращения и переходы без фактов («Посмотрите…», «Представьте…») могут быть без номера, но не больше одного на абзац. " +
        "Пересказывай своими словами, не переписывай подряд больше 6 слов фрагмента (имена и названия — точно). Не повторяй уже сказанный факт.\n\n" +
        "ФОРМАТ. Верни только JSON по схеме. " + variant switch
        {
            "single" => "Поле story — весь рассказ одной строкой, абзацы разделены пустой строкой; поле hook — 1–2 предложения-зацепки, с которых он начинается.",
            "anchors" => "Сначала поле anchors — выбранные опорные предметы. Затем narrative — рассказ абзацами в порядке чтения: первый абзац kind=hook (1–2 предложения-зацепки); " +
                         "у абзаца topics — только темы, которые он действительно раскрывает, anchorIds — опорные предметы, которым он посвящён. Абзац с преданием — kind=legend.",
            _ => "Поле narrative — рассказ абзацами в порядке чтения: первый абзац kind=hook (1–2 предложения-зацепки); у абзаца topics — только темы, которые он действительно раскрывает. Абзац с преданием — kind=legend.",
        } +
        " Сначала напиши рассказ целиком, затем вспомогательное: items — указатель предметов из рассказа (только название, где находится, если это сказано во фрагменте, дата; без описания), " +
        "facts — до двух фактов, которых нет в рассказе, look — до двух советов, на что посмотреть на месте" + (p.Timeline ? ", timeline — главные события по порядку дат" : "") +
        ". Вспомогательное не пересказывает рассказ. Если сведений нет — пустой массив.";

    static string Manner(FastProfile p) => p.Style switch
    {
        "facts" => "Сжато и по делу, плотные факты без художественных отступлений, но связно.",
        "academic" => "Точно, с терминологией, датировками и атрибуциями («по летописи», «по мнению исследователей»), нейтрально.",
        "kids" => "Для семьи с детьми 8–12 лет: короткие предложения, простые слова, трудное слово объясни в скобках, уместный вопрос к ребёнку; жестокое — одной мягкой фразой.",
        _ => "Живой рассказ экскурсовода на «вы»: объясняй события, обращай внимание на детали, веди от одной мысли к другой, чередуй короткие и длинные предложения.",
    };

    static string Role(FastProfile p)
    {
        if (!p.HasFocus) return "Проведи сбалансированную экскурсию: покажи, как происхождение объекта, его устройство, события и убранство связаны между собой; ни одна тема не главная.";
        var f = p.Focus.Where(TopicText.ContainsKey).ToList();
        var sb = new StringBuilder($"Проведи экскурсию глазами экскурсовода, который разбирается в {string.Join(" и ", f.Select(t => Specialist[t]))}. ");
        sb.Append($"Главный интерес слушателя — {TopicText[f[0]]}: раскрывай это подробнее остальных тем");
        if (f.Count > 1) sb.Append($"; второй по важности — {string.Join(", ", f.Skip(1).Select(t => TopicText[t]))}. Где возможно, покажи, как темы связаны между собой");
        sb.Append(". Остальное (история строительства, события, устройство здания) — естественный контекст для главного интереса. ");
        sb.Append("Не выноси тему фокуса в отдельную главу и не превращай рассказ в каталог: слушатель должен понять и объект в целом.");
        return sb.ToString();
    }

    public static string Depth(FastProfile p) => p.Length switch
    {
        "short" => "Выбери 1–2 опорных предмета или события. Раскрой у каждого две самые интересные подтверждённые стороны. Ориентир — 3–4 абзаца. Не перечисляй дополнительные предметы ради полноты.",
        "detailed" => "Выбери 2–3 опорных предмета или события. Раскрой у каждого до 5–7 подтверждённых сторон; если источники описывают его судьбу, последовательно расскажи её этапы. " +
                      "Используй конкретные подробности создания, устройства, контекста, изменений и восстановления. Ориентир — 7–10 абзацев. Не увеличивай число предметов из-за того, что рассказ подробный.",
        _ => "Выбери 2–3 опорных предмета или события. Раскрой у каждого 3–4 подтверждённые стороны: происхождение, особенности, значение или судьбу. Ориентир — 5–7 абзацев. Предпочитай развитие начатой мысли переходу к новому предмету.",
    };

    public static string UserPrompt(string objectName, string city, FastProfile p, IReadOnlyList<FastFragment> fragments) =>
        $"Объект: {objectName}, {city}.\n\n" +
        $"Настройки: стиль {p.Style}; объём {p.Length}; фокус: {(p.HasFocus ? string.Join(", ", p.Focus.Select(t => TopicText.GetValueOrDefault(t, t))) : "нет")}; " +
        $"предания: {p.Legends}{(p.Kids ? "; с детьми" : "")}.\n\n" +
        $"Роль рассказчика: {Role(p)}\n\nГлубина: {Depth(p)}\n\n" +
        (p.Legends == "none" ? "Предания не включай.\n\n" : "Предания включай отдельным абзацем-преданием там, где они связаны с уже упомянутым предметом.\n\n") +
        "Фрагменты:\n" + string.Join("\n\n", fragments.Select(f => $"[{f.N}] {f.Title}\n{f.Text}"));

    static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
    static JsonObject Arr(JsonObject items) => new() { ["type"] = "array", ["items"] = items };
    static JsonObject Obj(JsonObject props, params string[] req) => new() { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(req.Select(r => (JsonNode)r).ToArray()) };

    /// <summary>Схема постоянна для любой персонализации (зависит только от варианта эксперимента).</summary>
    public static JsonObject Schema(string variant)
    {
        var props = new JsonObject();
        if (variant == "anchors")
            props["anchors"] = Arr(Obj(new JsonObject { ["id"] = Str("a1, a2…"), ["title"] = Str("опорный предмет или событие"), ["sources"] = Arr(new JsonObject { ["type"] = "integer" }) }, "id", "title", "sources"));
        if (variant == "single")
        {
            props["hook"] = Str("1–2 предложения-зацепки с [n]");
            props["story"] = Str("весь рассказ, абзацы через пустую строку, [n] перед точкой");
        }
        else
        {
            var para = new JsonObject
            {
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("hook", "story", "legend", "conclusion") },
                ["topics"] = Arr(new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(TopicEnum.Select(t => (JsonNode)t).ToArray()) }),
                ["text"] = Str("связный абзац, [n] перед точкой у каждого предложения с фактом"),
            };
            var req = new List<string> { "kind", "topics", "text" };
            if (variant == "anchors") { para["anchorIds"] = Arr(new JsonObject { ["type"] = "string" }); req.Add("anchorIds"); }
            props["narrative"] = Arr(Obj(para, [.. req]));
        }
        props["items"] = Arr(Obj(new JsonObject { ["title"] = Str("название"), ["where"] = Str("где находится, если сказано во фрагменте, иначе пусто"), ["date"] = Str("датировка или пусто"), ["source"] = new JsonObject { ["type"] = "integer" } }, "title", "where", "date", "source"));
        props["facts"] = Arr(Str("факт с [n]"));
        props["look"] = Arr(Str("совет, на что посмотреть, с [n]"));
        props["timeline"] = Arr(Obj(new JsonObject { ["date"] = Str("год или период"), ["event"] = Str("событие с [n]") }, "date", "event"));
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(props.Select(kv => (JsonNode)kv.Key).ToArray()) };
    }

    public static JsonObject ResponseFormat(string variant) => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject { ["name"] = "narrative_card", ["schema"] = Schema(variant) },
    };

    /// <summary>Абзац рассказа после разбора: ключ блока в разметке, вид, темы.</summary>
    public sealed record Para(string Key, string Kind, List<string> Topics);
    /// <summary>Элемент указателя (без текста): проверяется кодом по фрагменту отдельно от предложений.</summary>
    public sealed record NavItem(string Title, string Where, string Date, int Source);

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : "";
    [GeneratedRegex(@"^[-•*]\s+")] private static partial Regex Bullet();
    static string Line(string s) => Bullet().Replace(s.Replace('\n', ' ').Trim(), "");

    /// <summary>
    /// JSON → разметка меток для <see cref="BlockStreamParser"/> (каждый абзац — свой блок n1, n2…, предание — @legend nK) + метаданные абзацев и указатель.
    /// </summary>
    public static (string Markup, List<Para> Paras, List<NavItem> Items) ToMarkup(string json, string variant, FastProfile p)
    {
        var root = JsonNode.Parse(CardJson.StripFence(json)) as JsonObject ?? throw new JsonException("ответ не JSON-объект");
        var sb = new StringBuilder();
        var paras = new List<Para>();
        void Add(string kind, List<string> topics, string text)
        {
            text = text.Replace("\r", "").Trim();
            if (text.Length == 0) return;
            var key = kind == "hook" ? "hook" : $"n{paras.Count + 1}";
            sb.AppendLine(kind switch { "hook" => "@hook", "legend" => $"@legend {key}", _ => $"@text {key}" });
            sb.AppendLine(text);
            paras.Add(new(key, kind, topics));
        }
        if (variant == "single")
        {
            Add("hook", [], S(root["hook"]));
            foreach (var part in Regex.Split(S(root["story"]), @"\n\s*\n")) Add("story", [], part);
        }
        else
            foreach (var n in root["narrative"] as JsonArray ?? [])
            {
                var kind = S(n?["kind"]) is { Length: > 0 } k ? k : "story";
                if (kind == "hook" && paras.Any(x => x.Kind == "hook")) kind = "story";
                Add(kind, (n?["topics"] as JsonArray ?? []).Select(S).Where(t => t.Length > 0).Distinct().ToList(), S(n?["text"]));
            }
        void List(string name, string heading, IEnumerable<string> lines)
        {
            var l = lines.Select(Line).Where(x => x.Length > 0).ToList();
            if (l.Count == 0) return;
            sb.AppendLine($"@{name} | {heading}");
            foreach (var x in l) sb.AppendLine("- " + x);
        }
        List("facts", "Любопытные факты", (root["facts"] as JsonArray ?? []).Select(S).Take(2));
        List("look", "Посмотрите сами", (root["look"] as JsonArray ?? []).Select(S).Take(2));
        if (p.Timeline)
            List("timeline", "Хронология", (root["timeline"] as JsonArray ?? []).Select(i => (Line(S(i?["date"])), Line(S(i?["event"]))))
                .Where(x => x.Item2.Length > 0).Select(x => x.Item1.Length > 0 ? $"{x.Item1} | {x.Item2}" : x.Item2));
        sb.Append("@end\n");
        var items = (root["items"] as JsonArray ?? []).Select(i => new NavItem(Line(S(i?["title"])), Line(S(i?["where"])), Line(S(i?["date"])),
            i?["source"] is JsonValue v && v.TryGetValue<int>(out var src) ? src : 0)).Where(i => i.Title.Length > 0).ToList();
        return (sb.ToString(), paras, items);
    }

    /// <summary>Роль абзаца: зацепка и итог — main, предание — topic (focus, если предания в фокусе), абзац с темой фокуса — focus, иначе main.</summary>
    public static string RoleOf(Para para, IReadOnlyList<string> focus) => para.Kind switch
    {
        "legend" => focus.Contains("legends") ? "focus" : "topic",
        "hook" or "conclusion" => "main",
        _ => para.Topics.Any(focus.Contains) ? "focus" : "main",
    };

    /// <summary>
    /// Указатель проверяется кодом: название должно найтись во фрагменте-источнике (≥60 % основ слов), место и дата — тоже, иначе обнуляются.
    /// </summary>
    public static List<FastEntry> CheckItems(IEnumerable<NavItem> items, IReadOnlyDictionary<int, string> fragments)
    {
        var res = new List<FastEntry>();
        foreach (var it in items)
        {
            var src = fragments.ContainsKey(it.Source) ? it.Source : fragments.FirstOrDefault(f => Covers(f.Value, it.Title)).Key;
            if (src == 0 || !fragments.TryGetValue(src, out var text) || !Covers(text, it.Title)) continue;
            var where = it.Where.Length > 0 && Covers(text, it.Where) ? it.Where : null;
            var date = it.Date.Length > 0 && Regex.Matches(it.Date, @"\d{3,4}|[IVXL]+").All(m => text.Contains(m.Value)) ? it.Date : null;
            if (res.Any(r => FastText.Jaccard(r.Title ?? "", it.Title) >= 0.6)) continue;
            res.Add(new FastEntry { Title = it.Title, Where = where, Date = date, Text = "", Cites = [src] });
        }
        return res;
    }

    static bool Covers(string text, string phrase)
    {
        var stems = FastText.Stems(phrase).Where(s => s.Length >= 3).ToList();
        if (stems.Count == 0) return false;
        var have = FastText.Stems(text).ToHashSet();
        return stems.Count(s => have.Any(h => h.StartsWith(s[..Math.Min(5, s.Length)]))) >= Math.Ceiling(stems.Count * 0.6);
    }
}
