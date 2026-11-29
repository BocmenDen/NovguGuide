using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services.Pipeline;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Исследование объекта: источники (с надёжностью Tier) → 3.1 выписка фактов по каждому куску каждого источника
/// (<see cref="FactExtractionStage"/>, параллельно) → 3.2 сведение (<see cref="FactMergeStage"/>: код + модель только для
/// противоречий). 3.3: результат кешируется по объекту — он не зависит от профиля, поэтому другая карточка того же
/// объекта не вызывает модель повторно. Кешируются только публичные сведения (без данных пользователя).
/// </summary>
public sealed class ResearchService(
    GuideOptions options,
    IEnumerable<ISourceProvider> sourceProviders,
    IEnumerable<ISourceTextProvider> textProviders,
    IEnumerable<IHistoricalImageProvider> imageProviders,
    GuideLlm llm,
    FactExtractionStage extraction,
    FactMergeStage merge,
    IMemoryCache cache,
    ILogger<ResearchService> log)
{
    public const string ClientResearchWarning = "Research передан клиентом: сервер проверил структуру и ссылки, но не перепроверял факты по источникам.";

    public async Task<ObjectResearch> CollectAsync(ObjectRef obj, string language, CancellationToken ct)
    {
        var key = $"research:{obj.Id}:{language}:{llm.BackendName}";
        if (options.Research.CacheHours > 0 && cache.TryGetValue(key, out ObjectResearch? cached) && cached is not null)
            return Copy(cached);

        using var scope = llm.BeginRequest();
        var research = new ObjectResearch { Object = obj.Plain() };
        var docs = await FindDocumentsAsync(obj, language, research.Warnings, ct);
        if (docs.Count == 0)
        {
            research.Warnings.Add("Не найдено ни одного источника — сведений недостаточно для карточки.");
        }
        else
        {
            var extracted = await extraction.RunAsync(obj, language, docs, ct);
            research.Warnings.AddRange(extracted.Warnings);
            var merged = await merge.RunAsync(obj, language, extracted.Facts, ct);
            research.Warnings.AddRange(merged.Warnings);
            research.Facts = merged.Facts;
            research.Events = SortEvents(merged.Events);
            var used = research.Facts.SelectMany(f => f.SourceIds).Concat(research.Events.SelectMany(e => e.SourceIds)).ToHashSet();
            research.Sources = docs.Select(d => d.Source).Where(s => used.Contains(s.Id)).ToList();
            if (research.Facts.Count == 0) research.Warnings.Add("В источниках не найдено проверяемых фактов об объекте.");
            log.LogInformation("Research {ObjectId}: {Docs} sources, {Calls} extraction calls, {Merge} merge calls", obj.Id, docs.Count, extracted.Calls, merged.Calls);
            log.LogInformation("Research {ObjectId}: model facts {Raw}, dropped by quote check {BadQuotes}, overlap duplicates {Dup}, kept {Kept}, after merge {Merged}",
                obj.Id, extracted.RawFacts, extracted.BadQuotes, extracted.Duplicates, extracted.Facts.Count, research.Facts.Count);
        }

        research.Images = await ArchivalImagesAsync(obj, research.Warnings, ct);
        if (research.Sources.Any(s => s.IsDemo)) research.Warnings.Add("DEMO: факты и источники — демонстрационные данные mock-режима, не подтверждённые материалы.");
        log.LogInformation("Research {ObjectId}: {Facts} facts, {Sources} sources, {Events} events", obj.Id, research.Facts.Count, research.Sources.Count, research.Events.Count);

        if (options.Research.CacheHours > 0)
            cache.Set(key, Copy(research), TimeSpan.FromHours(options.Research.CacheHours));
        return research;
    }

    /// <summary>Документы от провайдеров (текст по URL — через сервис текста сайтов), без дублей, не больше MaxSources.</summary>
    async Task<List<SourceDoc>> FindDocumentsAsync(ObjectRef obj, string language, List<string> warnings, CancellationToken ct)
    {
        var found = new List<SourceDocument>();
        var failures = new List<ProviderException>();
        int enabled = 0;
        foreach (var p in sourceProviders)
        {
            if (p.IsPaid && !options.Yandex.AllowPaidRequests) continue;
            enabled++;
            try { found.AddRange(await p.FindAsync(obj, language, ct)); }
            catch (ProviderException ex)
            {
                failures.Add(ex);
                warnings.Add($"Источник {p.Name} недоступен: {ex.Message}");
            }
        }
        if (enabled > 0 && failures.Count == enabled) throw failures[0];

        // URL — только из выдачи провайдеров; дубликаты по URL отбрасываются.
        var candidates = found.Where(d => Uri.TryCreate(d.Source.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            .DistinctBy(d => d.Source.Url).Take(options.Research.MaxSources).ToList();
        var texts = textProviders.FirstOrDefault();
        var withText = await Task.WhenAll(candidates.Select(async d =>
        {
            if (d.Text.Length >= 40 || texts is null) return d;
            try
            {
                var page = await texts.GetTextAsync(new Uri(d.Source.Url), ct);
                return d with { Text = page.Text };
            }
            catch (ProviderException ex)
            {
                lock (warnings) warnings.Add($"Текст страницы «{d.Source.Title}» не получен: {ex.Message}");
                return d;
            }
        }));
        return withText.Where(d => d.Text.Length >= 40).Select((d, i) =>
        {
            int tier = SourceTiers.Classify(d.Source.Url, d.Tier);
            var src = d.Source;
            var stable = new Source
            {
                Id = Ids.Stable("src-", src.Url), Url = src.Url, Title = src.Title, Publisher = src.Publisher,
                RetrievedAt = src.RetrievedAt, PublishedAt = src.PublishedAt, IsDemo = src.IsDemo, Tier = tier,
            };
            return new SourceDoc($"s{i + 1}", stable, d.Text, tier);
        }).ToList();
    }

    public static List<TimelineEvent> SortEvents(IEnumerable<TimelineEvent> events) =>
        events.OrderBy(e => e.YearFrom ?? e.YearTo ?? int.MaxValue).ThenBy(e => e.YearTo ?? int.MaxValue).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();

    public async Task<List<ImageAsset>> ArchivalImagesAsync(ObjectRef obj, List<string> warnings, CancellationToken ct)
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

    /// <summary>
    /// Проверка research от клиента (недоверенные данные): объект совпадает, URL абсолютные http(s), ID уникальны,
    /// ссылки фактов/событий разрешаются в sources. Недопустимые записи отбрасываются с предупреждением.
    /// </summary>
    public static ObjectResearch ValidateClient(ObjectResearch research, ObjectRef obj)
    {
        if (research.Object is null || research.Object.Id != obj.Id)
            throw new GuideValidationException("research относится к другому объекту.", status: 422, code: "research_object_mismatch");
        research.Facts ??= [];
        research.Sources ??= [];
        research.Events ??= [];
        research.Images ??= [];
        research.Warnings ??= [];
        if (research.Facts.Count > InputLimits.MaxResearchFacts || research.Sources.Count > InputLimits.MaxResearchSources)
            throw new GuideValidationException("research превышает лимиты.", status: 422, code: "research_too_large");

        var clean = new ObjectResearch { Object = obj.Plain(), Images = [], Warnings = [ClientResearchWarning] };
        var bad = 0;
        foreach (var s in research.Sources.DistinctBy(s => s.Id))
        {
            if (string.IsNullOrWhiteSpace(s.Id) || !Uri.TryCreate(s.Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) { bad++; continue; }
            clean.Sources.Add(s);
        }
        var ids = clean.Sources.Select(s => s.Id).ToHashSet();
        foreach (var f in research.Facts.DistinctBy(f => f.Id))
        {
            if (string.IsNullOrWhiteSpace(f.Id) || string.IsNullOrWhiteSpace(f.Text) || f.Text.Length > 2000) { bad++; continue; }
            f.SourceIds = (f.SourceIds ?? []).Where(ids.Contains).Distinct().ToList();
            if (f.SourceIds.Count == 0) { bad++; continue; }
            clean.Facts.Add(f);
        }
        foreach (var e in research.Events.DistinctBy(e => e.Id))
        {
            if (string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.Title)) { bad++; continue; }
            e.SourceIds = (e.SourceIds ?? []).Where(ids.Contains).Distinct().ToList();
            if (e.SourceIds.Count == 0) { bad++; continue; }
            int? from = e.YearFrom, to = e.YearTo;
            Years.Plausible(ref from, ref to);
            e.YearFrom = from; e.YearTo = to;
            e.Image = null; // изображения подбирает сервер
            clean.Events.Add(e);
        }
        foreach (var img in research.Images)
            if (img.Url is null || Uri.TryCreate(img.Url, UriKind.Absolute, out var iu) && iu.Scheme is "http" or "https")
                clean.Images.Add(img);
        if (bad > 0) clean.Warnings.Add($"Из research клиента отброшено записей с неразрешимыми ссылками или неверной структурой: {bad}.");
        clean.Events = SortEvents(clean.Events);
        return clean;
    }

    static ObjectResearch Copy(ObjectResearch r) => System.Text.Json.JsonSerializer.Deserialize<ObjectResearch>(
        System.Text.Json.JsonSerializer.Serialize(r, GuideJson.Options), GuideJson.Options)!;
}
