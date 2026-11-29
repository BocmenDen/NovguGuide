using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Story;

/// <summary>Блок персонализации (вариант blocks): шаг особой формы внутри рассказа, включённый кодом по профилю и материалу.</summary>
public sealed class StoryBlockSpec
{
    public string Id { get; set; } = "";
    /// <summary>interest:icons | style:kids | knowledge:expert | legend | revisit.</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>text | cards | timeline | numbers | tasks | glossary | quote.</summary>
    public string Form { get; set; } = "text";
    /// <summary>Метка «для вас»: почему блок показан.</summary>
    public string ForWhom { get; set; } = "";
    /// <summary>Что написать в блоке (для модели).</summary>
    public string Instruction { get; set; } = "";
    /// <summary>Вне лимита доп. блоков (каркас манифеста).</summary>
    public bool Mandatory { get; set; }
    /// <summary>Последним шагом (детское «Найди сам»).</summary>
    public bool Last { get; set; }
    public double Material { get; set; }
}

public sealed class StoryBlockItem
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public string Date { get; set; } = "";
    public string Value { get; set; } = "";
    public string Answer { get; set; } = "";
}

/// <summary>План карточки от кода: доп. блоки, бюджет, интересы без материала.</summary>
public sealed class StoryBlockPlan
{
    public List<StoryBlockSpec> Blocks { get; set; } = [];
    public int StepsMin { get; set; }
    public int StepsMax { get; set; }
    public int WordsMin { get; set; }
    public int WordsMax { get; set; }
    public int FirstStepWords { get; set; }
    /// <summary>Интересы, по которым во фрагментах нет материала (заметка в конце рассказа).</summary>
    public List<string> MissingInterests { get; set; } = [];
    /// <summary>Интересы, по которым материала мало.</summary>
    public List<string> ScarceInterests { get; set; } = [];
    public List<string> Dropped { get; set; } = [];
}

/// <summary>
/// Реестр блоков-кандидатов и бюджет (docs/aiguide/BLOCKS-PIPELINE-PLAN.md). Всё универсально: материал оценивается
/// по общей лексике тем и по знаниям объекта, ни один объект не упоминается.
/// </summary>
public static class StoryBlocks
{
    // лексика тем — общая для любого объекта; по ней видно, есть ли во фрагментах материал под интерес
    static readonly Dictionary<string, Regex> Topic = new()
    {
        ["creation"] = R(@"постро|основа|основан|заложи|заложе|возвед|сооруж|строител|мастер|заказ"),
        ["architecture"] = R(@"архитект|фасад|свод|глав[аыу]|кладк|стен[аыо]|портал|окн[аоы]|купол|барабан|апсид|кровл|этаж|пилястр|лопатк|столп|неф|притвор|колонн"),
        ["architecture_details"] = R(@"фасад|портал|окн[аоы]|крест|двер|надпис|наличник|резьб|кладк|карниз|фриз|ниш[аие]|декор|орнамент"),
        ["frescoes"] = R(@"фреск|роспис|изображ|живопис"),
        ["icons"] = R(@"икон|иконостас|образ[аеуы ]|лик[аио ]|деисус"),
        ["people"] = R(@"купец|купц|мастер|княз|архиеп|владык|владел|игумен|основател|родил|умер|скончал|архитектор|художник"),
        ["war"] = R(@"войн|оккупац|осад|разруш|бомб|фронт|оборон|сражен|немецк"),
        ["restoration"] = R(@"реставрац|восстанов|раскоп|археолог|находк|консервац"),
        ["legends"] = R(@"предани|легенд|сказани|чуд[оае]|чудес|житие|житию"),
        ["religion"] = R(@"освящ|престол|служб|святын|мощ[иея]|посвящ|богослуж|молит|прихож|епарх"),
        ["curiosities"] = R(@"необычн|редк|единствен|впервые|любопытн|интересн|загадк"),
        ["city"] = R(@"улиц|площад|квартал|город[аеу ]|набережн"),
        ["daily_life"] = R(@"жил[иа ]|быт|хозяйств|трапез|кухн|лавк"),
        ["crafts"] = R(@"ремесл|мастерск|торгов|лавк|купец|купц|промысл"),
    };
    static Regex R(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // общая архитектурная лексика: для «Словаря мастера» нужны термины, которые реально есть во фрагментах
    static readonly Regex ArchTerm = R(@"\b(закомар\w*|апсид\w*|барабан\w*|неф\w*|притвор\w*|портал\w*|пилястр\w*|лопатк\w*|фриз\w*|свод\w*|кладк\w*|плинф\w*|руст\w*|нервюр\w*|аркатур\w*|позакомарн\w*|четверик\w*|восьмерик\w*|трапезн\w*|паперт\w*|подклет\w*|шатр\w*|кокошник\w*|наличник\w*|карниз\w*|столп\w*|хор[ыа]\b|галере\w*|контрфорс\w*|звонниц\w*|фронтон\w*|антресол\w*|мезонин\w*|пилон\w*|ниш\w*|арк\w*)\b");
    static readonly Regex Quote = new("«[^»]{30,260}»", RegexOptions.Compiled);
    static readonly Regex Measure = R(@"\b\d+(?:[.,]\d+)?\s*(?:м\b|метр|см\b|км\b|кг\b|пуд|тонн|%|раз\b|человек|икон|глав|колокол|этаж|ступен|окон|сажен|аршин|вершк)");

    public static readonly Dictionary<string, string> InterestName = new()
    {
        ["creation"] = "история создания", ["architecture"] = "архитектура", ["architecture_details"] = "архитектурные детали", ["frescoes"] = "фрески",
        ["icons"] = "иконы", ["people"] = "люди", ["war"] = "война", ["restoration"] = "реставрация", ["legends"] = "предания", ["religion"] = "религия и традиции",
        ["curiosities"] = "необычные факты", ["city"] = "город вокруг", ["daily_life"] = "быт", ["crafts"] = "ремёсла и торговля",
    };

    public static string StyleName(string style) => style switch
    {
        "kids" => "детский гид", "facts" => "кратко-факты", "academic" => "академично", "architect" => "архитектор", "school" => "для школьников", _ => "экскурсовод",
    };

    /// <summary>Сколько фрагментов содержательно говорят о теме (≥2 совпадения лексики).</summary>
    public static int TopicHits(string interest, IReadOnlyList<StoryFragment> fragments) =>
        Topic.TryGetValue(interest, out var rx) ? fragments.Count(f => rx.Matches(f.Text).Count >= 2) : fragments.Count;

    public static StoryBlockPlan Build(StoryProfile p, IReadOnlyList<StoryFragment> fragments, ObjectKnowledge? k)
    {
        var plan = new StoryBlockPlan();
        (plan.StepsMin, plan.StepsMax, plan.WordsMin, plan.WordsMax, plan.FirstStepWords, var maxExtra) = p.Depth switch
        {
            "short" => (4, 4, 350, 450, 100, 1),
            "detailed" => (7, 8, 1100, 1400, 200, 3),
            _ => (5, 6, 650, 850, 145, 2),
        };
        var all = string.Join("\n", fragments.Select(f => f.Text));
        var subjects = k?.Subjects ?? [];
        int Subj(params string[] types) => subjects.Count(s => types.Contains(s.Type));
        var events = k?.Events.Count(e => e.Year is > 0 && e.Certainty != "tradition") ?? 0;
        var facts = k?.Facts.Count(f => f.Certainty == "fact") ?? 0;
        var traditions = k?.Traditions.Count ?? 0;
        if (traditions == 0) traditions = Regex.Matches(all, "предани|легенд", RegexOptions.IgnoreCase).Count >= 2 ? 1 : 0;

        // интересы без материала → заметка в конце; блок интереса не включается
        foreach (var i in p.Interests.Where(InterestName.ContainsKey))
        {
            var hits = TopicHits(i, fragments);
            if (i == "legends" && traditions > 0) continue;
            if (i == "curiosities" && facts >= 3) continue; // необычное — это отбор из фактов, а не отдельная лексика
            if (hits == 0) plan.MissingInterests.Add(i);
            else if (hits == 1) plan.ScarceInterests.Add(i);
        }

        var candidates = new List<(StoryBlockSpec Spec, int Priority)>();
        void Add(int priority, StoryBlockSpec s) { if (candidates.Any(c => c.Spec.Id == s.Id)) return; if (s.Material > 0) candidates.Add((s, priority)); else plan.Dropped.Add($"{s.Title}: нет материала"); }

        // 1) интересы: главный — приоритет 10, второй — 30
        for (var n = 0; n < p.Interests.Count && n < 2; n++)
        {
            var i = p.Interests[n];
            if (plan.MissingInterests.Contains(i)) { plan.Dropped.Add($"{InterestName.GetValueOrDefault(i, i)}: нет источников"); continue; }
            var forWhom = $"вы выбрали интерес «{InterestName.GetValueOrDefault(i, i)}»";
            var pr = n == 0 ? 10 : 30;
            var scarce = plan.ScarceInterests.Contains(i) ? 0.5 : 1;
            StoryBlockSpec? s = i switch
            {
                "icons" or "frescoes" => new() { Id = "gallery", Title = "Галерея образов", Form = "cards", Material = Subj("icon", "fresco") >= 2 || TopicHits(i, fragments) >= 2 ? scarce : 0,
                    Instruction = "2–4 карточки произведений (иконы, фрески): title — название произведения как во фрагменте, text — 2–3 предложения: что изображено, кто и когда создал, чем примечательно и какова судьба, со ссылками [n]" },
                "architecture" or "architecture_details" => new() { Id = "facade", Title = "Прочитать фасад", Form = "cards", Material = Subj("building_part", "building") >= 2 || ArchTerm.Matches(all).Count >= 3 ? scarce : 0,
                    Instruction = "2–4 карточки деталей здания: title — деталь (как во фрагменте), text — 2–3 предложения: как она устроена, зачем, что о ней известно, со ссылками [n]; «посмотрите» — только если деталь снаружи и фрагмент её описывает" },
                "creation" or "war" or "restoration" or "city" => new() { Id = "timeline", Title = "Лента времени", Form = "timeline", Material = events >= 4 ? scarce : 0,
                    Instruction = "4–8 событий по порядку: date — дата ровно как во фрагменте, text — одно предложение о событии со ссылкой [n]" },
                "people" => new() { Id = "people", Title = "Люди и судьбы", Form = "cards", Material = Subj("person") >= 2 ? scarce : 0,
                    Instruction = "2–3 карточки людей, связанных с объектом: title — имя как во фрагменте, text — 2–3 предложения: кто он и что связывает его с этим местом — только то, что прямо сказано во фрагменте (владел ≠ жил, умер ≠ погиб), со ссылками [n]" },
                "curiosities" => new() { Id = "didyouknow", Title = "Знаете ли вы", Form = "cards", Material = facts >= 5 ? 1 : 0,
                    Instruction = "3–5 карточек-фактов: title — короткий заголовок-находка, text — 1–2 предложения неожиданного подтверждённого факта со ссылкой [n]; факты, которых нет в других шагах" },
                "religion" => new() { Id = "meaning", Title = "Смысл и традиции", Form = "text", Material = scarce,
                    Instruction = "шаг о посвящении, святынях, службах и символике объекта — только то, что есть во фрагментах" },
                "daily_life" or "crafts" => new() { Id = "life", Title = "Как здесь жили", Form = "text", Material = scarce,
                    Instruction = "шаг о том, как здесь жили, работали и торговали — только по фрагментам" },
                _ => null,
            };
            if (s is null) continue;
            s.Kind = "interest:" + i; s.ForWhom = forWhom;
            Add(pr, s);
        }

        // 2) предание: вне лимита, если разрешено и интересно; иначе — обычный кандидат
        if (p.Legends != "none")
        {
            var wanted = p.Legends == "more" || p.Interests.Contains("legends");
            Add(wanted ? 0 : 50, new StoryBlockSpec
            {
                Id = "legend", Kind = "legend", Title = "По преданию", Form = "text", Mandatory = wanted, Material = traditions > 0 ? 1 : 0,
                ForWhom = wanted ? "вы любите предания" : "предания разрешены в профиле",
                Instruction = "одно предание из фрагментов: начни со слов «По преданию…» или «Легенда гласит…», перескажи его и скажи, что о нём известно по источникам; не выдавай его за событие",
            });
        }

        // 3) стиль: свой блок (детское «Найди сам» — вне лимита и последним)
        var style = p.Style;
        var visible = subjects.Count(s => s.Type is "building_part" or "building" or "other" && s.Preservation is "preserved" or "restored" or "unknown");
        StoryBlockSpec? st = style switch
        {
            "kids" => new() { Id = "findit", Title = "Найди сам", Form = "tasks", Mandatory = true, Last = true, Material = 1,
                Instruction = visible >= 2
                    ? "2–3 задания найти глазами то, что видно снаружи и описано во фрагментах: title — задание ребёнку, answer — подсказка-ответ из рассказа"
                    : "видимых деталей во фрагментах мало: 2–3 вопроса на понимание рассказа: title — вопрос ребёнку, answer — ответ из рассказа" },
            "school" => new() { Id = "quiz", Title = "Проверь себя", Form = "tasks", Material = facts >= 4 ? 1 : 0,
                Instruction = "2–3 вопроса для школьника по рассказу: title — вопрос, answer — короткий ответ из рассказа со ссылкой [n]; один вопрос — о связи с историей страны, если она есть во фрагментах" },
            "architect" => new() { Id = "glossary", Title = "Словарь мастера", Form = "glossary", Material = ArchTerm.Matches(all).Select(m => m.Value.ToLowerInvariant()[..Math.Min(5, m.Value.Length)]).Distinct().Count() >= 3 ? 1 : 0,
                Instruction = "3–5 терминов, которые встречаются во фрагментах: title — термин, text — что это простыми словами и как это устроено именно у этого объекта, со ссылкой [n]" },
            "facts" => new() { Id = "numbers", Title = "В цифрах", Form = "numbers", Material = Measure.Matches(all).Count + events >= 3 ? 1 : 0,
                Instruction = "2–5 чисел: value — число с единицей или год ровно как во фрагменте, text — что оно значит, одним предложением со ссылкой [n]" },
            "academic" => new() { Id = "howweknow", Title = "Как мы это знаем", Form = "text", Material = (k?.Conflicts.Count ?? 0) > 0 || Regex.IsMatch(all, "исследовател|летопис|по мнению|датир|раскоп", RegexOptions.IgnoreCase) ? 1 : 0,
                Instruction = "шаг о том, откуда известны сведения: летописи, документы, раскопки, версии исследователей и в чём они расходятся — только по фрагментам" },
            _ => new() { Id = "voice", Title = "Голос эпохи", Form = "quote", Material = Quote.IsMatch(all) ? 1 : 0,
                Instruction = "1–2 цитаты из фрагментов почти дословно (летопись, документ, исследователь, очевидец): text — цитата, title — чьи это слова; затем 1–2 предложения, почему эти слова важны" },
        };
        st.Kind = "style:" + style; st.ForWhom = $"вы выбрали подачу «{StyleName(style)}»";
        Add(st.Mandatory ? 0 : 20, st);

        // 4) знания и повторный визит
        if (p.Knowledge == "expert")
            Add(40, new StoryBlockSpec { Id = "expert", Kind = "knowledge:expert", Title = "Для знатоков", Form = "cards", ForWhom = "вы указали, что хорошо знаете тему",
                Material = (k?.Conflicts.Count ?? 0) + (k?.Facts.Count(f => f.Certainty == "hypothesis") ?? 0) >= 1 || facts >= 8 ? 1 : 0,
                Instruction = "2–3 карточки для знатока: редкие подробности, датировки, версии исследователей и в чём они расходятся, со ссылками [n]; без азов" });
        if (p.SeenFactIds.Count > 0)
            Add(45, new StoryBlockSpec { Id = "revisit", Kind = "revisit", Title = "Что вы могли не заметить", Form = "cards", ForWhom = "вы уже бывали здесь", Material = facts >= 6 ? 1 : 0,
                Instruction = "2–3 карточки о деталях, о которых посетитель ещё не слышал: title — деталь, text — 1–2 предложения со ссылкой [n]" });

        // отбор: обязательные — всегда; остальные — по приоритету в пределах лимита
        foreach (var (s, _) in candidates.Where(c => c.Spec.Mandatory)) plan.Blocks.Add(s);
        foreach (var (s, pr) in candidates.Where(c => !c.Spec.Mandatory).OrderBy(c => c.Priority).ThenByDescending(c => c.Spec.Material))
        {
            if (plan.Blocks.Count(b => !b.Mandatory) >= maxExtra) { plan.Dropped.Add($"{s.Title}: не вошёл в лимит объёма"); continue; }
            if (plan.Blocks.Any(b => b.Id == s.Id)) continue;
            plan.Blocks.Add(s);
        }
        return plan;
    }

    /// <summary>Скелет рассказа для модели: каркас, блоки и их формы, бюджет, переходы.</summary>
    public static string PromptText(StoryBlockPlan plan, StoryProfile p)
    {
        var sb = new StringBuilder("\nСКЕЛЕТ РАССКАЗА (составлен по профилю посетителя, соблюдай его):\n");
        sb.Append($"• Всего {plan.StepsMin}{(plan.StepsMax > plan.StepsMin ? "–" + plan.StepsMax : "")} шагов, всего около {plan.WordsMin}–{plan.WordsMax} слов, если материала хватает. Блоки ниже входят в это число шагов.\n");
        // бюджет слов шагам главной истории: цель минус первый шаг и блоки (блок-список ≈ 70 слов, блок-текст ≈ средний шаг)
        var target = (plan.WordsMin + plan.WordsMax) / 2;
        var listBlocks = plan.Blocks.Count(b => b.Form != "text");
        var storySteps = Math.Max(1, (plan.StepsMin + plan.StepsMax) / 2 - 1 - plan.Blocks.Count);
        var perStep = Math.Max(80, (target - plan.FirstStepWords - listBlocks * 70) / (storySteps + plan.Blocks.Count(b => b.Form == "text")));
        sb.Append($"• Шаг 1 — «Что перед вами» (focus = basics, block = \"\"), около {plan.FirstStepWords} слов.\n");
        sb.Append($"• Дальше — шагов главной истории (block = \"\"): {storySteps}, КАЖДЫЙ около {perStep} слов ({perStep / 14}–{perStep / 11} предложений); темы и порядок выбираешь ты; главному интересу — не меньше половины шагов. Короче — только если во фрагментах действительно нет материала.\n");
        if (plan.Blocks.Count > 0) sb.Append("Все блок-шаги ниже ОБЯЗАТЕЛЬНЫ — у каждого поле block с его id:\n");
        foreach (var b in plan.Blocks)
        {
            sb.Append($"• Блок-шаг block = \"{b.Id}\", title = «{b.Title}»{(b.Last ? ", ПОСЛЕДНИМ шагом" : ", поставь туда, где он продолжает мысль предыдущего шага")}: ");
            sb.Append(b.Form == "text" ? $"обычный шаг (text): {b.Instruction}.\n" : $"text — 1–2 предложения-перехода, которые подхватывают мысль предыдущего шага и подводят к блоку; items — {b.Instruction}.\n");
        }
        sb.Append("ПЕРЕХОДЫ. Первая фраза каждого шага (кроме первого) подхватывает предмет, событие или мысль из конца предыдущего шага — по времени, по тому же предмету, на контрасте, по причине (только если причина есть во фрагменте) или как другая сторона той же темы. " +
                  "Никаких анонсов: «перейдём к», «а теперь», «давайте», «в завершение», «следующий блок». Связь не должна добавлять фактов, которых нет во фрагментах.\n");
        sb.Append("Если по какому-то интересу материала нет, ничего о нём не придумывай и не пиши об этом — это сообщит приложение.\n");
        return sb.ToString();
    }

    public static JsonObject ItemSchema() => StoryLlm.Obj(new JsonObject
    {
        ["title"] = StoryLlm.Str(), ["text"] = StoryLlm.Str(), ["date"] = StoryLlm.Str(), ["value"] = StoryLlm.Str(), ["answer"] = StoryLlm.Str(),
    });

    public static List<StoryBlockItem>? ParseItems(JsonNode? node)
    {
        static string S(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s.Trim() : v.ToString()) : "";
        IEnumerable<JsonNode?> items = node switch
        {
            JsonArray a => a,
            JsonObject o => o.Select(kv => kv.Value is JsonObject v ? (JsonNode)Merge(v, kv.Key) : new JsonObject { ["title"] = kv.Key, ["text"] = S(kv.Value) }),
            _ => [],
        };
        static JsonObject Merge(JsonObject v, string key) { var c = (JsonObject)v.DeepClone(); c["title"] ??= key; return c; }
        var list = new List<StoryBlockItem>();
        foreach (var n in items)
        {
            if (n is JsonValue) { list.Add(new StoryBlockItem { Text = S(n) }); continue; }
            if (n is not JsonObject o) continue;
            string F(params string[] keys) { foreach (var k in keys) if (S(o[k]) is { Length: > 0 } x) return x; return ""; }
            list.Add(new StoryBlockItem
            {
                Title = F("title", "term", "name", "task", "question", "who", "event"), Text = F("text", "description", "meaning", "caption", "quote", "fact").Trim('«', '»', '"', ' '),
                Date = F("date", "year"), Value = F("value", "number"), Answer = F("answer", "hint"),
            });
        }
        return list.Where(i => i.Title.Length + i.Text.Length + i.Value.Length > 0).ToList();
    }

    /// <summary>Проверка элементов блоков по фрагментам: без опоры — выбросить; блок без элементов остаётся только как текст.</summary>
    public static int Validate(List<StoryStep> steps, IReadOnlyList<StoryFragment> fragments, List<string> warnings)
    {
        int dropped = 0;
        var byN = fragments.ToDictionary(f => f.N, f => f.Text);
        string Src(string s) { var ids = StoryChecks.Cites(s).Where(byN.ContainsKey).ToList(); return ids.Count > 0 ? string.Join("\n", ids.Select(i => byN[i])) : string.Join("\n", fragments.Select(f => f.Text)); }
        foreach (var st in steps.Where(s => s.Items is { Count: > 0 }))
        {
            var keep = new List<StoryBlockItem>();
            foreach (var it in st.Items!)
            {
                var src = Src(it.Title + " " + it.Text + " " + it.Answer);
                bool NumsOk(string s) => Regex.Matches(StoryChecks.StripCites(s), @"\d+").All(m => src.Contains(m.Value));
                var ok = st.Form switch
                {
                    "timeline" => it.Date.Length > 0 && Regex.Matches(it.Date, @"\d{3,4}").All(m => src.Contains(m.Value)) && StoryExtras.Support(it.Text, src) >= 0.4,
                    "numbers" => Regex.IsMatch(it.Value, @"\d") && Regex.Matches(it.Value, @"\d+").All(m => src.Contains(m.Value)) && it.Text.Length > 0,
                    "quote" => StoryChecks.StripCites(it.Text).Trim('«', '»', '"', ' ').Length >= 25 && StoryExtras.Support(it.Text, src) >= 0.7,
                    "glossary" => it.Title.Length > 0 && src.Contains(it.Title[..Math.Min(5, it.Title.Length)], StringComparison.OrdinalIgnoreCase) && StoryExtras.Support(it.Text, src) >= 0.35,
                    "tasks" => it.Title.Length > 0 && NumsOk(it.Title + " " + it.Answer),
                    _ => it.Text.Length > 0 && StoryExtras.Support(it.Title + " " + it.Text, src) >= 0.5 && NumsOk(it.Text),
                };
                if (ok) keep.Add(it); else dropped++;
            }
            st.Items = keep;
        }
        if (dropped > 0) warnings.Add($"Элементы блоков без опоры на источник выброшены: {dropped}.");
        return dropped;
    }

    /// <summary>Заметка в конце рассказа: по каким интересам не нашлось данных — голосом роли.</summary>
    public static string? MissingNote(StoryBlockPlan plan, string style)
    {
        if (plan.MissingInterests.Count == 0 && plan.ScarceInterests.Count == 0) return null;
        string Names(List<string> l) => string.Join(", ", l.Select(i => $"«{InterestName.GetValueOrDefault(i, i)}»"));
        var parts = new List<string>();
        if (plan.MissingInterests.Count > 0)
            parts.Add(style == "kids"
                ? $"Про {Names(plan.MissingInterests)} я ничего надёжного не нашёл — поэтому рассказал о самом главном."
                : $"По теме {Names(plan.MissingInterests)} для этого объекта не нашлось источников — поэтому мы рассказали о главном.");
        if (plan.ScarceInterests.Count > 0)
            parts.Add(style == "kids"
                ? $"Про {Names(plan.ScarceInterests)} нашлось совсем немного — всё, что есть, уже в рассказе."
                : $"Сведений по теме {Names(plan.ScarceInterests)} в источниках немного — всё найденное вошло в рассказ.");
        return string.Join(" ", parts);
    }
}
