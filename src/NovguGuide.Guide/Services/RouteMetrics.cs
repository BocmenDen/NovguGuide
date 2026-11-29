using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Services;

/// <summary>Одно место маршрута: дорога к остановке (первое место) или пеший переход внутри остановки.</summary>
public sealed record PointMetric(bool IsLeg, int Minutes, int Meters);

/// <summary>
/// Итоги маршрута как сумма видимых слагаемых: дорога к остановкам, переходы внутри остановок, нога назад к старту, осмотр.
/// Каждое слагаемое округляется один раз; итог — сумма округлённых, поэтому в интерфейсе цифры сходятся без «невидимых» минут.
/// </summary>
public sealed record RouteTotals(IReadOnlyList<PointMetric> Points, int ReturnMinutes, int ReturnMeters, int TravelMinutes, int VisitMinutes, int TotalMeters)
{
    public int TotalMinutes => TravelMinutes + VisitMinutes;
}

public static class RouteMetrics
{
    /// <summary>Минуты из секунд: не меньше 1, если путь есть.</summary>
    public static int Minutes(double? seconds) => seconds is double s ? (int)Math.Max(s > 0 ? 1 : 0, Math.Round(s / 60)) : 0;

    public static int Meters(double? meters) => meters is double m ? (int)Math.Round(m) : 0;

    /// <summary>null — по какому-то месту нет ног (геосервис не ответил): итогов нет.</summary>
    public static RouteTotals? Compute(Route r)
    {
        if (r.Points.Count == 0 || r.Points.Any(p => p.DurationFromPreviousSeconds is null)) return null;
        var points = new List<PointMetric>(r.Points.Count);
        for (int i = 0; i < r.Points.Count; i++)
        {
            var p = r.Points[i];
            bool leg = i == 0 || p.Stop <= 0 || p.Stop != r.Points[i - 1].Stop;
            points.Add(new PointMetric(leg, Minutes(p.DurationFromPreviousSeconds), Meters(p.DistanceFromPreviousMeters)));
        }
        int back = Minutes(r.ReturnSeconds), backMeters = Meters(r.ReturnMeters);
        return new RouteTotals(points, back, backMeters,
            points.Sum(p => p.Minutes) + back, r.Points.Sum(p => p.VisitMinutes), points.Sum(p => p.Meters) + backMeters);
    }
}
