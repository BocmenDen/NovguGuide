using System.Text;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Services.Fast;

//// <summary>Персонализация быстрой карточки, сведённая к тому, что нужно плану и промпту.</summary>
/// <param name="Interests">Темы для отбора фрагментов: темы фокуса, а без фокуса — основные темы.</param>
/// <param name="Focus">Акцент карточки (темы по убыванию важности); пусто — сбалансированная карточка.</param>
public sealed record FastProfile(string Style, string Length, IReadOnlyList<string> Interests, string Legends, bool Timeline, bool Kids, IReadOnlyList<string> Focus)
{
    /// <summary>Темы карточки (docs/aiguide/CARD-FOCUS-PLAN.md): у каждой есть раздел, если о ней есть материал.</summary>
    public static readonly string[] AllTopics = ["history", "architecture", "icons", "legends", "views"];

    /// <summary>Из профиля пользователя Guide и поля focus запроса: стиль, объём, легенды, хронология, акцент, дети.</summary>
    /// <param name="focus">Поле focus запроса; null — взять из preferences.interests (обратная совместимость), пусто — без акцента.</param>
    public static FastProfile From(Preferences p, IEnumerable<string>? focus = null)
    {
        var style = p.WithKids || p.NarrativeStyle == NarrativeStyle.Kids ? "kids"
            : p.NarrativeStyle == NarrativeStyle.Academic ? "academic"
            : p.NarrativeStyle == NarrativeStyle.Facts || p.Presentation == Presentation.Brief ? "facts" : "story";
        var length = p.TextLength switch { TextLength.Short => "short", TextLength.Detailed => "detailed", _ => "medium" };
        var topics = (focus ?? p.Interests.Select(i => i.ToString())).Select(NormalizeTopic).OfType<string>().Distinct().Take(3).ToList();
        var legends = p.LegendDensity switch { LegendDensity.None => "none", LegendDensity.Low => "low", LegendDensity.High => "high", _ => "medium" };
        IReadOnlyList<string> scoring = topics.Count > 0 ? topics : ["history", "architecture", "icons"];
        return new(style, length, scoring, legends, p.IncludeTimeline, p.WithKids, topics);
    }

    /// <summary>Тема из поля focus или из interests: history/historyPeople/people, architecture, icons/iconsFrescoes, legends, views/viewsPhoto.</summary>
    public static string? NormalizeTopic(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "history" or "historypeople" or "people" => "history",
        "architecture" => "architecture",
        "icons" or "iconsfrescoes" or "frescoes" => "icons",
        "legends" => "legends",
        "views" or "viewsphoto" or "photo" => "views",
        _ => null,
    };

    public bool HasFocus => Focus.Count > 0;

    /// <summary>Ключ кэша: все поля, влияющие на карточку (ToString у record печатает списки как имя типа).</summary>
    public string Key() => $"{Style}|{Length}|{Legends}|{Timeline}|{Kids}|{string.Join(",", Focus)}";

    /// <summary>Сухая подача (факты, академично): без связок и обращений к слушателю.</summary>
    public bool Dry => Style is "facts" or "academic";

    /// <summary>Сколько фрагментов источников дать модели: подробной карточке нужно больше материала, иначе она выходит короче средней.</summary>
    public int Fragments(int baseCount) => Length switch { "short" => Math.Max(4, baseCount - 1), "detailed" => baseCount + 2, _ => baseCount };

    /// <summary>Сколько страниц брать из поиска и сколько знаков текста давать с одной страницы.</summary>
    public int ExtractPages(int baseCount) => Length == "detailed" ? baseCount + 3 : baseCount;
    // 8 фрагментов × 1800 знаков ≈ 5,3k токенов промпта + до 2k ответа — в контекст 8k без перезагрузки модели.
    public int FragmentChars(int baseChars) => Length == "detailed" ? baseChars + 300 : baseChars;

    /// <summary>Множитель объёма материала для облачной модели: глубина карточки требует пропорционально больше источников.</summary>
    public double MaterialScale => Length switch { "short" => 0.6, "detailed" => 1.5, _ => 1.0 };
}

/// <summary>
/// План карточки и промпт строит код: набор блоков и их объём следуют персонализации,
/// модель только заполняет блоки по пронумерованным фрагментам.
/// </summary>
public static class BlockPlanner
{
    /// <summary>Тема раздела: о чём писать раздел (заголовок модель придумывает сама по содержанию).</summary>
    static readonly Dictionary<string, string> Topics = new()
    {
        ["architecture"] = "устройство и архитектура", ["icons"] = "иконы, фрески и роспись", ["history"] = "люди и события",
        ["people"] = "люди", ["views"] = "что видно снаружи и откуда смотреть", ["legends"] = "предания",
    };
    public static readonly Dictionary<string, string> TopicHeadings = new()
    {
        ["architecture"] = "Архитектура", ["icons"] = "Иконы и фрески", ["history"] = "История и люди", ["people"] = "Люди",
        ["views"] = "Что посмотреть", ["legends"] = "Предания",
    };

    /// <summary>
    /// Указатель к главе фокуса: короткие карточки «название ¦ где ¦ дата ¦ на что посмотреть» по предметам, о которых рассказано в главе.
    /// Рассказ — в главе; указатель его не пересказывает, а помогает найти предмет на месте.
    /// </summary>
    public static readonly Dictionary<string, (string Heading, string Item)> FocusBlocks = new()
    {
        ["icons"] = ("Где найти образы", "название иконы или фрески ¦ где в храме или где хранится сейчас ¦ датировка ¦ одна строка: на что посмотреть на месте"),
        ["architecture"] = ("Где это увидеть", "элемент здания ¦ где его увидеть ¦ время ¦ одна строка: на что обратить внимание"),
        ["history"] = ("Кто есть кто", "имя ¦ кто это ¦ годы ¦ одна строка: чем связан с местом"),
        ["views"] = ("Точки съёмки", "где встать ¦ что в кадре ¦ — ¦ одна строка: что видно и чем ракурс хорош"),
    };

    /// <summary>Ориентир объёма всей карточки, слов (кратко ~300, средне ~650, подробно ~1100).</summary>
    public static int TotalWords(FastProfile p) => (int)Math.Round((p.Length switch { "short" => 300, "detailed" => 1100, _ => 650 }) * (p.Kids ? 0.85 : 1.0));

    /// <summary>Главы фокуса (не больше двух; третья тема фокуса вплетается в рассказ). «Виды» — не глава, а точки съёмки.</summary>
    public static List<string> FocusChapters(FastProfile p, bool hasLegendFragments) =>
        p.Focus.Where(t => t != "views" && (t != "legends" || hasLegendFragments)).Take(2).ToList();

    /// <summary>Объём сквозного рассказа: без фокуса он и есть карточка (~60 %), с фокусом — 30 %, остальное отдано главе фокуса.</summary>
    public static int StoryWords(FastProfile p, int chapters = -1)
    {
        var withFocus = chapters < 0 ? p.HasFocus : chapters > 0;
        return Math.Max(90, (int)Math.Round(TotalWords(p) * (withFocus ? (p.Length == "short" ? 0.35 : 0.30) : (p.Length == "short" ? 0.65 : 0.60))));
    }

    /// <summary>Объём всех глав фокуса: самая подробная часть карточки (кратко 30 %, иначе 40 %).</summary>
    public static int FocusWords(FastProfile p) => (int)Math.Round(TotalWords(p) * (p.Length == "short" ? 0.30 : 0.40));

    /// <summary>
    /// План — рассказ, а не набор справок: зацепка → сквозной рассказ (история, устройство, убранство вплетены в сюжет;
    /// с фокусом — заканчивается переходом к главе) → глава фокуса, продолжение рассказа, самая подробная (+ указатель «где найти»)
    /// → вторая глава фокуса → предания (если не в фокусе — коротко) → справочный хвост: факты, «посмотрите сами», вопрос, хронология.
    /// </summary>
    /// <param name="hasLegendFragments">Есть ли во фрагментах предания (иначе блок преданий не планируется — не выдумывать).</param>
    /// <param name="summaryReady">Сводка и датировка уже показаны кодом из Википедии — модели их не писать.</param>
    /// <param name="coverage">Покрытие тем фрагментами (high/medium/low); при слабом покрытии глава фокуса короче и без указателя.</param>
    public static List<FastPlanBlock> Plan(FastProfile p, bool hasLegendFragments, bool summaryReady, IReadOnlyDictionary<string, string>? coverage = null)
    {
        string Cov(string t) => coverage?.GetValueOrDefault(t) ?? "high";
        var plan = new List<FastPlanBlock> { new("hook", FastBlockKind.Hook, "", 30) };
        if (!summaryReady)
        {
            plan.Add(new("summary", FastBlockKind.Summary, "", 25));
            plan.Add(new("dating", FastBlockKind.Dating, "Датировка", 1));
        }
        var chapters = FocusChapters(p, hasLegendFragments);
        plan.Add(new("story", FastBlockKind.Text, p.Dry ? "Обзор" : "", StoryWords(p, chapters.Count)));

        var items = p.Length switch { "short" => 0, "detailed" => 5, _ => 3 };
        if (p.Kids) items = Math.Min(items, 3);
        var focusWords = FocusWords(p);
        for (var i = 0; i < chapters.Count; i++)
        {
            var t = chapters[i];
            var share = chapters.Count == 1 ? 1.0 : i == 0 ? 0.6 : 0.4;
            var words = (int)Math.Round(focusWords * share * (Cov(t) == "low" ? 0.6 : 1.0));
            if (t == "legends") plan.Add(new("legends", FastBlockKind.Legend, "Предания", words));
            else
            {
                plan.Add(new("section-" + t, FastBlockKind.Text, TopicHeadings[t], words));
                if (items > 0 && Cov(t) != "low") plan.Add(new("items-" + t, FastBlockKind.Items, FocusBlocks[t].Heading, items));
            }
        }
        if (p.Focus.Contains("views")) plan.Add(new("items-views", FastBlockKind.Items, FocusBlocks["views"].Heading, Math.Max(3, items)));
        if (!chapters.Contains("legends") && hasLegendFragments && (p.Legends != "none" || p.Focus.Contains("legends")))
        {
            var lw = TotalWords(p) * (p.Legends switch { "low" => 0.05, "high" => 0.12, _ => 0.08 });
            plan.Add(new("legends", FastBlockKind.Legend, "Предания", Math.Max(30, (int)Math.Round(lw))));
        }

        var facts = (p.Length switch { "short" => 3, "detailed" => 5, _ => 4 }) + (p.Dry ? 2 : 0);
        plan.Add(new("facts", FastBlockKind.Facts, p.Dry ? "Факты" : "Любопытные факты", facts));
        if (p.Focus.Contains("views") || p.Focus.Contains("architecture") || p.Kids || !p.Dry)
            plan.Add(new("look", FastBlockKind.Look, "Посмотрите сами", p.Focus.Contains("views") ? 3 : 2));
        if (p.Kids) plan.Add(new("question", FastBlockKind.Question, "Вопрос", 1));
        if (p.Timeline) plan.Add(new("timeline", FastBlockKind.Timeline, "Хронология", p.Length == "short" ? 4 : p.Length == "detailed" ? 7 : 5));
        return plan;
    }

    /// <summary>Что вплести в сквозной рассказ: все основные темы, кроме тех, у которых своя глава.</summary>
    static List<string> Woven(FastProfile p, IReadOnlyList<FastPlanBlock> plan) =>
        new[] { "history", "architecture", "icons" }.Where(t => !plan.Any(b => b.Key == "section-" + t)).ToList();

    static string Paragraphs(int words) => words <= 130 ? "1 абзац" : words <= 260 ? "2–3 абзаца" : "4–5 абзацев";

    /// <summary>Объём в предложениях: модели держат число предложений лучше, чем число слов.</summary>
    static string Sentences(int words) { var n = Math.Max(2, (int)Math.Round(words / 15.0)); return $"{n}–{n + 2} предложений"; }

    /// <summary>Сколько предложений о каждом элементе фокус-блока: объём — это глубина рассказа о предмете.</summary>
    public static string ItemSentences(FastProfile p) => p.Kids ? "2 предложения" : p.Length switch { "short" => "1 предложение", "detailed" => "3–5 предложений", _ => "2–3 предложения" };

    /// <summary>
    /// Объём как глубина: «средне» и «подробно» не добавляют новых тем, а раскрывают названные предметы (икону, фреску, элемент здания, человека)
    /// подробностями из фрагментов; «кратко» — главное по одному факту.
    /// </summary>
    public static string DepthText(FastProfile p) => p.Length switch
    {
        "short" => "Объём «кратко»: только главное, по одному факту о предмете, без подробностей. ",
        "detailed" => "Объём «подробно» — это глубина: если называешь конкретную икону, фреску, элемент здания, человека или событие, раскрой его в 3–5 предложениях " +
                      "всем, что о нём есть во фрагментах: что изображено или как устроено, кто и когда создал, что с ним было потом (утраты, реставрации, перенос), на какую деталь посмотреть. " +
                      "Лучше раскрыть меньше предметов, но полностью, чем перечислить много по строчке. Используй подробности фрагментов, не оставляй их без внимания. ",
        _ => "Объём «средне» — это глубина, а не перечень: если называешь конкретную икону, фреску, элемент здания, человека или событие, раскрой его в 2–3 предложениях " +
             "по фрагментам: что изображено или как устроено, кто и когда создал, чем примечательно. Лучше раскрыть меньше предметов, чем перечислить много одной строкой. ",
    };

    /// <summary>Как подавать материал: голос, длина предложений, словарь, связки — у каждого стиля свой (персонализация не только набор блоков).</summary>
    static string StyleText(FastProfile p) => p.Style switch
    {
        "facts" => "сжато и по делу: каждое предложение — конкретный факт (дата, имя, число, деталь), без лирики, оценок и обращений к читателю. " +
                   "Предложения короткие, по 8–14 слов. Пример тона: «Стены сложены из известняка на растворе с толчёным кирпичом [2].»",
        "academic" => "академично, как путеводитель для специалиста: точные термины (неф, апсида, барабан, закомары, синтрон, плинфа) без пояснений, " +
                      "датировки и атрибуции («по летописи», «по данным раскопок», «по мнению исследователей»), если они есть во фрагменте; нейтральный тон, без обращений. " +
                      "Предложения могут быть длинными (до 30 слов). Пример тона: «Перекрытия хор и первого яруса галерей возводились одновременно со стенами [1].»",
        "kids" => "для семьи с детьми 8–12 лет. Говори с детьми как добрый экскурсовод: короткие предложения до 12 слов, простые слова. " +
                  "Каждое трудное слово объясни в скобках или сравнением с привычным: «апсида (полукруглый выступ, где алтарь)», «плинфа — тонкий старинный кирпич». " +
                  "Даты делай понятными: к году можно добавить словами, сколько это лет назад («почти тысячу лет назад»); к размеру — сравнение с привычным, только если оно очевидно верно. " +
                  "В каждом текстовом блоке одно короткое обращение: «Представьте…», «Посмотрите…», «Угадайте…». " +
                  "Жестокие эпизоды (казни, резня, войны) — одной мягкой фразой без подробностей. Пример тона (номер [n] — только у фактов): " +
                  "«Посмотрите наверх! На кресте сидит голубь, его отлили из свинца [1]. Говорят, он охраняет город [1].»",
        _ => "живой рассказ экскурсовода, который ведёт группу: обращайся к слушателю на «вы», связывай факты причинами и следствиями («поэтому», «но», «а через сто лет…»), " +
             "начинай блок с человека, события или того, что видно, а не с даты; чередуй короткие и длинные предложения; можно риторический вопрос. " +
             "Пример тона (номер [n] — только у фактов): «Князь Владимир не дожил до освящения всего несколько дней [2]. Его похоронили здесь же, и собор стал княжеской усыпальницей [2]. " +
             "Обратите внимание на южную галерею.»",
    };

    public static string PlanText(IReadOnlyList<FastPlanBlock> plan, FastProfile p)
    {
        var sb = new StringBuilder();
        foreach (var b in plan)
        {
            var line = b.Kind switch
            {
                FastBlockKind.Hook => "@hook   (1–2 предложения-зацепки: " + (p.Style switch
                {
                    "kids" => "обратись к ребёнку и предложи что-то найти или угадать глазами прямо отсюда, потом самое удивительное простыми словами.",
                    "story" => "начни с того, что видно с места (главы, вход, стены), потом самое удивительное; без описаний света, погоды и настроения.",
                    _ => "самый важный факт об объекте.",
                }) + (p.HasFocus ? $" Удивительное возьми из темы «{Topics[p.Focus[0]]}», если о ней есть факт во фрагментах.)" : ")"),
                FastBlockKind.Summary => "@summary   (одно предложение: что это за объект, когда построен и что в нём сейчас.)",
                FastBlockKind.Dating => "@dating   (одна строка «- период или год постройки [n]».)",
                FastBlockKind.Text when b.Key == "story" =>
                    $"@text story   (ГЛАВНЫЙ связный рассказ: {Paragraphs(b.Words)}, около {b.Words} слов ({Sentences(b.Words)}), не короче; абзацы разделяй пустой строкой. " +
                    "это сюжет, а не справка: веди от начала к сегодняшнему дню (кто и зачем построил, что было дальше, каким храм дошёл до нас), каждый абзац вытекает из предыдущего. " +
                    (Woven(p, plan) is { Count: > 0 } woven
                        ? $"По ходу сюжета вплети {string.Join(", ", woven.Select(t => Topics[t]))} — там, где это к месту в истории, а не отдельными абзацами-перечнями. "
                        : "") +
                    (plan.FirstOrDefault(x => x.Key.StartsWith("section-") || (x.Key == "legends" && p.Focus.Contains("legends"))) is { } next
                        ? $"О теме «{Topics[next.Key == "legends" ? "legends" : next.Key["section-".Length..]]}» здесь только упомяни: ей посвящена следующая глава. Закончи рассказ фразой-переходом, которая подводит к ней.)"
                        : ")"),
                FastBlockKind.Text when b.Key.StartsWith("section-") =>
                    $"@text {b.Key} | ЗАГОЛОВОК   (ГЛАВА В ФОКУСЕ — продолжение рассказа о теме «{Topics[b.Key["section-".Length..]]}», самая подробная часть карточки: " +
                    $"{Paragraphs(b.Words)}, около {b.Words} слов ({Sentences(b.Words)}), не короче. Начни с перехода от того, на чём закончился рассказ, а не с определения. " +
                    "Веди как экскурсию от одного предмета к другому, связывая их («рядом…», «а напротив…», «позже…»); " +
                    (p.Length == "short" ? "назови главное и чем оно знаменито. " : "каждый названный предмет раскрой: что изображено или как устроено, кто и когда создал, что с ним было потом, на какую деталь посмотреть — всё, что есть во фрагментах. ") +
                    "Вместо слова ЗАГОЛОВОК напиши свой заголовок 3–7 слов по содержанию главы; не повторяй факты рассказа.)",
                FastBlockKind.Items =>
                    $"@items {b.Key} | {b.Heading}   (указатель к главе: {b.Words} пунктов «- {FocusBlocks[b.Key["items-".Length..]].Item}» [n]; части разделяй знаком ¦, " +
                    "неизвестную часть оставь пустой. Только предметы, о которых рассказано в главе выше; не пересказывай главу, а подскажи, что искать на месте.)",
                FastBlockKind.Text => $"@text {b.Key} | {b.Heading}   ({Math.Max(2, (int)Math.Round(b.Words / 16.0))}–{Math.Max(3, (int)Math.Round(b.Words / 13.0))} предложений, около {b.Words} слов.)",
                FastBlockKind.Legend => p.Focus.Contains("legends")
                    ? $"@legend | {b.Heading}   (ГЛАВА В ФОКУСЕ — продолжение рассказа, самая подробная часть: около {b.Words} слов ({Sentences(b.Words)}), не короче. " +
                      "Перескажи предания из фрагментов связно, одно за другим, каждое начинай с «По преданию» или «Легенда гласит»; после предания — что известно на самом деле, если это есть во фрагментах.)"
                    : $"@legend | {b.Heading}   (около {b.Words} слов ({Sentences(b.Words)}), только предания из фрагментов, каждое начинай с «По преданию» или «Легенда гласит».)",
                FastBlockKind.Facts => $"@facts | {b.Heading}   ({b.Words} пунктов «- …», один пункт — один факт; только факты, которых НЕТ в блоках выше: числа, рекорды, необычные детали.)",
                FastBlockKind.Look => $"@look | {b.Heading}   ({b.Words} пункта «- …»: куда посмотреть и что там найти; не повторяй блоки выше.)",
                FastBlockKind.Question => p.Kids
                    ? "@question   (одна строка «- задание-загадка ребёнку про то, что можно увидеть или представить (Найдите…, Сосчитайте…, Как вы думаете, зачем…?) — короткий ответ [n].» Не спрашивай год постройки.)"
                    : "@question   (одна строка «- Когда/кто/что …? — короткий ответ [n].» без слов «Вопрос» и «Ответ».)",
                FastBlockKind.Timeline => $"@timeline | Хронология   ({b.Words} строк «- дата | событие [n]», по порядку дат.)",
                _ => "",
            };
            sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }

    public static string SystemPrompt(FastProfile p, bool json = false) =>
        "Ты — экскурсовод в Великом Новгороде. Собери карточку объекта по пронумерованным фрагментам. " +
        $"Подача (главное — пиши именно так): {StyleText(p)} " + DepthText(p) +
        "Правила: факты — ТОЛЬКО из фрагментов; не используй слова «словно», «будто», «величественный», «поражает», «к небесам», «дыхание веков», «хранит историю». " +
        (p.Dry
            ? "Ничего не добавляй от себя: ни оценок, ни выводов, ни связок вроде «подчёркивая», «таким образом». "
            : "Разрешены короткие связки без фактов (обращение, вопрос, «посмотрите…», «представьте…»): в них нет дат, чисел и имён, номер [n] им не нужен; не больше одной на блок. ") +
        "Пересказывай своими словами: меняй порядок и слова, не переписывай подряд больше 6 слов фрагмента; одно предложение — одна мысль. " +
        "Текстовый блок (@text, @legend) — связные предложения абзацами, НЕ список «- …»; соседние предложения связаны по смыслу. Главный рассказ (@text story) пиши полностью, это основа карточки. " +
        "Рассказ и главы читаются подряд как одна экскурсия: глава продолжает рассказ с того места, где он остановился, а не начинается заново. " +
        "В КАЖДОМ предложении с фактом и в каждом пункте перед точкой ставь номер фрагмента: «…построен в 1045 году [1].» " +
        "Даты, числа и имена — только из того фрагмента, номер которого ставишь. Не повторяй один факт в разных блоках. " +
        "Блок, для которого во фрагментах нет сведений, пропусти целиком. Легенды и предания — только в блоке @legend, если он есть в плане; в остальных блоках — только факты. " +
        (json ? CardJson.FormatRule : "Формат ответа: метка блока ровно как в плане (без описания в скобках) на ОТДЕЛЬНОЙ строке, текст блока — со следующей строки; " +
        "каждый пункт списка — с новой строки, начиная с «- ». Без markdown. Пример:\n@hook\nПервое предложение [1].\n@facts | Факты\n- Пункт [2].\n- Пункт [3].\n@end");

    public static string UserPrompt(string objectName, string city, IReadOnlyList<FastPlanBlock> plan, FastProfile p, IReadOnlyList<FastFragment> fragments) =>
        $"Объект: {objectName}, {city}.\n\nПлан карточки:\n{PlanText(plan, p)}\n@end\n\nФрагменты:\n" +
        string.Join("\n\n", fragments.Select(f => $"[{f.N}] {f.Title}\n{f.Text}"));

    /// <summary>Запросы без LLM: обзор + по одному на тему фокуса (без фокуса — архитектура и иконы) + предания; не больше 4.</summary>
    public static List<string> Queries(string shortName, string city, FastProfile p)
    {
        var tpl = new Dictionary<string, string>
        {
            ["architecture"] = "архитектура устройство храма", ["icons"] = "фрески иконы роспись", ["history"] = "летопись строительство история",
            ["people"] = "князь епископ кто строил", ["legends"] = "легенды предания", ["views"] = "вид откуда смотреть фото",
        };
        var keys = p.HasFocus ? p.Focus.ToList() : ["architecture", "icons"];
        if (p.Legends != "none" && !keys.Contains("legends")) keys.Add("legends");
        var city1 = city.Split(' ').Last();
        return [$"{shortName} {city} история", .. keys.Where(tpl.ContainsKey).Take(3).Select(k => $"{shortName} {city1} {tpl[k]}")];
    }

    /// <summary>Сводка и датировка кодом из преамбулы статьи Википедии (показываются сразу, до модели).</summary>
    public static (string Summary, string Dating) FromWikipedia(string extract)
    {
        if (string.IsNullOrWhiteSpace(extract)) return ("", "");
        var lead = Regex.Replace(extract.Split('\n')[0], @"\s*\([^()]*\)", "");
        var sents = Regex.Split(lead, @"(?<=[.!?])\s+(?=[А-ЯЁ])");
        var summary = string.Join(" ", sents.Take(2));
        if (summary.Length > 420) summary = summary[..420];
        var head = extract[..Math.Min(3000, extract.Length)];
        var m = Regex.Match(head, @"(\d{4})\s*[–—-]\s*(\d{4})");
        var dating = m.Success ? $"{m.Groups[1].Value}–{m.Groups[2].Value}" : "";
        if (dating.Length == 0)
        {
            var m2 = Regex.Match(head, @"(?:построен|возведён|заложен|основан)\w*[^.]{0,40}?(\d{4})");
            if (m2.Success) dating = m2.Groups[1].Value;
        }
        return (summary, dating);
    }
}
