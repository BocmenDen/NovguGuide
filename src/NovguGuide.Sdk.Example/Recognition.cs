using NovguGuide.Sdk.Yandex;

namespace NovguGuide.Sdk.Example;

/// <summary>Объект справочника: название, координаты, псевдонимы для поиска в заголовках выдачи.</summary>
public sealed record Landmark(string Name, double Lat, double Lon, string[] Aliases, double Weight = 1.0);

/// <summary>
/// Распознавание: поиск по изображению (Яндекс) → совпадения псевдонимов из справочника в заголовках страниц
/// → отсев объектов дальше 3 км от GPS. LLM здесь не нужна.
/// </summary>
public static class Recognition
{
    public static readonly Landmark[] Landmarks =
    [
        new("Софийский собор", 58.5222, 31.2760, ["софийский собор", "собор святой софии", "софии новгородской", "sophia cathedral", "saint sophia"]),
        new("Памятник «Тысячелетие России»", 58.5212, 31.2752, ["тысячелетие россии", "тысячелетию россии", "millennium of russia"]),
        new("Звонница Софийского собора", 58.5218, 31.2766, ["звонница"]),
        new("Грановитая (Владычная) палата", 58.5225, 31.2765, ["грановитая палата", "владычная палата"]),
        new("Часозвоня", 58.5227, 31.2772, ["часозвоня"]),
        new("Никольский собор на Ярославовом дворище", 58.5187, 31.2848, ["никольский собор", "николо-дворищенский"]),
        new("Церковь Спаса Преображения на Ильине улице", 58.5176, 31.2911, ["спаса преображения на ильине", "спас на ильине"]),
        new("Церковь Спаса на Нередице", 58.4972, 31.3285, ["нередиц"]),
        new("Свято-Юрьев монастырь", 58.4866, 31.2853, ["юрьев монастырь", "юрьева монастыря", "георгиевский собор"]),
        new("Новгородский кремль (Детинец)", 58.5215, 31.2757, ["новгородский кремль", "детинец"], Weight: 0.4),
    ];

    /// <summary>Лучший кандидат по выдаче поиска по изображению или null.</summary>
    public static (Landmark Landmark, double Score)? Best(IReadOnlyList<ImageSearchHit> hits, double? lat, double? lon)
    {
        (Landmark, double)? best = null;
        foreach (var lm in Landmarks)
        {
            double score = 0;
            for (int i = 0; i < hits.Count; i++)
            {
                var title = (hits[i].PageTitle ?? "").ToLowerInvariant();
                var passage = (hits[i].Passage ?? "").ToLowerInvariant();
                double rank = 1.0 / (1 + i * 0.1); // верх выдачи весомее
                if (lm.Aliases.Any(title.Contains)) score += 2 * rank;
                else if (lm.Aliases.Any(passage.Contains)) score += rank;
            }
            score *= lm.Weight;
            if (score <= 0) continue;
            if (lat is not null && lon is not null && DistanceKm(lat.Value, lon.Value, lm.Lat, lm.Lon) > 3) continue;
            if (best is null || score > best.Value.Item2) best = (lm, score);
        }
        return best;
    }

    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        static double R(double d) => d * Math.PI / 180;
        double a = Math.Pow(Math.Sin(R(lat2 - lat1) / 2), 2) + Math.Cos(R(lat1)) * Math.Cos(R(lat2)) * Math.Pow(Math.Sin(R(lon2 - lon1) / 2), 2);
        return 2 * 6371 * Math.Asin(Math.Sqrt(a));
    }
}
