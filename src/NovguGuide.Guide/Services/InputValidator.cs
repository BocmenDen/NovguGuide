using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>Общие проверки входа и разрешение объектов клиента через каталог (ID и координатам клиента не доверяем).</summary>
public sealed class InputValidator(IObjectCatalog catalog)
{
    public static Preferences Prefs(Preferences? p)
    {
        var prefs = p ?? new Preferences();
        var errors = PreferenceRules.Validate(prefs);
        if (errors.Count > 0) throw new GuideValidationException("Некорректный профиль предпочтений.", errors);
        return PreferenceDerivation.Derive(prefs);
    }

    public static void Location(GeoPoint? p, string field, bool required)
    {
        if (p is null)
        {
            if (required) throw new GuideValidationException("Нужны координаты.", new Dictionary<string, string[]> { [field] = ["Обязательное поле."] });
            return;
        }
        if (!Geo.IsValid(p))
            throw new GuideValidationException("Координаты вне допустимого диапазона.",
                new Dictionary<string, string[]> { [field] = ["latitude −90..90, longitude −180..180."] });
    }

    /// <summary>История: не обрезаем молча — превышение лимитов даёт 422.</summary>
    public static History History(History? h)
    {
        var history = h ?? new History();
        history.ViewedObjects ??= [];
        history.PreviousRoutes ??= [];
        var errors = new Dictionary<string, string[]>();
        if (history.ViewedObjects.Count > InputLimits.MaxViewedObjects)
            errors["history.viewedObjects"] = [$"Не больше {InputLimits.MaxViewedObjects} записей."];
        if (history.PreviousRoutes.Count > InputLimits.MaxPreviousRoutes)
            errors["history.previousRoutes"] = [$"Не больше {InputLimits.MaxPreviousRoutes} маршрутов."];
        if (history.PreviousRoutes.Any(r => (r.PointIds?.Count ?? 0) > InputLimits.MaxPointsPerRoute))
            errors["history.previousRoutes.pointIds"] = [$"Не больше {InputLimits.MaxPointsPerRoute} точек в маршруте."];
        if (history.ViewedObjects.Any(v => string.IsNullOrWhiteSpace(v.ObjectId)))
            errors["history.viewedObjects.objectId"] = ["objectId обязателен."];
        if (errors.Count > 0) throw new GuideValidationException("История превышает документированные лимиты.", errors, status: 422, code: "history_limit_exceeded");
        return history;
    }

    /// <summary>Объект из запроса → запись каталога. Неизвестный ID — 422 unknown_object.</summary>
    public async Task<CatalogItem> ResolveAsync(ObjectRef? obj, CancellationToken ct, string field = "object")
    {
        if (obj is null || string.IsNullOrWhiteSpace(obj.Id))
            throw new GuideValidationException("Нужен объект с id (из search/recognize).", new Dictionary<string, string[]> { [$"{field}.id"] = ["Обязательное поле."] });
        if (obj.Id.Length > 200)
            throw new GuideValidationException("Слишком длинный id.", new Dictionary<string, string[]> { [$"{field}.id"] = ["Не больше 200 символов."] });
        var item = await catalog.FindAsync(obj.Id, ct);
        return item ?? throw new GuideValidationException($"Объект {obj.Id} неизвестен каталогу.", status: 422, code: "unknown_object");
    }
}
