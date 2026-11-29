namespace NovguGuide.Core.Models;

/// <summary>Сосед текущего объекта: куда можно пройти дальше.</summary>
public sealed record NearbyStop(Landmark Landmark, int Steps, string Direction)
{
    /// <summary>«≈ 80 шагов на восток».</summary>
    public string DistanceText => $"≈ {Steps} шагов {Direction}";
}

/// <summary>Откуда пришёл пользователь — чтобы новый рассказ продолжал прогулку, а не начинался с нуля.</summary>
public sealed record PreviousStop(string Name, string Summary, int Steps, string Direction);

/// <summary>
/// Расстояния и направления считает код, а не модель: модели плохо считают метры и стороны света.
/// Расстояние — по прямой, поэтому в тексте всегда «≈».
/// </summary>
public static class Nearby
{
    public const double MetersPerStep = 0.75;

    /// <summary>Ближайшие объекты справочника (без «контейнеров» вроде кремля).</summary>
    public static List<NearbyStop> Find(Landmark from, int count = 3, double maxKm = 1.5) =>
        Landmarks.All
            .Where(l => l != from && l.Weight >= 1)
            .Select(l => (l, km: from.Location.DistanceKm(l.Location)))
            .Where(x => x.km <= maxKm)
            .OrderBy(x => x.km)
            .Take(count)
            .Select(x => new NearbyStop(x.l, RoundSteps(x.km * 1000 / MetersPerStep), Direction(from.Location, x.l.Location)))
            .ToList();

    /// <summary>Объект справочника по названию карточки (для «последней карточки» без распознавания).</summary>
    public static Landmark? ByName(string? name) =>
        name is null ? null : Landmarks.All.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

    private static int RoundSteps(double steps) => steps < 100 ? (int)Math.Round(steps / 10) * 10 : (int)Math.Round(steps / 50) * 50;

    /// <summary>Сторона света по начальному азимуту.</summary>
    public static string Direction(GeoPoint a, GeoPoint b)
    {
        double φ1 = ToRad(a.Latitude), φ2 = ToRad(b.Latitude), Δλ = ToRad(b.Longitude - a.Longitude);
        double y = Math.Sin(Δλ) * Math.Cos(φ2);
        double x = Math.Cos(φ1) * Math.Sin(φ2) - Math.Sin(φ1) * Math.Cos(φ2) * Math.Cos(Δλ);
        double deg = (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
        string[] names = ["на север", "на северо-восток", "на восток", "на юго-восток", "на юг", "на юго-запад", "на запад", "на северо-запад"];
        return names[(int)Math.Round(deg / 45) % 8];
    }

    private static double ToRad(double d) => d * Math.PI / 180;
}
