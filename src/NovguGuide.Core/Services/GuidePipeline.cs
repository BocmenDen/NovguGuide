using NovguGuide.Core.Models;
using NovguGuide.Core.Tools;

namespace NovguGuide.Core.Services;

/// <summary>
/// Вся цепочка: фото → распознавание (Яндекс) → исторические фото рядом (PastVu)
/// → карточка (LLM + инструменты) → проверка ответа модели.
/// </summary>
public sealed class GuidePipeline
{
    private readonly ImageRecognitionService _recognition;
    private readonly PastVuService _pastVu;
    private readonly LlmService _llm;
    private readonly ResearchService _research;

    public GuidePipeline(GuideOptions options, HttpClient? http = null)
    {
        http ??= new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        _recognition = new ImageRecognitionService(http, options);
        _recognition.Log += s => Log?.Invoke(s);
        _pastVu = new PastVuService(http);
        _llm = new LlmService(http, options, new OpenSourceTools(http, options));
        _llm.Log += s => Log?.Invoke(s);
        _research = new ResearchService(new OpenSourceTools(http, options), _llm);
        _research.Log += s => Log?.Invoke(s);
    }

    /// <summary>
    /// true — многоэтапно (сбор источников → факты по каждому → один рассказ);
    /// false — один агент с инструментами поиска (для сравнения на занятии).
    /// </summary>
    public bool MultiStage { get; set; } = true;

    /// <summary>Пауза перед повтором этапа фактов, если LLM не ответила ни по одному источнику.</summary>
    public TimeSpan ExtractRetryDelay { get; set; } = TimeSpan.FromSeconds(20);

    public event Action<string>? Log;

    /// <summary>Кэш поиска по картинке (см. ImageRecognitionService.CacheDirectory).</summary>
    public string? RecognitionCacheDirectory
    {
        get => _recognition.CacheDirectory;
        set => _recognition.CacheDirectory = value;
    }

    /// <param name="knownName">Если задано — поиск по фото не вызывается (экономия в тестах).</param>
    public async Task<(RecognitionResult Recognition, MonumentCard Card)> RunAsync(
        byte[] photo, GeoPoint? location, CancellationToken ct = default, string? knownName = null,
        StoryOptions? story = null, PreviousStop? previous = null)
    {
        RecognitionResult rec;
        if (knownName is not null)
        {
            Log?.Invoke($"Объект задан вручную: {knownName} (поиск по фото пропущен).");
            rec = ImageRecognitionService.FromKnownName(knownName, location);
        }
        else
        {
            Log?.Invoke("Поиск по изображению…");
            rec = await _recognition.RecognizeAsync(photo, location, ct);
            Log?.Invoke($"Найдено страниц: {rec.Hits.Count}; кандидат: {rec.Best?.Landmark.Name ?? "нет в справочнике"}");
        }

        // Ищем старые снимки вокруг объекта (точнее, чем вокруг пользователя), иначе — вокруг пользователя.
        var center = rec.Best?.Landmark.Location ?? location;
        List<HistoricalPhoto> candidates = [];
        if (center is not null)
        {
            try
            {
                Log?.Invoke("Ищу старые фотографии на PastVu…");
                var nearest = await _pastVu.GetNearestAsync(center, 40, ct);
                candidates = PastVuService.SelectCandidates(nearest, rec.Best?.Landmark);
                Log?.Invoke($"Исторических снимков рядом: {nearest.Count}, отобрано для модели: {candidates.Count}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log?.Invoke("PastVu недоступен: " + ex.Message); // не критично — карточка будет без ленты
            }
        }

        story ??= StoryOptions.Default;
        MonumentCard card;
        var name = rec.Best?.Landmark.Name;
        if (MultiStage && name is not null)
        {
            Log?.Invoke("Этап 1/3: собираю источники…");
            var docs = await _research.CollectAsync(name, ct);
            Log?.Invoke($"Этап 2/3: выписываю факты из {docs.Count} источников…");
            var facts = await _research.ExtractAsync(name, docs, ct);
            if (facts.Sum(f => f.Facts.Count) == 0 && docs.Count > 0 && _research.LastExtractError is LlmUnavailableException)
            {
                // Все источники упали на LLM (перегрузка/связь) — даём шлюзу передышку и пробуем этап ещё раз.
                Log?.Invoke($"LLM не ответила ни по одному источнику — повторяю через {ExtractRetryDelay.TotalSeconds:F0} с…");
                await Task.Delay(ExtractRetryDelay, ct);
                facts = await _research.ExtractAsync(name, docs, ct);
            }
            if (facts.Sum(f => f.Facts.Count) == 0)
                throw _research.LastExtractError switch
                {
                    LlmUnavailableException { Network: true } e => new LlmUnavailableException(e.Message, network: true, e),
                    LlmUnavailableException e => new LlmUnavailableException(
                        "Не удалось выписать факты: бесплатная LLM перегружена. Нажмите «Повторить» через минуту.", network: false, e),
                    { } e => new InvalidOperationException("Не удалось выписать факты: " + e.Message, e),
                    null => new InvalidOperationException(docs.Count == 0
                        ? "Не нашлось ни одного источника об объекте."
                        : "В найденных источниках нет фактов об объекте."),
                };
            Log?.Invoke($"Этап 3/3: пишу рассказ ({story.Style.Title}, {story.Detail.Title}) из {facts.Sum(f => f.Facts.Count)} фактов…");
            card = await _research.ComposeAsync(name, location, facts, candidates, story, ct, previous);
        }
        else
        {
            Log?.Invoke($"Пишу рассказ (агент с инструментами): {story.Style.Title}, {story.Detail.Title}…");
            card = await _llm.BuildCardAsync(rec, location, candidates, story, ct);
        }
        AttachEraPhotos(card, candidates);
        return (rec, card);
    }

    /// <summary>
    /// Проверка структурированного ответа: оставляем только снимки, которые реально были в списке,
    /// и подставляем адреса сами — URL от модели не берём (она может их «придумать»).
    /// </summary>
    public static void AttachEraPhotos(MonumentCard card, IReadOnlyList<HistoricalPhoto> candidates)
    {
        var byId = candidates.ToDictionary(p => p.Cid);
        card.Eras = card.Eras
            .Where(e => byId.ContainsKey(e.PhotoId))
            .DistinctBy(e => e.PhotoId)
            .Select(e =>
            {
                var p = byId[e.PhotoId];
                e.Year = p.YearText;
                e.Title = p.Title;
                e.ImageUrl = p.ImageUrl;
                e.PageUrl = p.PageUrl;
                return e;
            })
            .OrderBy(e => byId[e.PhotoId].Year)
            .ToList();
    }
}
