using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Services;

/// <summary>Сценарии research / timeline / timeline/image поверх подтверждённого ObjectRef.</summary>
public sealed class ObjectService(InputValidator validator, ResearchService research, TimelineService timelines)
{
    public async Task<ObjectResearch> ResearchAsync(ResearchRequest req, CancellationToken ct)
    {
        var prefs = InputValidator.Prefs(req.Preferences);
        var obj = (await validator.ResolveAsync(req.Object, ct)).Object.Plain();
        return await research.CollectAsync(obj, prefs.Language, ct);
    }

    public async Task<Timeline> TimelineAsync(TimelineRequest req, CancellationToken ct)
    {
        var prefs = InputValidator.Prefs(req.Preferences);
        var obj = (await validator.ResolveAsync(req.Object, ct)).Object.Plain();
        var res = req.Research is not null ? ResearchService.ValidateClient(req.Research, obj) : await research.CollectAsync(obj, prefs.Language, ct);
        var timeline = await timelines.BuildAsync(obj, res, prefs, ct);
        if (req.Research is not null) timeline.Warnings.Insert(0, ResearchService.ClientResearchWarning);
        return timeline;
    }

    /// <summary>
    /// Изображение для события. Событие должно присутствовать в research (переданном или собранном сервером):
    /// описание для реконструкции берётся из research, а не из произвольного текста клиента.
    /// </summary>
    public async Task<ImageAsset> TimelineImageAsync(TimelineImageRequest req, CancellationToken ct)
    {
        var prefs = InputValidator.Prefs(req.Preferences);
        if (req.Event is null || string.IsNullOrWhiteSpace(req.Event.Id))
            throw new GuideValidationException("Нужно событие хронологии (event.id).", new Dictionary<string, string[]> { ["event.id"] = ["Обязательное поле."] });
        var obj = (await validator.ResolveAsync(req.Object, ct)).Object.Plain();
        var res = req.Research is not null ? ResearchService.ValidateClient(req.Research, obj) : await research.CollectAsync(obj, prefs.Language, ct);
        var ev = res.Events.FirstOrDefault(e => e.Id == req.Event.Id)
                 ?? throw new GuideValidationException("Событие не найдено в материалах объекта.", status: 422, code: "unknown_event");
        // По умолчанию только архив; реконструкция — при явном mode = archivalOrReconstruction.
        var mode = req.Mode ?? (req.Preferences is not null ? prefs.TimelineImageMode : TimelineImageMode.ArchivalOnly);
        var image = await timelines.ImageForEventAsync(obj, ev, res, mode, ct);
        if (req.Research is not null) image.Warnings.Add(ResearchService.ClientResearchWarning);
        return image;
    }
}
