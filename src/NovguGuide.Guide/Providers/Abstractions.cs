using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Providers;

// Внешние зависимости ядра. У каждой есть реальный адаптер (или явная пометка «не реализован») и mock.

/// <summary>Объект каталога + необязательная популярность (если провайдер её знает).</summary>
/// <param name="Significance">Значимость 0..1 (охрана, Википедия, достопримечательность); null — неизвестна.</param>
/// <param name="Complex">Название территории-комплекса (кремль, монастырь, музей под открытым небом), внутри которой
/// стоит объект; объекты одного комплекса — одна остановка маршрута.</param>
/// <param name="StepFree">Доступно без лестниц (OSM wheelchair): true — да/частично, false — нет, null — нет данных.</param>
public sealed record CatalogItem(ObjectRef Object, double? Popularity = null, double? Significance = null, string? Complex = null, bool? StepFree = null);

/// <summary>Каталог объектов: поиск по названию, объекты рядом, получение по ID. Источник ID и координат.</summary>
public interface IObjectCatalog
{
    string Name { get; }
    /// <summary>Есть ли у каталога данные о популярности (для preferences.popularity).</summary>
    bool HasPopularity { get; }
    Task<IReadOnlyList<CatalogItem>> SearchAsync(string query, GeoPoint? near, string? city, int limit, CancellationToken ct);
    Task<IReadOnlyList<CatalogItem>> NearbyAsync(GeoPoint center, int radiusMeters, int limit, CancellationToken ct);
    /// <summary>Объект по ID или null, если ID неизвестен каталогу.</summary>
    Task<CatalogItem?> FindAsync(string id, CancellationToken ct);
    /// <summary>ID объектов-территорий, внутри которых стоит точка (кремль, монастырь): они — место старта, не остановка.</summary>
    Task<IReadOnlySet<string>> ContainingAsync(GeoPoint point, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
}

/// <summary>Визуальный кандидат: страница с похожим изображением (Yandex) или класс офлайн-модели.</summary>
/// <param name="Provider">Имя провайдера.</param>
/// <param name="Title">Заголовок страницы/подпись.</param>
/// <param name="PageUrl">Страница, где найдено изображение.</param>
/// <param name="Snippet">Фрагмент текста страницы.</param>
/// <param name="ObjectId">ID объекта каталога, если провайдер сопоставляет сам (офлайн-модель, mock).</param>
/// <param name="Score">Оценка провайдера (не вероятность).</param>
public sealed record VisualHit(string Provider, string? Title, string? PageUrl, string? Snippet, string? ObjectId = null, double? Score = null);

public interface IVisualSearchProvider
{
    string Name { get; }
    /// <summary>Платный вызов (вызывается только при явном разрешении в конфигурации).</summary>
    bool IsPaid { get; }
    /// <param name="jpeg">Фото, перекодированное в JPEG без EXIF.</param>
    Task<IReadOnlyList<VisualHit>> SearchAsync(byte[] jpeg, CancellationToken ct);
}

/// <summary>Документ источника: метаданные + текст, который будет читать модель (недоверенные данные).</summary>
/// <summary>Документ источника. Tier — надёжность: 1 — музей/энциклопедия, 2 — Википедия, 3 — прочее.</summary>
public sealed record SourceDocument(Source Source, string Text, int Tier = 3);

/// <summary>
/// Сервис готового текста сайтов: по URL отдаёт очищенный текст страницы. Нужен источникам, которые знают только
/// URL (веб-поиск). Реализации: <c>MockSourceTextProvider</c> (демо-тексты) и <c>HtmlSourceTextProvider</c> (простая
/// очистка HTML). TODO: подключить сервис пользователя — нужен его URL и ключ.
/// </summary>
public interface ISourceTextProvider
{
    string Name { get; }
    Task<SourceDocument> GetTextAsync(Uri url, CancellationToken ct);
}

public interface ISourceProvider
{
    string Name { get; }
    bool IsPaid { get; }
    Task<IReadOnlyList<SourceDocument>> FindAsync(ObjectRef obj, string language, CancellationToken ct);
}

/// <summary>Архивные изображения объекта (с годом, атрибуцией и лицензией).</summary>
public interface IHistoricalImageProvider
{
    string Name { get; }
    /// <param name="yearFrom">Нижняя граница периода (null — любая).</param>
    /// <param name="yearTo">Верхняя граница периода (null — любая).</param>
    Task<IReadOnlyList<ImageAsset>> FindAsync(ObjectRef obj, int? yearFrom, int? yearTo, int limit, CancellationToken ct);
}

/// <summary>Генератор гипотетической реконструкции. Результат всегда kind=reconstruction (или mock) с предупреждением.</summary>
public interface IReconstructionProvider
{
    string Name { get; }
    Task<ImageAsset> GenerateAsync(ObjectRef obj, TimelineEvent ev, string description, CancellationToken ct);
}

/// <summary>Участок пешеходного маршрута между соседними точками.</summary>
public sealed record RouteLeg(double DistanceMeters, double DurationSeconds);

/// <summary>Пешеходный маршрут от геосервиса. <paramref name="IsDemo"/> — построен mock-провайдером.</summary>
public sealed record WalkingRoute(IReadOnlyList<RouteLeg> Legs, GeoJsonLineString Geometry, bool IsDemo = false);

public interface IRoutingProvider
{
    string Name { get; }
    /// <summary>Маршрут через точки в заданном порядке или null, если геосервис не смог построить.</summary>
    Task<WalkingRoute?> WalkAsync(IReadOnlyList<GeoPoint> points, CancellationToken ct);

    /// <summary>Маршрут для транспорта; по умолчанию — только пешком.</summary>
    Task<WalkingRoute?> RouteAsync(IReadOnlyList<GeoPoint> points, Transport mode, CancellationToken ct) =>
        mode == Transport.Walk ? WalkAsync(points, ct) : Task.FromResult<WalkingRoute?>(null);

    /// <summary>Матрица времени и расстояний между всеми точками (OSRM table); null — не умеет.</summary>
    Task<Services.TravelMatrix?> TableAsync(IReadOnlyList<GeoPoint> points, Transport mode, CancellationToken ct) =>
        Task.FromResult<Services.TravelMatrix?>(null);
}

/// <summary>Роли ИИ (SPEC §6).</summary>
public enum LlmRole { RecognitionResolver, ResearchExtractor, FactConsolidator, CardOutliner, PersonalizedNarrator, FactVerifier, TimelineCurator, RouteRanker, QuizAuthor, TextJudge }

/// <summary>
/// Задание для модели. <see cref="System"/>/<see cref="User"/> — то, что уходит в OpenAI-compatible API;
/// <see cref="Payload"/> — те же данные в структурированном виде (по ним работает mock-модель).
/// </summary>
public sealed record LlmTask(LlmRole Role, string PromptVersion, string System, string User, string FunctionName, JsonObject Schema, JsonObject Payload);

/// <summary>Бэкенд модели: вернуть JSON-объект по схеме. Смысловая проверка (ID, ссылки) — в сервисах.</summary>
public interface ILlmBackend
{
    string Name { get; }
    Task<JsonObject> CompleteAsync(LlmTask task, CancellationToken ct);
}
