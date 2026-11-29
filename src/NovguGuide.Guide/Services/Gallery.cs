using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Services;

/// <summary>
/// §4.4 плана: галерея старых снимков (PastVu) в карточке. Описание — кодом и только из данных снимка и источников:
/// подпись и годы снимка, событие хронологии с тем же периодом, место съёмки для сравнения «тогда/сейчас».
/// Ничего не придумывает и не вызывает LLM.
/// </summary>
public static class Gallery
{
    public const int MaxPhotos = 8;

    public static List<ImageAsset>? Build(ObjectRef obj, IEnumerable<ImageAsset> images, IEnumerable<TimelineEvent> events, int limit = MaxPhotos)
    {
        var dated = events.Where(e => e.YearFrom is not null || e.YearTo is not null).ToList();
        var list = images
            .Where(i => i.Status == ImageStatus.Available && i.Url is not null && i.Kind is ImageKind.Archival or ImageKind.Mock)
            .OrderBy(i => i.YearFrom ?? i.YearTo ?? int.MaxValue)
            .Take(limit)
            .Select(i => Describe(obj, i, dated))
            .ToList();
        return list.Count == 0 ? null : list;
    }

    static ImageAsset Describe(ObjectRef obj, ImageAsset i, List<TimelineEvent> events)
    {
        var ev = MatchEvent(i, events);
        var copy = new ImageAsset
        {
            Status = i.Status, Kind = i.Kind, Url = i.Url, Caption = i.Caption, SourceIds = [.. i.SourceIds], Attribution = i.Attribution,
            License = i.License, YearFrom = i.YearFrom, YearTo = i.YearTo, PageUrl = i.PageUrl, Warnings = [.. i.Warnings],
            ShotFrom = i.ShotFrom, ShotDirection = i.ShotDirection,
            EventId = ev?.Id, EventTitle = ev is null ? null : $"{ev.DateLabel}: {ev.Title}",
            StandHint = StandHint(obj, i),
        };
        var parts = new List<string> { Years(i) is { } y ? $"Снимок {y}." : "Снимок без точной даты." };
        if (ev is not null) parts.Add($"Тот же период, что и событие «{ev.Title}» ({ev.DateLabel}).");
        if (copy.StandHint is not null) parts.Add(copy.StandHint);
        copy.Description = string.Join(" ", parts);
        return copy;
    }

    /// <summary>Событие хронологии, чей период пересекается с датировкой снимка (± допуск), ближайшее по году.</summary>
    public static TimelineEvent? MatchEvent(ImageAsset i, IEnumerable<TimelineEvent> events)
    {
        if ((i.YearFrom ?? i.YearTo) is not int y1) return null;
        int y2 = i.YearTo ?? y1, tol = TimelineService.YearTolerance;
        return events
            .Where(e => (e.YearFrom ?? e.YearTo) is not null)
            .Where(e => (e.YearFrom ?? e.YearTo)!.Value - tol <= y2 && (e.YearTo ?? e.YearFrom)!.Value + tol >= y1)
            .OrderBy(e => Math.Abs((e.YearFrom ?? e.YearTo)!.Value - y1))
            .FirstOrDefault();
    }

    static string? Years(ImageAsset i) => (i.YearFrom, i.YearTo) switch
    {
        (int a, int b) when a != b => $"{a}–{b} гг.",
        (int a, _) => $"{a} г.",
        (null, int b) => $"{b} г.",
        _ => null,
    };

    /// <summary>Где встать, чтобы сравнить «тогда/сейчас»: по точке и направлению съёмки из архива.</summary>
    public static string? StandHint(ObjectRef obj, ImageAsset i)
    {
        if (i.ShotFrom is null || obj.Location is null) return null;
        double d = Geo.DistanceMeters(obj.Location, i.ShotFrom);
        if (d > 2000) return null; // точка съёмки явно не у объекта (ошибка привязки) — не ведём туда
        var look = i.ShotDirection is { } dir && Look.TryGetValue(dir, out var l) ? $", камера смотрит на {l}" : "";
        if (d < 25) return $"Тогда/сейчас: снято почти от самого объекта{look}.";
        var side = Side(RoutePlanner.Bearing(obj.Location, i.ShotFrom));
        return $"Тогда/сейчас: встаньте примерно в {Math.Round(d / 10) * 10:F0} м {side} от объекта{look}.";
    }

    static readonly Dictionary<string, string> Look = new(StringComparer.OrdinalIgnoreCase)
    {
        ["n"] = "север", ["ne"] = "северо-восток", ["e"] = "восток", ["se"] = "юго-восток",
        ["s"] = "юг", ["sw"] = "юго-запад", ["w"] = "запад", ["nw"] = "северо-запад",
    };

    static string Side(double bearing)
    {
        string[] sides = ["к северу", "к северо-востоку", "к востоку", "к юго-востоку", "к югу", "к юго-западу", "к западу", "к северо-западу"];
        return sides[(int)Math.Round(((bearing % 360) + 360) % 360 / 45) % 8];
    }
}
