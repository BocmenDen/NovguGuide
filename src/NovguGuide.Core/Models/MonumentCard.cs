using System.Text.Json.Serialization;

namespace NovguGuide.Core.Models;

/// <summary>
/// Карточка объекта — структурированный ответ LLM.
/// Жёстко заданы только служебные поля (название, датировка, источники, уверенность);
/// содержательные разделы модель выбирает сама под конкретный объект (sections).
/// Эта же схема передаётся модели как параметры функции submit_card.
/// </summary>
public sealed class MonumentCard
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>«Зацепка» — 1–2 предложения, ради которых турист дочитает карточку.</summary>
    [JsonPropertyName("hook")] public string Hook { get; set; } = "";

    [JsonPropertyName("short_summary")] public string ShortSummary { get; set; } = "";
    [JsonPropertyName("dating")] public string Dating { get; set; } = "";

    /// <summary>Главный связный рассказ (абзацы через пустую строку) в выбранном стиле и длине.</summary>
    [JsonPropertyName("story")] public string Story { get; set; } = "";

    /// <summary>Короткие врезки, не повторяющие рассказ: модель сама выбирает темы.</summary>
    [JsonPropertyName("sections")] public List<CardSection> Sections { get; set; } = [];

    /// <summary>Что найти глазами прямо сейчас, стоя перед объектом.</summary>
    [JsonPropertyName("look_closer")] public List<string> LookCloser { get; set; } = [];

    /// <summary>Исторические фото: модель выбирает id из списка PastVu и пишет подпись.</summary>
    [JsonPropertyName("eras")] public List<EraPhoto> Eras { get; set; } = [];

    /// <summary>Вопрос-загадка для посетителя.</summary>
    [JsonPropertyName("quiz")] public Quiz? Quiz { get; set; }

    [JsonPropertyName("sources")] public List<SourceLink> Sources { get; set; } = [];

    /// <summary>Насколько модель уверена, что это именно тот объект (0..1).</summary>
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
}

public sealed class CardSection
{
    /// <summary>history | architecture | people | war | legend | detail | today</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "history";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    [JsonIgnore] public bool IsLegend => Kind.Equals("legend", StringComparison.OrdinalIgnoreCase);
}

public sealed class EraPhoto
{
    /// <summary>Номер снимка PastVu (cid) — модель берёт его только из переданного списка.</summary>
    [JsonPropertyName("photo_id")] public long PhotoId { get; set; }
    [JsonPropertyName("caption")] public string Caption { get; set; } = "";

    // Заполняет код по данным PastVu (модели URL не доверяем).
    [JsonPropertyName("year")] public string? Year { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; set; }
    [JsonPropertyName("page_url")] public string? PageUrl { get; set; }
}

public sealed class Quiz
{
    [JsonPropertyName("question")] public string Question { get; set; } = "";
    [JsonPropertyName("answer")] public string Answer { get; set; } = "";
}

public sealed class SourceLink
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

public sealed record GeoPoint(double Latitude, double Longitude)
{
    /// <summary>Расстояние по формуле гаверсинуса, км.</summary>
    public double DistanceKm(GeoPoint other)
    {
        const double R = 6371;
        double dLat = ToRad(other.Latitude - Latitude), dLon = ToRad(other.Longitude - Longitude);
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(ToRad(Latitude)) * Math.Cos(ToRad(other.Latitude)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(a));
    }

    private static double ToRad(double d) => d * Math.PI / 180;
    public override string ToString() => FormattableString.Invariant($"{Latitude:F5}, {Longitude:F5}");
}
