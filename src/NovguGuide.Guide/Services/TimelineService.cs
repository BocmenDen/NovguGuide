using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Хронология: роль TimelineCurator выбирает подтверждённые события (только по ID из research), код сортирует их и
/// прикладывает уже найденные архивные изображения по совпадению периода. Генерация изображений — отдельным вызовом.
/// </summary>
public sealed class TimelineService(
    GuideLlm llm,
    IEnumerable<IHistoricalImageProvider> imageProviders,
    IReconstructionProvider? reconstruction)
{
    /// <summary>Допуск при сопоставлении года снимка и события, лет.</summary>
    public const int YearTolerance = 5;

    public async Task<Timeline> BuildAsync(ObjectRef obj, ObjectResearch research, Preferences prefs, CancellationToken ct)
    {
        var timeline = new Timeline();
        if (research.Events.Count == 0)
        {
            timeline.Warnings.Add("В материалах нет датированных событий — хронология пуста.");
            return timeline;
        }

        var payload = new JsonObject
        {
            ["object"] = new JsonObject { ["id"] = obj.Id, ["name"] = obj.Name },
            ["maxEvents"] = prefs.TimelineMaxEvents,
            ["allowReconstruction"] = prefs.TimelineImageMode == TimelineImageMode.ArchivalOrReconstruction,
            ["dateDensity"] = prefs.DateDensity.ToString().ToLowerInvariant(),
            ["events"] = new JsonArray(research.Events.Select(e => (JsonNode)new JsonObject
            {
                ["eventId"] = e.Id, ["dateLabel"] = e.DateLabel, ["yearFrom"] = e.YearFrom, ["yearTo"] = e.YearTo,
                ["title"] = e.Title, ["description"] = e.Description,
            }).ToArray()),
        };
        var byId = research.Events.ToDictionary(e => e.Id);
        List<TimelineEvent> chosen;
        try
        {
            var r = await llm.RunAsync(Prompts.Task(LlmRole.TimelineCurator, "submit_timeline", RoleSchemas.TimelineCurator(), payload), ct);
            var ids = r["events"]!.AsArray().Select(e => e!["eventId"]!.GetValue<string>()).ToList();
            var unknown = ids.Count(id => !byId.ContainsKey(id));
            if (unknown > 0) timeline.Warnings.Add($"Модель вернула неизвестные события ({unknown}) — отброшены.");
            chosen = ids.Where(byId.ContainsKey).Distinct().Select(id => Clone(byId[id])).ToList();
        }
        catch (ProviderException ex)
        {
            timeline.Warnings.Add("Отбор событий моделью недоступен, показаны первые по времени: " + ex.Message);
            chosen = [];
        }
        if (chosen.Count == 0) chosen = research.Events.Select(Clone).ToList();
        chosen = ResearchService.SortEvents(chosen).Take(prefs.TimelineMaxEvents).ToList();

        if (prefs.TimelineImageMode != TimelineImageMode.None)
        {
            var images = research.Images.Count > 0 ? research.Images : await FindImagesAsync(obj, timeline.Warnings, ct);
            // Один снимок — одному (ближайшему по времени) событию: не выдаём его за облик другого периода.
            var used = new HashSet<ImageAsset>();
            foreach (var e in chosen)
            {
                e.Image = MatchArchival(e, images.Where(i => !used.Contains(i)));
                if (e.Image is not null) used.Add(e.Image);
            }
            if (images.Count == 0) timeline.Warnings.Add("Архивных изображений объекта не найдено.");
        }
        if (prefs.TimelineImageMode == TimelineImageMode.ArchivalOrReconstruction && reconstruction is not null)
            timeline.Warnings.Add("Реконструкции не строятся автоматически: запросите POST /api/v1/objects/timeline/image для события.");
        timeline.Events = chosen;
        return timeline;
    }

    public async Task<List<ImageAsset>> FindImagesAsync(ObjectRef obj, List<string> warnings, CancellationToken ct)
    {
        foreach (var p in imageProviders)
        {
            try
            {
                var list = await p.FindAsync(obj, null, null, 20, ct);
                if (list.Count > 0) return list.ToList();
            }
            catch (ProviderException ex) { warnings.Add($"Архив изображений {p.Name} недоступен: {ex.Message}"); }
        }
        return [];
    }

    /// <summary>Архивный снимок, чей период пересекается с периодом события (± допуск). Без дат события — не подбираем.</summary>
    public static ImageAsset? MatchArchival(TimelineEvent e, IEnumerable<ImageAsset> images)
    {
        if (e.YearFrom is null && e.YearTo is null) return null;
        int from = (e.YearFrom ?? e.YearTo)!.Value - YearTolerance, to = (e.YearTo ?? e.YearFrom)!.Value + YearTolerance;
        return images
            .Where(i => i.Status == ImageStatus.Available && i.Kind is ImageKind.Archival or ImageKind.Mock && (i.YearFrom ?? i.YearTo) is not null)
            .Where(i => (i.YearFrom ?? i.YearTo) <= to && (i.YearTo ?? i.YearFrom) >= from)
            .OrderBy(i => Math.Abs((i.YearFrom ?? i.YearTo)!.Value - (e.YearFrom ?? e.YearTo)!.Value))
            .FirstOrDefault();
    }

    static TimelineEvent Clone(TimelineEvent e) => new()
    {
        Id = e.Id, DateLabel = e.DateLabel, YearFrom = e.YearFrom, YearTo = e.YearTo, Title = e.Title, Description = e.Description,
        SourceIds = [.. e.SourceIds],
    };

    /// <summary>Изображение для события: архив по периоду → (если разрешено) гипотетическая реконструкция → unavailable.</summary>
    public async Task<ImageAsset> ImageForEventAsync(ObjectRef obj, TimelineEvent ev, ObjectResearch research, TimelineImageMode mode, CancellationToken ct)
    {
        if (mode == TimelineImageMode.None) return ImageAsset.Unavailable("Изображения отключены (timelineImageMode = none).");
        var warnings = new List<string>();
        var archival = research.Images.Count > 0 ? research.Images : [];
        if (MatchArchival(ev, archival) is { } fromResearch) return fromResearch;

        if (ev.YearFrom is not null || ev.YearTo is not null)
        {
            foreach (var p in imageProviders)
            {
                try
                {
                    var list = await p.FindAsync(obj, (ev.YearFrom ?? ev.YearTo) - YearTolerance, (ev.YearTo ?? ev.YearFrom) + YearTolerance, 10, ct);
                    if (MatchArchival(ev, list) is { } img) return img;
                }
                catch (ProviderException ex) { warnings.Add($"Архив {p.Name} недоступен: {ex.Message}"); }
            }
        }
        else warnings.Add("У события нет года — архивный снимок по периоду не подбирается.");

        if (mode == TimelineImageMode.ArchivalOrReconstruction)
        {
            if (reconstruction is null) warnings.Add("Генератор реконструкций не подключён.");
            else if (ev.Description.Length < 20) warnings.Add("Описания события недостаточно для реконструкции.");
            else
            {
                var img = await reconstruction.GenerateAsync(obj, ev, $"{obj.Name}, {ev.DateLabel}: {ev.Description}", ct);
                // Реконструкция никогда не выдаётся за архив.
                img.Kind = ImageKind.Reconstruction;
                if (!img.Warnings.Any(w => w.Contains("Гипотетическая", StringComparison.OrdinalIgnoreCase)))
                    img.Warnings.Insert(0, "Гипотетическая реконструкция — не архивное изображение.");
                img.Warnings.AddRange(warnings);
                return img;
            }
        }
        var none = ImageAsset.Unavailable("Архивное изображение для этого периода не найдено.");
        none.Warnings.AddRange(warnings);
        return none;
    }
}
