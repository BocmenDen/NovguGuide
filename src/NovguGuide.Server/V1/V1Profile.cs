using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services.Story;

namespace NovguGuide.Server.V1;

/// <summary>Профиль v1 после проверки и значений по умолчанию (§3).</summary>
public sealed record Profile(IReadOnlyList<Interest> Interests, string Style, string Depth, bool WithChild, Transport Transport, int TimeBudgetMinutes, string Language)
{
    public static readonly string[] InterestKeys = ["architecture", "historyPeople", "legends", "iconsFrescoes", "viewsPhoto", "museums"];
    public static readonly string[] Styles = ["basic", "guide", "kids", "art", "chronicle"];
    public static readonly string[] Depths = ["short", "medium", "detailed"];
    public static readonly string[] Transports = ["walk", "car"];
    public static readonly string[] Languages = ["ru", "en"];

    /// <summary>Проверка: неизвестные значения — 400 с полем, а не тихая подмена.</summary>
    public static Profile From(ProfileV1? p)
    {
        p ??= new();
        if (p.Language is "en" or "ru") V1Lang.Set(p.Language);   // ошибки ниже — уже на языке профиля
        var errors = new Dictionary<string, string[]>();
        var interests = new List<Interest>();
        foreach (var i in p.Interests ?? [])
        {
            var idx = Array.FindIndex(InterestKeys, k => k.Equals(i, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) errors["profile.interests"] = [$"Допустимо: {string.Join(", ", InterestKeys)}."];
            else if (!interests.Contains((Interest)idx)) interests.Add((Interest)idx);
        }
        if (interests.Count > 2) errors["profile.interests"] = ["Не больше двух интересов."];
        string Pick(string? v, string[] allowed, string def, string field)
        {
            if (v is null) return def;
            var hit = allowed.FirstOrDefault(a => a.Equals(v, StringComparison.OrdinalIgnoreCase));
            if (hit is null) errors[$"profile.{field}"] = [$"Допустимо: {string.Join(", ", allowed)}."];
            return hit ?? def;
        }
        var style = Pick(p.Style, Styles, "guide", "style");
        var depth = Pick(p.Depth, Depths, "medium", "depth");
        var transport = Pick(p.Transport, Transports, "walk", "transport");
        var language = Pick(p.Language, Languages, "ru", "language");
        var budget = p.TimeBudgetMinutes ?? 60;
        if (budget is < 15 or > 600) errors["profile.timeBudgetMinutes"] = ["От 15 до 600 минут."];
        if (errors.Count > 0) throw new GuideValidationException("Профиль заполнен неверно.", errors);
        return new(interests, style, depth, p.WithChild ?? false, Enum.Parse<Transport>(transport, true), budget, language);
    }

    /// <summary>
    /// Ключи тем рассказа (StoryBlocks): у каждого интереса API главная тема и вторая; сначала главные темы всех интересов,
    /// потом вторые (блоки берут первые две темы), не больше трёх.
    /// </summary>
    public static (string Main, string Second) StoryTopics(Interest i) => i switch
    {
        Interest.Architecture => ("architecture", "architecture_details"),
        Interest.HistoryPeople => ("creation", "people"),
        Interest.Legends => ("legends", "curiosities"),
        Interest.IconsFrescoes => ("icons", "frescoes"),
        Interest.Museums => ("museum", "creation"),
        _ => ("city", "curiosities"),
    };

    /// <summary>Подпись интереса как в /profile/schema (ru/en).</summary>
    public static string InterestLabel(Interest i, string language) => V1Endpoints.Label(InterestKeys[(int)i], language);

    /// <summary>
    /// «Почему вам» блока → подпись интереса посетителя. Пайплайн пишет «вы выбрали интерес «иконы»» (внутренняя тема);
    /// тема ищется среди тем интересов профиля. Причины не по интересу (подача, «уже бывали») — null.
    /// </summary>
    public string? ForYou(string? forWhom)
    {
        if (string.IsNullOrWhiteSpace(forWhom)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(forWhom, "интерес «([^»]+)»");
        string? topic = m.Success ? StoryBlocks.InterestName.FirstOrDefault(kv => kv.Value == m.Groups[1].Value).Key ?? m.Groups[1].Value : null;
        if (topic is null && forWhom.Contains("предания") && Interests.Contains(Interest.Legends)) topic = "legends";
        if (topic is null) return null;
        foreach (var i in Interests)
        {
            var (main, second) = StoryTopics(i);
            if (main == topic || second == topic) return InterestLabel(i, Language);
        }
        return NovguGuide.Guide.Services.PlaceInterest.FromKey(topic) is { } any ? InterestLabel(any, Language) : null;
    }

    public StoryProfile ToStory(IEnumerable<string>? seenFactIds) => new()
    {
        Interests = Interests.Select(i => StoryTopics(i).Main).Concat(Interests.Select(i => StoryTopics(i).Second)).Distinct().Take(3).ToList(),
        // пайплайн знает ребёнка только через стиль kids («Найди сам», простые слова)
        Style = WithChild ? "kids" : Style,
        Depth = Depth,
        WithChild = WithChild,
        Legends = Interests.Contains(Interest.Legends) ? "more" : "some",
        Language = Language,
        SeenFactIds = seenFactIds?.ToList() ?? [],
    };

    public Preferences ToPreferences() => new()
    {
        Language = Language,
        Interests = [.. Interests],
        Transport = Transport,
        TimeBudgetMinutes = TimeBudgetMinutes,
        WithKids = WithChild,   // с ребёнком: осмотр музея короче, плечо пешком ≤ 15 мин
    };
}
