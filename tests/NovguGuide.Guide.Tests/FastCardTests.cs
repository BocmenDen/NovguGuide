using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers.Real;
using NovguGuide.Guide.Services.Fast;

namespace NovguGuide.Guide.Tests;

/// <summary>Быстрая карточка: разбор потока по блокам, проверка предложений кодом, отбор фрагментов, план. Без сети.</summary>
public class FastCardTests
{
    const string F1 = "Софийский собор построен в 1045—1050 годах по повелению новгородского князя Владимира Ярославича. " +
                      "Центральный купол впервые позолочен в 1408 году. Главный западный вход украшен бронзовыми Магдебургскими вратами XII века.";
    const string F2 = "По преданию, в 1570 году на кресте Софии присел голубь и окаменел от ужаса при виде расправы над новгородцами. " +
                      "Легенда гласит, что пока голубь не слетит, город будет хранить Богородица.";
    const string F3 = "...а в том время служили во храме святых праведных богоотец Иоакима и Анны. И устроив церковь приведоша иконных писцов из Ца-ряграда.";

    static SentenceChecker Checker(bool strict = false) =>
        new(new Dictionary<int, string> { [1] = F1, [2] = F2, [3] = F3 }, "Софийский собор", "Великий Новгород", strict);

    static List<FastPlanBlock> Plan() =>
    [
        new("hook", FastBlockKind.Hook, "", 30), new("architecture", FastBlockKind.Text, "Архитектура", 75),
        new("legends", FastBlockKind.Legend, "Предания", 60), new("facts", FastBlockKind.Facts, "Любопытные факты", 3),
        new("timeline", FastBlockKind.Timeline, "Хронология", 3),
    ];

    [Fact]
    public void Parser_StreamsSentencesAcrossPieces_AndChecksEach()
    {
        var events = new List<FastCardEvent>();
        var p = new BlockStreamParser(Checker(), Plan(), () => 1.0, events.Add);
        var stream = "@hook\nНад западным входом — бронзовые Магдебургские врата XII века [1]. Купол впервые позолотили в 1408 году [1].\n" +
                     "@text architecture | Архитектура\nСобор строили в 1045—1050 годах при князе Владимире [1]. Купол покрыли серебром в 1300 году [1].\n" +
                     "@legend | Предания\nПо преданию, в 1570 году на кресте присел голубь и окаменел [2].\n" +
                     "@facts\n- Центральный купол впервые позолотили в 1408 году [1].\n- Собор возвели по повелению князя Владимира Ярославича [1].\n" +
                     "@timeline\n- 1045—1050 | Собор построен по повелению князя Владимира [1]\n- 1570 | Голубь на кресте [2]\n@end";
        foreach (var chunk in Chunks(stream, 7)) p.Feed(chunk);
        p.Complete();

        Assert.Equal(["hook", "architecture", "legends", "facts", "timeline"], p.Blocks.Select(b => b.Key));
        Assert.Equal(2, p.Blocks[0].Paragraphs.Single().Count);
        Assert.Single(p.Blocks[1].Paragraphs.Single());                       // «серебром в 1300 году» вырезано
        Assert.Contains(p.Removed, r => r.Reason.Contains("1300"));
        Assert.Contains(p.Removed, r => r.Block == "facts" && r.Reason.Contains("повтор")); // факт о 1408 уже был в зацепке
        Assert.Equal("1045—1050", p.Blocks[4].Items[0].Date);
        Assert.Equal("Архитектура", p.Blocks[1].Heading);
        Assert.Contains(events, e => e.Type == "entry" && e.BlockKey == "hook");
    }

    [Fact]
    public void Parser_AcceptsMarkerAndTextOnOneLine()
    {
        var p = new BlockStreamParser(Checker(), Plan(), () => 1.0);
        p.Feed("@hook — Купол собора впервые позолотили в 1408 году [1].\n");
        p.Feed("@facts | Любопытные факты — - Западный вход украшают Магдебургские врата XII века [1]. - Голубь, по преданию, окаменел в 1570 году [2].\n@end\n");
        p.Complete();
        Assert.Equal("hook", p.Blocks[0].Key);
        Assert.Single(p.Blocks[0].Paragraphs.Single());
        var facts = p.Blocks.Single(b => b.Kind == FastBlockKind.Facts);
        Assert.Equal(2, facts.Items.Count + p.Removed.Count(r => r.Block == "facts"));
        Assert.Contains(facts.Items, i => i.Text.Contains("Магдебургские"));
    }

    [Fact]
    public void Parser_ProseWithListMarkers_BecomesText_TimelineVerbIsNotName()
    {
        var p = new BlockStreamParser(Checker(), Plan(), () => 1.0);
        p.Feed("@text architecture | Архитектура\n- Собор строили в 1045—1050 годах при князе Владимире [1]. - Купол впервые позолотили в 1408 году [1].\n" +
               "@timeline\n- 1045 | Заложен каменный собор по повелению князя Владимира [1]\n@end\n");
        p.Complete();
        var text = string.Join(" ", p.Blocks[0].Paragraphs.SelectMany(x => x).Select(e => e.Text));
        Assert.DoesNotContain("- ", text);
        Assert.Equal(2, p.Blocks[0].Paragraphs.SelectMany(x => x).Count());
        Assert.Single(p.Blocks.Single(b => b.Kind == FastBlockKind.Timeline).Items); // «Заложен» (его нет в источнике) после «|» — начало фразы, не имя
    }

    [Theory]
    [InlineData("Купол впервые позолочен в 1407 году [1].", "числа нет")]
    [InlineData("Врата отлиты в XIV веке [1].", "века XIV")]
    [InlineData("Собор строил мастер Пётр [1].", "имени нет")]
    [InlineData("Голубь окаменел на кресте в 1570 году [2].", "без оговорки")]
    public void Checker_RejectsUnsupported(string sentence, string reason)
    {
        var r = Checker().Check(sentence);
        Assert.False(r.Ok);
        Assert.Contains(reason, r.Reason);
    }

    [Fact]
    public void Checker_FuzzyNames_Hyphenation_AndRedirect()
    {
        var c = Checker();
        // «Анна» против «Анны», «Царьграда» против «Ца-ряграда» (перенос из PDF)
        var named = c.Check("В храме служили Иоаким и Анна, а иконописцев позвали из Царьграда [3].");
        Assert.True(named.Ok, named.Reason);
        // неверный номер: факт есть во фрагменте 1 — ссылка переадресуется
        var r = c.Check("Центральный купол впервые позолочен в 1408 году [2].");
        Assert.True(r.Ok);
        Assert.Equal(1, r.RedirectedTo);
        Assert.Equal([1], r.Cites);
        // без номера: подходящий фрагмент находится кодом
        var noCite = c.Check("Купол позолотили в 1408 году.");
        Assert.True(noCite.Ok);
        Assert.Equal(1, noCite.RedirectedTo);
    }

    [Fact]
    public void Checker_Strict_CutsVerbatimChains_AndGlued()
    {
        // Вырезается только переписанный кусок целиком (20+ слов источника подряд); точная формулировка короче — допустима,
        // иначе проверка рвёт абзац рассказа посередине.
        var copied = "Софийский собор построен в 1045—1050 годах по повелению новгородского князя Владимира Ярославича. " +
                     "Центральный купол впервые позолочен в 1408 году, главный западный вход украшен бронзовыми Магдебургскими вратами XII века [1].";
        var strict = Checker(strict: true).Check(copied.Replace(". Центральный", ", центральный"));
        Assert.False(strict.Ok);
        Assert.Contains("дословно", strict.Reason);
        Assert.True(Checker(strict: true).Check("Софийский собор построен в 1045—1050 годах по повелению новгородского князя Владимира Ярославича [1].").Ok);
        Assert.True(Checker(strict: true).Check("Главный западный вход украшен бронзовыми Магдебургскими вратами XII века [1].").Ok);
        Assert.True(Checker(strict: true).Check("Западный вход украшают Магдебургские врата из бронзы, XII век [1].").Ok);
        var glued = string.Join(" ", Enumerable.Repeat("собор", 45)) + " [1].";
        Assert.Contains("склейка", Checker().Check(glued).Reason);
    }

    [Fact]
    public void Parser_SectionHeading_FromModel_OrTopicIfPlaceholder()
    {
        var plan = new List<FastPlanBlock>
        {
            new("story", FastBlockKind.Text, "", 220), new("section-architecture", FastBlockKind.Text, "Архитектура", 90),
            new("section-icons", FastBlockKind.Text, "Иконы и фрески", 90),
        };
        var p = new BlockStreamParser(Checker(), plan, () => 1.0);
        p.Feed("@text story\nЦентральный купол впервые позолочен в 1408 году [1].\n" +
               "@text section-architecture | Бронзовые врата западного входа\nГлавный западный вход украшен бронзовыми Магдебургскими вратами XII века [1].\n" +
               "@text section-icons | ЗАГОЛОВОК\nСофийский собор построен в 1045—1050 годах [1].\n@end\n");
        p.Complete();
        Assert.Equal(["story", "section-architecture", "section-icons"], p.Blocks.Select(b => b.Key));
        Assert.Equal("Бронзовые врата западного входа", p.Blocks[1].Heading);
        Assert.Equal("Иконы и фрески", p.Blocks[2].Heading);
    }

    [Fact]
    public void Checker_Bridges_OnlyInStoryAndKids_WithoutFacts()
    {
        SentenceChecker C(string style) => new(new Dictionary<int, string> { [1] = F1, [2] = F2, [3] = F3 }, "Софийский собор", "Великий Новгород", true, style);
        // Связка рассказа без [n]: ни дат, ни имён — пропускается в рассказе и для детей, в сухой подаче вырезается.
        Assert.True(C("kids").Check("Посмотрите наверх!").Ok);
        Assert.True(C("story").Check("Обратите внимание на западный вход.").Ok);
        Assert.False(C("facts").Check("Посмотрите наверх!").Ok);
        // В «связке» дата или имя — это факт без источника: вырезается.
        Assert.False(C("kids").Check("Представьте, это было в 1045 году!").Ok);
        Assert.False(C("story").Check("Здесь бывал Иван Грозный.").Ok);
        // «Связка», которая пересказывает фрагмент (здесь — предание без оговорки), — не связка: проверяется как факт и вырезается.
        Assert.False(C("kids").Check("Голубь на кресте окаменел от ужаса!").Ok);
        // Предел связок на карточку.
        var k = C("kids");
        for (int i = 0; i < SentenceChecker.MaxBridges; i++) Assert.True(k.Check("Посмотрите наверх!").Ok);
        Assert.False(k.Check("Посмотрите наверх!").Ok);
    }

    [Fact]
    public void Profile_StyleShapesPrompt_AndDetailedGetsMoreMaterial()
    {
        var kids = FastProfile.From(new Preferences { WithKids = true });
        var academic = FastProfile.From(new Preferences { NarrativeStyle = NarrativeStyle.Academic, TextLength = TextLength.Detailed });
        Assert.Equal("kids", kids.Style);
        Assert.Equal("academic", academic.Style);
        Assert.True(academic.Dry);
        Assert.Contains("объясни в скобках", BlockPlanner.SystemPrompt(kids));
        Assert.Contains("Разрешены короткие связки", BlockPlanner.SystemPrompt(kids));
        Assert.Contains("точные термины", BlockPlanner.SystemPrompt(academic));
        Assert.DoesNotContain("Разрешены короткие связки", BlockPlanner.SystemPrompt(academic));
        Assert.Equal(8, academic.Fragments(6));
        Assert.Equal(5, FastProfile.From(new Preferences { TextLength = TextLength.Short }).Fragments(6));
        Assert.Contains("Найдите", BlockPlanner.PlanText(BlockPlanner.Plan(kids, true, true), kids));
    }

    [Fact]
    public void Checker_TrimsFlourish()
    {
        var r = Checker().Check("Купол впервые позолотили в 1408 году, подчёркивая величие храма [1].");
        Assert.True(r.Ok);
        Assert.Equal("Купол впервые позолотили в 1408 году.", r.Text.Replace(" .", "."));
        Assert.NotNull(r.TrimmedFrom);
    }

    [Fact]
    public void Planner_FollowsPreferences()
    {
        var dry = FastProfile.From(new Preferences { NarrativeStyle = NarrativeStyle.Facts, TextLength = TextLength.Short, LegendDensity = LegendDensity.None, IncludeTimeline = true });
        var dryPlan = BlockPlanner.Plan(dry, hasLegendFragments: true, summaryReady: true);
        Assert.DoesNotContain(dryPlan, b => b.Kind == FastBlockKind.Legend);
        Assert.DoesNotContain(dryPlan, b => b.Kind == FastBlockKind.Summary);
        Assert.Equal(5, dryPlan.Single(b => b.Kind == FastBlockKind.Facts).Words);
        Assert.Equal("story", dryPlan.First(b => b.Kind == FastBlockKind.Text).Key); // сначала связный рассказ (обзор)
        // без интересов и фокуса — один рассказ, без глав
        Assert.DoesNotContain(dryPlan, b => b.Key.StartsWith("section-"));
        Assert.DoesNotContain(dryPlan, b => b.Kind == FastBlockKind.Items);
        Assert.Contains(dryPlan, b => b.Kind == FastBlockKind.Timeline);

        var live = FastProfile.From(new Preferences { NarrativeStyle = NarrativeStyle.Story, TextLength = TextLength.Detailed, LegendDensity = LegendDensity.High,
                                                       IncludeTimeline = false, Interests = [Interest.Architecture, Interest.Legends] });
        var livePlan = BlockPlanner.Plan(live, hasLegendFragments: true, summaryReady: false);
        Assert.Contains(livePlan, b => b.Kind == FastBlockKind.Legend);
        Assert.Contains(livePlan, b => b.Kind == FastBlockKind.Summary);
        Assert.DoesNotContain(livePlan, b => b.Kind == FastBlockKind.Timeline);
        // «подробно» — длиннее рассказ и глава фокуса с заголовком по содержанию.
        static int Prose(List<FastPlanBlock> pl) => pl.Where(b => b.Kind is FastBlockKind.Text or FastBlockKind.Legend).Sum(b => b.Words);
        Assert.True(Prose(livePlan) >= 3 * Prose(dryPlan));
        Assert.Contains(livePlan, b => b.Key == "section-architecture");
        Assert.Contains("ЗАГОЛОВОК", BlockPlanner.PlanText(livePlan, live));
        // нет преданий во фрагментах — блока нет
        Assert.DoesNotContain(BlockPlanner.Plan(live, hasLegendFragments: false, summaryReady: false), b => b.Kind == FastBlockKind.Legend);
        Assert.DoesNotContain(" — ", BlockPlanner.PlanText(livePlan, live).Split('\n')[0][..6]);
    }

    [Fact]
    public void Focus_FromRequest_OverridesInterests_AndNormalizesAliases()
    {
        var prefs = new Preferences { Interests = [Interest.Architecture, Interest.Legends] };
        Assert.Equal(["architecture", "legends"], FastProfile.From(prefs).Focus);           // нет поля focus — из interests
        Assert.Equal(["icons"], FastProfile.From(prefs, ["iconsFrescoes"]).Focus);           // поле focus главнее
        Assert.Empty(FastProfile.From(prefs, []).Focus);                                     // пусто — без акцента
        Assert.Equal(["history", "architecture", "icons"], FastProfile.From(prefs, []).Interests);
        Assert.Equal(["views", "history"], FastProfile.From(prefs, ["viewsPhoto", "people", "unknown", "history"]).Focus);
        Assert.NotEqual(FastProfile.From(prefs, ["icons"]).Key(), FastProfile.From(prefs, ["architecture"]).Key());
    }

    [Fact]
    public void Focus_IsChapterOfStory_OtherTopicsWovenIn()
    {
        var medium = new Preferences { TextLength = TextLength.Medium, LegendDensity = LegendDensity.Medium };
        var pNone = FastProfile.From(medium, []);
        var none = BlockPlanner.Plan(pNone, true, true);
        var p = FastProfile.From(medium, ["icons"]);
        var icons = BlockPlanner.Plan(p, true, true);
        var two = BlockPlanner.Plan(FastProfile.From(medium, ["icons", "architecture"]), true, true);

        // без фокуса: один длинный рассказ, без глав и указателей; темы вплетены в рассказ
        Assert.DoesNotContain(none, b => b.Key.StartsWith("section-") || b.Kind == FastBlockKind.Items);
        Assert.True(none.Single(b => b.Key == "story").Words >= 350);
        Assert.Contains("вплети люди и события, устройство и архитектура, иконы, фрески и роспись", BlockPlanner.PlanText(none, pNone));

        // фокус на иконах: рассказ → глава об иконах (самый большой блок) → указатель; других тематических разделов нет
        var story = icons.FindIndex(b => b.Key == "story");
        var chapter = icons.FindIndex(b => b.Key == "section-icons");
        Assert.Equal(story + 1, chapter);
        Assert.Equal("items-icons", icons[chapter + 1].Key);
        Assert.True(icons[chapter].Words > icons[story].Words);
        Assert.DoesNotContain(icons, b => b.Key is "section-history" or "section-architecture");
        Assert.True(icons.Single(b => b.Key == "legends").Words < icons[chapter].Words / 3);

        // промпт: рассказ ведёт к главе переходом, глава продолжает рассказ и раскрывает предметы
        var text = BlockPlanner.PlanText(icons, p);
        Assert.Contains("вплети люди и события, устройство и архитектура", text);
        Assert.Contains("фразой-переходом", text);
        Assert.Contains("ГЛАВА В ФОКУСЕ — продолжение рассказа", text);
        Assert.Contains("каждый названный предмет раскрой", text);
        Assert.Contains("@items items-icons | Где найти образы", text);
        Assert.Contains("иконы, фрески и роспись", text.Split('\n')[0]);
        Assert.Contains("фрески иконы", string.Join(" ", BlockPlanner.Queries("Софийский собор", "Великий Новгород", p)));

        // два фокуса: две главы, первая больше; третий фокус вплетается в рассказ
        Assert.True(two.Single(b => b.Key == "section-icons").Words > two.Single(b => b.Key == "section-architecture").Words);
        var three = BlockPlanner.Plan(FastProfile.From(medium, ["icons", "architecture", "history"]), true, true);
        Assert.DoesNotContain(three, b => b.Key == "section-history");

        // фокус на преданиях: глава — блок преданий, большой
        var leg = BlockPlanner.Plan(FastProfile.From(medium, ["legends"]), true, true);
        Assert.True(leg.Single(b => b.Key == "legends").Words >= 200);
    }

    [Fact]
    public void SearchQueries_FromModel_KeepOverviewFirst_AddObjectName_DropJunk()
    {
        var ours = FragmentSelector.OursPattern("Софийский собор");
        var q = SearchQueries.Parse("""
            ```json
            {"queries":["Софийский собор Корсунская икона Богоматери","«Мартирьевская паперть» фрески","икона","Софийский собор Корсунская икона Богоматери история",
                        "Софийский собор Магдебургские врата","Софийский собор голубь на кресте","лишний пятый"]}
            ```
            """, "Софийский собор", "Великий Новгород", ours)!;
        Assert.Equal(SearchQueries.Max, q.Count);
        Assert.Equal("Софийский собор Великий Новгород история", q[0]);
        Assert.Contains("Софийский собор Новгород Мартирьевская паперть фрески", q);       // без названия объекта — дописано
        Assert.DoesNotContain("икона", q);                                                  // одно слово — не запрос
        Assert.Single(q, x => x.Contains("Корсунская"));                                    // повтор отброшен
        Assert.Null(SearchQueries.Parse("не json", "Софийский собор", "Великий Новгород", ours));
        Assert.Contains("иконы, фрески", SearchQueries.User("Софийский собор", "Великий Новгород", FastProfile.From(new Preferences(), ["icons"])));
    }

    [Fact]
    public void Focus_LowCoverage_DropsFocusBlock_AndUncoveredTopic()
    {
        var p = FastProfile.From(new Preferences(), ["icons"]);
        var cov = new Dictionary<string, string> { ["icons"] = "low", ["architecture"] = "low", ["history"] = "high", ["legends"] = "medium" };
        var plan = BlockPlanner.Plan(p, true, true, cov);
        Assert.Contains(plan, b => b.Key == "section-icons");          // тема фокуса остаётся главой
        Assert.DoesNotContain(plan, b => b.Key == "items-icons");      // но короче и без указателя
        Assert.True(plan.Single(b => b.Key == "section-icons").Words < BlockPlanner.Plan(p, true, true).Single(b => b.Key == "section-icons").Words);
    }

    [Fact]
    public void Focus_ItemsBlock_ParsedFromJson_AndMergedIntoSection()
    {
        var p = FastProfile.From(new Preferences(), ["icons"]);
        var plan = BlockPlanner.Plan(p, false, true);
        var fr = new Dictionary<int, string>
        {
            [1] = "Икона Богоматерь Знамение написана в XII веке. В 1170 году икона спасла Новгород от суздальского войска.",
            [2] = "Фрески Мартирьевской паперти относятся к XII веку и сохранились фрагментами.",
        };
        var checker = new SentenceChecker(fr, "Софийский собор", "Великий Новгород", false);
        var parser = new BlockStreamParser(checker, plan, () => 1);
        var json = """
            {"hook":"Икона Знамение написана в XII веке [1].","story":"Фрески Мартирьевской паперти относятся к XII веку [2].",
             "section-icons":{"heading":"Образы собора","text":"Фрески паперти сохранились фрагментами [2]."},
             "items-icons":[{"title":"Богоматерь Знамение","where":"собор","date":"1170","text":"Икона спасла Новгород от суздальского войска [1]."},
                            {"title":"Выдуманная","where":"","date":"1999","text":"Икону подарил император Наполеон [1]."}]}
            """;
        parser.Feed(CardJson.ToMarkup(json, plan));
        parser.Complete();
        var items = parser.Blocks.Single(b => b.Key == "items-icons").Items;
        var it = Assert.Single(items);
        Assert.Equal("Богоматерь Знамение", it.Title);
        Assert.Equal("1170", it.Date);
        Assert.Contains(parser.Removed, r => r.Text.Contains("Наполеон"));

        var card = new FastCardResult { Blocks = parser.Blocks, Focus = ["icons"], Fragments = [new() { N = 1 }, new() { N = 2 }] }.ToObjectCard();
        var section = card.Blocks.Single(b => b.Id == "section-icons");
        Assert.Equal("focus", section.Role);
        Assert.Equal(BlockType.Culture, section.Type);
        Assert.Equal("Богоматерь Знамение", Assert.Single(section.Items!).Title);
        Assert.DoesNotContain(card.Blocks, b => b.Id == "items-icons");
        Assert.Equal("main", card.Blocks.Single(b => b.Id == "story").Role);
        Assert.Equal(["icons"], card.Focus!.Topics);
    }

    [Fact]
    public void Planner_SummaryAndDatingFromWikipedia()
    {
        var (summary, dating) = BlockPlanner.FromWikipedia("Софи́йский собор (Собор Святой Софии Премудрости Божией) — главный православный храм Великого Новгорода. Построен в 1045—1050 годах.\nДалее текст.");
        Assert.StartsWith("Софи́йский собор — главный", summary);
        Assert.Equal("1045–1050", dating);
    }

    [Fact]
    public void Selector_DropsOtherTemple_DuplicateHost_SecondBlog()
    {
        var ours = FragmentSelector.OursPattern("Софийский собор");
        string Long(string s) => string.Join(" ", Enumerable.Repeat(s, 6));
        var pages = new List<FastPage>
        {
            new("https://ru.wikipedia.org/wiki/Софийский_собор", "Софийский собор — Википедия", "wikipedia", 0.8, [Long("Софийский собор в Новгороде построен из камня и плинфы, своды покрыты фресками.")], true),
            new("https://novgorodmuseum.ru/sofia", "Софийский собор", "q", 0.7, [Long("Софийский собор: Магдебургские врата и купол, позолоченный в 1408 году, иконостас.")]),
            new("https://novgorodmuseum.ru/sofia-2", "Софийский собор 2", "q", 0.6, [Long("Софийский собор, иконы Знамение и Тихвинская, роспись Софонова в 1890-е годы.")]),
            new("https://a.livejournal.com/1", "Блог", "q", 0.9, [Long("Софийский собор и прогулка по кремлю, впечатления от голубя на кресте.")]),
            new("https://b.livejournal.com/2", "Блог 2", "q", 0.9, [Long("Софийский собор вечером, звонница и набережная, кафе у стен.")]),
            new("https://other.ru/georgy", "Георгиевский собор", "q", 0.9, [Long("Георгиевский собор Юрьева монастыря и Никольский собор на Ярославовом дворище, Софийский собор.")]),
        };
        var (picked, rejected) = FragmentSelector.Select(pages, ours, ["architecture"], needLegends: false);
        Assert.Contains(picked, p => p.Url.Contains("wikipedia"));
        Assert.Single(picked, p => p.Host == "novgorodmuseum.ru");
        Assert.Single(picked, p => p.Host.EndsWith("livejournal.com"));
        Assert.DoesNotContain(picked, p => p.Url.Contains("georgy"));
        Assert.Equal(Enumerable.Range(1, picked.Count), picked.Select(p => p.N));
        Assert.NotEmpty(rejected);
    }

    [Fact]
    public void PickForExtract_TakesEachQuery_SkipsMirrors()
    {
        var ours = FragmentSelector.OursPattern("Софийский собор");
        var hits = new List<TavilyHit>
        {
            new("https://novgorodmuseum.ru/a", "Софийский собор", "", 0.8, "q0"), new("https://sobory.ru/b", "Софийский собор", "", 0.7, "q0"),
            new("https://dic.academic.ru/c", "Софийский собор", "", 0.95, "q1"), new("https://ru.wikipedia.org/wiki/x", "Софийский собор", "", 0.9, "q1"),
            new("https://nashural.ru/d", "Голубь Софийского собора", "", 0.5, "q2"), new("https://example.com/e", "Отели", "", 0.9, "q2"),
        };
        var top = FastCardService.PickForExtract(hits, ["q0", "q1", "q2"], ours, 3);
        Assert.Equal(3, top.Count);
        Assert.Contains(top, t => t.Url.Contains("nashural"));                  // предания из своего запроса попали
        Assert.DoesNotContain(top, t => t.Url.Contains("academic") || t.Url.Contains("wikipedia"));
    }

    [Fact]
    public async Task Service_EndToEnd_WithStubs_NoNetwork()
    {
        var handler = new StubHandler(req =>
        {
            var u = req.RequestUri!.ToString();
            if (u.Contains("wikipedia.org") && u.Contains("list=search")) return Json(new JsonObject { ["query"] = new JsonObject { ["search"] = new JsonArray(new JsonObject { ["title"] = "Софийский собор (Великий Новгород)" }) } });
            if (u.Contains("wikipedia.org")) return Json(new JsonObject { ["query"] = new JsonObject { ["pages"] = new JsonArray(new JsonObject
                { ["title"] = "Софийский собор (Великий Новгород)", ["fullurl"] = "https://ru.wikipedia.org/wiki/Софийский_собор_(Великий_Новгород)",
                  ["extract"] = "Софийский собор — главный храм Великого Новгорода, построен в 1045—1050 годах.\n" + F1 + "\n" + F1.Replace("Софийский", "Новгородский Софийский") }) } });
            if (u.EndsWith("/search")) return Json(new JsonObject { ["results"] = new JsonArray(
                new JsonObject { ["url"] = "https://nashural.ru/sofia", ["title"] = "Голубь Софийского собора", ["content"] = "Софийский собор, легенда о голубе", ["score"] = 0.7 }) });
            if (u.EndsWith("/extract")) return Json(new JsonObject { ["results"] = new JsonArray(
                new JsonObject { ["url"] = "https://nashural.ru/sofia", ["raw_content"] = "Голубь Софийского собора\n" + F2 + " Софийский собор хранит эту легенду о голубе давно." }) });
            if (u.EndsWith("/api/chat"))
            {
                var nd = string.Join("\n", Chunks("@hook\nКупол собора впервые позолотили в 1408 году [1].\n@legend | Предания\nПо преданию, в 1570 году на кресте присел голубь и окаменел [2].\n@facts\n- Западный вход украшают Магдебургские врата XII века [1].\n@end", 9)
                    .Select(c => new JsonObject { ["message"] = new JsonObject { ["content"] = c }, ["done"] = false }.ToJsonString()))
                    + "\n" + new JsonObject { ["done"] = true, ["eval_count"] = 50, ["prompt_eval_count"] = 900, ["done_reason"] = "stop" }.ToJsonString() + "\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(nd, Encoding.UTF8, "application/x-ndjson") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var svc = new FastCardService(new HttpClient(handler), new GuideOptions(), new FastCardOptions { TavilyApiKey = "test-key", CacheHours = 1 },
            new MemoryCache(new MemoryCacheOptions()), NullLogger<FastCardService>.Instance);
        var obj = new ObjectRef { Id = "demo:sofia", Name = "Софийский собор" };
        var prefs = new Preferences { LegendDensity = LegendDensity.High, Interests = [Interest.Architecture, Interest.Legends], IncludeTimeline = false };
        var events = new List<FastCardEvent>();
        var r = await svc.BuildAsync(obj, prefs, events.Add, CancellationToken.None);

        Assert.Equal("1045–1050", r.Dating);
        Assert.Equal("instant", events[0].Type);
        Assert.Contains(r.Blocks, b => b.Kind == FastBlockKind.Legend);
        Assert.Equal(1, r.LlmCalls);
        var card = r.ToObjectCard();
        Assert.Contains(card.Blocks, b => b.Type == BlockType.Legends);
        Assert.All(card.Blocks.SelectMany(b => b.SourceIds), id => Assert.Contains(card.Sources, s => s.Id == id));
        Assert.DoesNotContain(handler.Requests, u => u.Contains("test-key"));     // ключ только в заголовке

        var again = await svc.BuildAsync(obj, prefs, null, CancellationToken.None);
        Assert.True(again.FromCache);
        Assert.Equal(0, again.LlmCalls);
    }

    [Theory]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"Собор \"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"стоит.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":3,\"total_tokens\":20}}\n\ndata: [DONE]\n", "stop", 7)]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"Собор \"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"сто\"}}]}\n", "aborted", null)]
    public async Task CloudStream_FinishReason_ReasoningTokens_AndAbortedStream(string sse, string done, int? reasoning)
    {
        var h = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") });
        var text = new StringBuilder();
        var s = await new OpenAiStream(new HttpClient(h), "http://cloud.invalid/v1", "test").ChatAsync("m", "low", "sys", "user", 100, 0.3,
            p => text.Append(p), () => 1.0, 30, CancellationToken.None);
        Assert.StartsWith("Собор ", text.ToString());
        Assert.Equal(done, s.DoneReason);
        Assert.Equal(reasoning, s.ReasoningTokens);
    }

    [Fact]
    public void CardJson_SchemaFollowsPlan_AndJsonGoesThroughSameChecks()
    {
        var plan = Plan();
        plan.Insert(2, new("section-history", FastBlockKind.Text, "История", 90));
        var schema = CardJson.Schema(plan);
        Assert.Equal(plan.Select(b => b.Key), schema["properties"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("string", schema["properties"]!["architecture"]!["type"]!.GetValue<string>());           // текст блока — строка, без лимитов
        Assert.Null(schema["properties"]!["architecture"]!["minItems"]);
        Assert.NotNull(schema["properties"]!["section-history"]!["properties"]!["heading"]);
        Assert.NotNull(schema["properties"]!["timeline"]!["items"]!["properties"]!["date"]);

        var json = """
        {"hook":"Купол впервые позолотили в 1408 году [1]. Посмотрите наверх!",
         "architecture":"- Собор строили в 1045—1050 годах при князе Владимире [1].\n\nКупол покрыли серебром в 1300 году [1].",
         "section-history":{"heading":"Князь и собор","text":"Собор возвели по повелению князя Владимира Ярославича [1]."},
         "legends":"По преданию, в 1570 году на кресте присел голубь и окаменел [2].",
         "facts":["Западный вход украшают Магдебургские врата XII века [1]."],
         "timeline":[{"date":"1045—1050","event":"Заложен собор по повелению князя Владимира [1]"}]}
        """;
        var p = new BlockStreamParser(Checker(), plan, () => 1.0);
        p.Feed(CardJson.ToMarkup("```json\n" + json + "\n```", plan));
        p.Complete();
        Assert.Equal(["hook", "architecture", "section-history", "legends", "facts", "timeline"], p.Blocks.Select(b => b.Key));
        Assert.Equal(2, p.Blocks[0].Paragraphs.Single().Count);                                                  // связка «Посмотрите наверх!» осталась
        Assert.Equal("Собор строили в 1045—1050 годах при князе Владимире.", p.Blocks[1].Paragraphs.SelectMany(x => x).Single().Text);
        Assert.Contains(p.Removed, r => r.Reason.Contains("1300"));                                              // проверка та же
        Assert.Equal("Князь и собор", p.Blocks[2].Heading);
        Assert.Equal("1045—1050", p.Blocks[5].Items.Single().Date);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => CardJson.ToMarkup("{\"hook\":", plan));
    }

    [Fact]
    public async Task CloudStream_ErrorInsideStream_IsAbortedWithCode()
    {
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"hook\\\": \"}}]}\n\n[{\n  \"error\": {\n    \"code\": 503,\n    \"status\": \"UNAVAILABLE\"\n  }\n}\n]\n";
        var h = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") });
        var s = await new OpenAiStream(new HttpClient(h), "http://cloud.invalid/v1", "test").ChatAsync("m", "", "s", "u", 10, 0.3, _ => { }, () => 1.0, 30, CancellationToken.None);
        Assert.Equal("aborted", s.DoneReason);
        Assert.Equal("503", s.StreamError);
    }

    [Fact]
    public async Task CloudStream_SendsResponseFormat_OnlyWhenGiven()
    {
        var bodies = new List<string>();
        var h = new StubHandler(r =>
        {
            bodies.Add(r.Content!.ReadAsStringAsync().Result);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"{}\"},\"finish_reason\":\"stop\"}]}\n", Encoding.UTF8, "text/event-stream") };
        });
        var c = new OpenAiStream(new HttpClient(h), "http://cloud.invalid/v1", "test");
        await c.ChatAsync("m", "", "s", "u", 10, 0.3, _ => { }, () => 1.0, 30, CancellationToken.None, CardJson.ResponseFormat(Plan()));
        await c.ChatAsync("m", "", "s", "u", 10, 0.3, _ => { }, () => 1.0, 30, CancellationToken.None);
        Assert.Equal("json_schema", JsonNode.Parse(bodies[0])!["response_format"]!["type"]!.GetValue<string>());
        Assert.Null(JsonNode.Parse(bodies[1])!["response_format"]);
        Assert.Null(JsonNode.Parse(bodies[1])!["reasoning_effort"]);
    }

    static IEnumerable<string> Chunks(string s, int n)
    {
        for (var i = 0; i < s.Length; i += n) yield return s.Substring(i, Math.Min(n, s.Length - i));
    }

    static HttpResponseMessage Json(JsonNode n) => new(HttpStatusCode.OK) { Content = new StringContent(n.ToJsonString(), Encoding.UTF8, "application/json") };

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }
}
