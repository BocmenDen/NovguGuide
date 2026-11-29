namespace NovguGuide.Core.Models;

/// <summary>Стиль рассказа — выбирает пользователь перед генерацией. Каждый стиль — кусок промпта.</summary>
public sealed record StoryStyle(string Id, string Title, string Prompt)
{
    public static readonly IReadOnlyList<StoryStyle> All =
    [
        new("guide", "Экскурсовод",
            "Живой экскурсовод ведёт группу: говорит «посмотрите», «представьте», связывает прошлое с тем, что человек видит сейчас."),
        new("story", "История",
            "Художественный очерк: сюжет вокруг людей и событий — завязка, напряжение, поворот, развязка. Никакой выдумки: драматургия только из реальных фактов."),
        new("kids", "Для детей",
            "Для детей 8–12 лет: простые слова, яркие сравнения («высотой с пятиэтажный дом»), вопросы к ребёнку, никаких сложных терминов без объяснения."),
        new("chronicle", "Летописец",
            "Стилизация под древнерусскую летопись («В лето 6554…», «и бысть…»), но факты точные и современные; каждый абзац завершай одной фразой простым языком."),
        new("brief", "Кратко",
            "Сжатая справка без украшений: только главное, по одному факту в предложении."),
    ];

    public static StoryStyle Get(string? id) => All.FirstOrDefault(s => s.Id == id) ?? All[0];
}

/// <summary>Подробность рассказа: примерная длина основного текста.</summary>
public sealed record StoryDetail(string Id, string Title, int Words, int Sections)
{
    public static readonly IReadOnlyList<StoryDetail> All =
    [
        new("short", "1 минута", 120, 1),
        new("medium", "3 минуты", 350, 3),
        new("long", "7 минут", 700, 5),
    ];

    public static StoryDetail Get(string? id) => All.FirstOrDefault(d => d.Id == id) ?? All[1];
}

public sealed record StoryOptions(StoryStyle Style, StoryDetail Detail)
{
    public static StoryOptions Default => new(StoryStyle.All[0], StoryDetail.All[1]);
}
