using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Распознавание: фото → визуальные кандидаты (Yandex / офлайн-модель / mock) + геокандидаты каталога рядом с GPS →
/// сопоставление названий и координат → recognized / ambiguous / notFound. Ближайший объект не выбирается
/// автоматически: без визуального совпадения кандидат не попадает в ответ.
/// </summary>
public sealed class RecognitionService(
    GuideOptions options,
    PhotoProcessor photos,
    IEnumerable<IVisualSearchProvider> visualProviders,
    IObjectCatalog catalog,
    GuideLlm llm,
    ILogger<RecognitionService> log)
{
    public async Task<RecognitionResult> RecognizeAsync(byte[] photo, RecognizeContext? context, CancellationToken ct)
    {
        context ??= new RecognizeContext();
        InputValidator.Location(context.Location, "context.location", required: false);
        var warnings = new List<string>();
        var jpeg = photos.Sanitize(photo);

        var location = context.Location;
        if (location is null) warnings.Add("GPS не передан: кандидаты не проверены по координатам, надёжность ниже.");
        else if (context.AccuracyMeters is > 100) warnings.Add($"Точность GPS низкая (≈{context.AccuracyMeters:F0} м): проверка по координатам ослаблена.");

        // 1. Визуальные кандидаты.
        var hits = new List<VisualHit>();
        var providerErrors = new List<ProviderException>();
        int used = 0;
        foreach (var p in visualProviders)
        {
            if (p.IsPaid && !options.Yandex.AllowPaidRequests)
            {
                warnings.Add($"Платный визуальный поиск ({p.Name}) отключён настройкой Guide:Yandex:AllowPaidRequests.");
                continue;
            }
            used++;
            try { hits.AddRange(await p.SearchAsync(jpeg, ct)); }
            catch (ProviderException ex)
            {
                providerErrors.Add(ex);
                warnings.Add($"Визуальный поиск {p.Name} недоступен: {ex.Message}");
            }
        }
        if (used == 0)
            throw ProviderException.NotConfigured("visual-search", "Нет включённых провайдеров визуального поиска.");
        if (providerErrors.Count == used) throw providerErrors[0];

        // 2. Кандидаты из каталога: рядом с GPS + названные визуальными провайдерами.
        var pool = new Dictionary<string, CatalogItem>();
        double radius = options.Limits.RecognitionRadiusMeters + Math.Min(context.AccuracyMeters ?? 0, 1000);
        if (location is not null)
        {
            try
            {
                foreach (var c in await catalog.NearbyAsync(location, (int)radius, 40, ct)) pool.TryAdd(c.Object.Id, c);
            }
            catch (ProviderException ex) { warnings.Add("Геопоиск недоступен: " + ex.Message); }
        }
        foreach (var id in hits.Select(h => h.ObjectId).OfType<string>().Distinct())
            if (await catalog.FindAsync(id, ct) is { } item) pool.TryAdd(item.Object.Id, item);
        if (location is null)
        {
            // Без GPS кандидатов берём поиском по заголовкам выдачи.
            foreach (var title in hits.Select(h => h.Title).OfType<string>().Distinct().Take(5))
            {
                try
                {
                    foreach (var c in await catalog.SearchAsync(TrimTitle(title), null, context.City, 3, ct)) pool.TryAdd(c.Object.Id, c);
                }
                catch (ProviderException ex) { warnings.Add("Поиск по каталогу недоступен: " + ex.Message); break; }
            }
        }

        // 3. Оценка: визуальные совпадения обязательны, расстояние — только уточнение.
        var scored = new List<(CatalogItem Item, double Score, List<string> Evidence, double? Distance)>();
        foreach (var item in pool.Values)
        {
            var (visual, evidence) = VisualScore(item.Object, hits);
            if (visual <= 0) continue;
            double? distance = location is not null && item.Object.Location is not null ? Geo.DistanceMeters(location, item.Object.Location) : null;
            double score = visual;
            if (distance is not null)
            {
                score *= 1 + 0.5 * Math.Max(0, 1 - distance.Value / radius);
                evidence.Add($"GPS: ≈{distance:F0} м от точки съёмки.");
            }
            scored.Add((item, Math.Round(score, 3), evidence, distance is null ? null : Math.Round(distance.Value)));
        }
        scored = scored.OrderByDescending(s => s.Score).ThenBy(s => s.Item.Object.Id, StringComparer.Ordinal).ToList();

        var result = new RecognitionResult { Warnings = warnings };
        if (scored.Count == 0)
        {
            result.Status = RecognitionStatus.NotFound;
            if (hits.Count > 0) warnings.Add("Визуальный поиск нашёл похожие изображения, но ни одно не сопоставлено с объектом каталога рядом.");
            log.LogInformation("Recognition: notFound (hits={Hits}, pool={Pool})", hits.Count, pool.Count);
            return result;
        }

        var top = scored.Take(options.Recognition.MaxCandidates).ToList();
        bool clear = top.Count == 1 || top[0].Score >= top[1].Score * options.Recognition.RecognizedMargin;

        // 4. Неоднозначно — роль RecognitionResolver может переупорядочить (только известные ID).
        if (!clear && options.Recognition.UseLlmResolver)
        {
            var payload = new JsonObject
            {
                ["visualHits"] = new JsonArray(hits.Take(15).Select(h => (JsonNode)new JsonObject { ["title"] = h.Title ?? "", ["snippet"] = TextNorm.Truncate(h.Snippet ?? "", 300) }).ToArray()),
                ["candidates"] = new JsonArray(top.Select(t => (JsonNode)new JsonObject
                {
                    ["id"] = t.Item.Object.Id, ["name"] = t.Item.Object.Name,
                    ["aliases"] = new JsonArray(t.Item.Object.Aliases.Select(a => (JsonNode)a).ToArray()),
                    ["distanceMeters"] = t.Distance, ["score"] = t.Score,
                }).ToArray()),
            };
            try
            {
                var r = await llm.RunAsync(Prompts.Task(LlmRole.RecognitionResolver, "submit_resolution", RoleSchemas.RecognitionResolver(), payload), ct);
                var order = r["candidates"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()).ToList();
                var unknown = order.Where(id => top.All(t => t.Item.Object.Id != id)).ToList();
                if (unknown.Count > 0) warnings.Add($"Модель вернула неизвестные ID ({unknown.Count}) — отброшены.");
                var known = order.Where(id => top.Any(t => t.Item.Object.Id == id)).Distinct().ToList();
                if (known.Count > 0)
                {
                    top = known.Select(id => top.First(t => t.Item.Object.Id == id)).Concat(top.Where(t => !known.Contains(t.Item.Object.Id))).ToList();
                    foreach (var c in r["candidates"]!.AsArray())
                        if (top.FirstOrDefault(t => t.Item.Object.Id == c!["id"]!.GetValue<string>()) is { Item: not null } m)
                            m.Evidence.Add("Модель: " + TextNorm.Truncate(c!["rationale"]!.GetValue<string>(), 200));
                    // Модель не видит фото: «распознано» только если она однозначна И согласна с лучшим кандидатом по данным.
                    clear = !r["ambiguous"]!.GetValue<bool>() && known[0] == scored[0].Item.Object.Id && top.Count > 1 && top[0].Score > top[1].Score;
                }
            }
            catch (ProviderException ex) { warnings.Add("Уточнение моделью недоступно: " + ex.Message); }
        }

        result.Status = clear ? RecognitionStatus.Recognized : RecognitionStatus.Ambiguous;
        if (!clear) warnings.Add("Несколько объектов подходят почти одинаково — выберите нужный.");
        result.Candidates = (clear ? top.Take(1) : top).Select(t =>
        {
            var o = t.Item.Object.Plain();
            o.CandidateScore = t.Score;
            o.Evidence = t.Evidence;
            o.DistanceMeters = t.Distance;
            return o;
        }).ToList();
        if (result.Candidates.Any(c => c.IsDemo)) warnings.Add("DEMO: результат mock-провайдеров, не измерение точности распознавания.");
        log.LogInformation("Recognition: {Status} ({Count} candidates)", result.Status, result.Candidates.Count);
        return result;
    }

    /// <summary>Совпадения названия/псевдонимов объекта в визуальной выдаче (верх выдачи весомее).</summary>
    static (double Score, List<string> Evidence) VisualScore(ObjectRef obj, IReadOnlyList<VisualHit> hits)
    {
        var names = new[] { obj.Name }.Concat(obj.Aliases).Select(TextNorm.Normalize).Where(n => n.Length >= 4).Distinct().ToList();
        double score = 0;
        int titles = 0, snippets = 0;
        var direct = new List<string>();
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            double rank = 1.0 / (1 + i * 0.1);
            if (h.ObjectId == obj.Id)
            {
                score += 2 * (h.Score ?? 1);
                direct.Add(h.Score is { } s ? $"{h.Provider}: класс объекта (оценка {s:F2})" : $"{h.Provider}: объект указан напрямую");
                continue;
            }
            var title = TextNorm.Normalize(h.Title);
            var snippet = TextNorm.Normalize(h.Snippet);
            if (names.Any(n => title.Contains(n, StringComparison.Ordinal))) { score += 2 * rank; titles++; }
            else if (names.Any(n => snippet.Contains(n, StringComparison.Ordinal))) { score += rank; snippets++; }
        }
        var evidence = new List<string>(direct);
        if (titles > 0) evidence.Add($"Визуальный поиск: название в заголовках {titles} похожих изображений.");
        if (snippets > 0) evidence.Add($"Визуальный поиск: название во фрагментах {snippets} страниц.");
        return (score, evidence);
    }

    static string TrimTitle(string title)
    {
        var t = title.Split([" — ", " - ", " | ", ":"], StringSplitOptions.RemoveEmptyEntries)[0];
        return TextNorm.Truncate(t.Trim(), 100);
    }
}
