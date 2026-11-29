using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services.Pipeline;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Персональная карточка — конвейер этапов (каждый — отдельный класс):
/// research (3.1–3.3, общий для всех профилей, кешируется) → 3.4 отбор фактов кодом → 3.5 план (CardOutliner) →
/// 3.6 тексты блоков (PersonalizedNarrator) → 3.7 проверка (код, модель — только для подозрительных предложений).
/// Персонализация меняет отбор, порядок, стиль и объём, но не факты. Хронология строится параллельно с текстом.
/// </summary>
public sealed class CardService(
    InputValidator validator,
    ResearchService research,
    TimelineService timelines,
    IObjectCatalog catalog,
    GuideLlm llm,
    OutlineStage outlines,
    BlockWritingStage writer,
    VerificationStage verification,
    JudgeStage judge,
    GuideOptions options,
    ILogger<CardService> log)
{
    public async Task<ObjectCard> BuildAsync(CardRequest req, CancellationToken ct)
    {
        using var scope = llm.BeginRequest();
        var prefs = InputValidator.Prefs(req.Preferences);
        var history = InputValidator.History(req.History);
        var obj = (await validator.ResolveAsync(req.Object, ct)).Object.Plain();
        var res = req.Research is not null
            ? ResearchService.ValidateClient(req.Research, obj)
            : await research.CollectAsync(obj, prefs.Language, ct);

        var card = new ObjectCard { Object = obj, Title = obj.Name, Warnings = [.. res.Warnings] };
        var timelineTask = prefs.IncludeTimeline ? timelines.BuildAsync(obj, res, prefs, ct) : null;

        var selection = FactSelectionStage.Select(res.Facts, prefs);
        card.Warnings.AddRange(selection.Warnings);
        if (selection.Facts.Count == 0)
        {
            card.Summary = "Недостаточно проверенных сведений для рассказа об объекте.";
            card.Warnings.Add("Нет фактов с подтверждёнными источниками — блоки не сформированы.");
        }
        else
        {
            var outline = await outlines.RunAsync(obj, selection, prefs, card.Warnings, ct);
            var texts = await writer.WriteAsync(obj, outline, prefs, card.Warnings, ct);
            var verified = await verification.RunAsync(obj, outline, texts, prefs, selection.Facts, card.Warnings, ct);
            card.Title = outline.Title;
            card.Summary = verified.Summary;
            card.Blocks = verified.Blocks;
            card.Quality = await QualityAsync(card, obj, outline, prefs, selection, ct);
        }

        // Факты и источники карточки — ровно те, на которые ссылаются блоки.
        var usedFacts = card.Blocks.SelectMany(b => b.FactIds).ToHashSet();
        card.Facts = res.Facts.Where(f => usedFacts.Contains(f.Id)).ToList();
        var usedSources = card.Facts.SelectMany(f => f.SourceIds).ToHashSet();
        card.Sources = res.Sources.Where(s => usedSources.Contains(s.Id)).ToList();

        if (timelineTask is not null) card.Timeline = await timelineTask;
        card.Gallery = Gallery.Build(obj, res.Images, card.Timeline?.Events is { Count: > 0 } te ? te : res.Events);
        card.Recommendations = await RecommendAsync(obj, prefs, history, card.Warnings, ct);

        var words = card.Blocks.Sum(b => b.Paragraphs.Sum(TextNorm.WordCount));
        if (selection.Facts.Count > 0 && words < selection.BudgetWords * 0.8)
            card.Warnings.Add($"Материалов хватило на ≈{words} слов при ориентире {selection.BudgetWords}: объём не добирался выдуманными сведениями.");
        card.Warnings = card.Warnings.Distinct().ToList();
        log.LogInformation("Card {ObjectId}: {Blocks} blocks, {Facts} facts, {Words} words, timeline={Timeline}", obj.Id, card.Blocks.Count, card.Facts.Count, words, card.Timeline is not null);
        return card;
    }

    /// <summary>
    /// §3: проверки кодом → LLM-судья (рубрика 1–5) → при оценке ниже порога или замечаниях кода — ОДИН повтор написания
    /// с замечаниями, повторная проверка фактов, повторная оценка. Остатки «воды» убирает код (новых слов не пишет).
    /// </summary>
    async Task<CardQuality> QualityAsync(ObjectCard card, ObjectRef obj, Outline outline, Preferences prefs, Selection selection, CancellationToken ct)
    {
        bool visible = outline.Blocks.Any(b => b.Facts.Any(f => f.Visible)); // показывать есть что, если это попало в план
        var quality = new CardQuality();
        TextQuality.Normalize(card.Blocks);
        var issues = TextQuality.Check(card.Blocks, prefs, selection.BudgetWords, visible);
        JudgeResult? verdict = await JudgeAsync(card, obj, prefs, selection, issues, visible, ct);

        bool low = verdict is not null && verdict.Scores.Min < options.Quality.MinScore;
        if (card.Blocks.Count > 0 && (low || issues.Any(i => i.NeedsRewrite)))
        {
            var problems = issues.Where(i => i.NeedsRewrite).Select(i => i.Detail)
                .Concat(verdict?.Remarks.Select(r => r.Detail) ?? []).Distinct().Take(12).ToList();
            var warnings = new List<string>();
            try
            {
                var texts = await writer.RewriteAllAsync(obj, outline, prefs, problems, warnings, ct);
                if (texts.Count > 0)
                {
                    var again = await verification.RunAsync(obj, outline, texts, prefs, selection.Facts, warnings, ct);
                    TextQuality.Normalize(again.Blocks);
                    var newIssues = TextQuality.Check(again.Blocks, prefs, selection.BudgetWords, visible);
                    int words = again.Blocks.Sum(b => b.Paragraphs.Sum(TextNorm.WordCount)), oldWords = card.Blocks.Sum(b => b.Paragraphs.Sum(TextNorm.WordCount));
                    // Повтор принимаем, если он не хуже по замечаниям кода и не потерял больше трети текста.
                    if (again.Blocks.Count > 0 && newIssues.Count(i => i.NeedsRewrite) <= issues.Count(i => i.NeedsRewrite) && words >= oldWords * 0.66)
                    {
                        quality.Rewritten = true;
                        card.Blocks = again.Blocks;
                        card.Summary = again.Summary;
                        card.Warnings.AddRange(warnings);
                        issues = newIssues;
                        if (options.Quality.RejudgeAfterRewrite && verdict is not null) verdict = await JudgeAsync(card, obj, prefs, selection, issues, visible, ct) ?? verdict;
                    }
                    else card.Warnings.Add("Повтор написания по замечаниям не улучшил текст — оставлен первый вариант.");
                }
            }
            catch (ProviderException ex) { card.Warnings.Add("Повтор написания по замечаниям не удался: " + ex.Message); }
        }

        int stripped = TextQuality.Strip(card.Blocks, prefs);
        if (stripped > 0)
        {
            card.Warnings.Add($"Убрано кодом предложений со штампами или риторическими вопросами: {stripped}.");
            issues = TextQuality.Check(card.Blocks, prefs, selection.BudgetWords, visible);
        }
        quality.Issues = issues.Select(i => $"{i.Code}: {i.Detail}").ToList();
        if (verdict is not null)
            quality.Judge = new Dictionary<string, int>
            {
                ["engaging"] = verdict.Scores.Engaging, ["whereToLook"] = verdict.Scores.WhereToLook,
                ["styleMatch"] = verdict.Scores.StyleMatch, ["noFluff"] = verdict.Scores.NoFluff,
            };
        if (verdict is not null && verdict.Scores.Min < options.Quality.MinScore)
            card.Warnings.Add($"Оценка текста судьёй ниже {options.Quality.MinScore} после повтора: " + string.Join(", ", quality.Judge!.Where(kv => kv.Value < options.Quality.MinScore).Select(kv => $"{kv.Key} {kv.Value}")) + ".");
        RequestDiagnostics.Set("textQuality", System.Text.Json.JsonSerializer.SerializeToNode(quality, GuideJson.Options));
        return quality;
    }

    async Task<JudgeResult?> JudgeAsync(ObjectCard card, ObjectRef obj, Preferences prefs, Selection selection, List<QualityIssue> issues, bool visible, CancellationToken ct)
    {
        if (!options.Quality.Judge || card.Blocks.Count == 0) return null;
        try { return await judge.RunAsync(obj, card.Blocks, prefs, selection.BudgetWords, issues, visible, ct); }
        catch (ProviderException ex) { RequestDiagnostics.Note("Судья текста недоступен: " + ex.Message); return null; }
    }

    /// <summary>Рекомендации — только проверенные кандидаты каталога рядом (не из модели).</summary>
    private async Task<List<Recommendation>> RecommendAsync(ObjectRef obj, Preferences prefs, History history, List<string> warnings, CancellationToken ct)
    {
        if (obj.Location is null) { warnings.Add("У объекта нет координат — рекомендаций рядом нет."); return []; }
        IReadOnlyList<CatalogItem> nearby;
        try { nearby = await catalog.NearbyAsync(obj.Location, Math.Min(prefs.WalkingRadiusMeters, 1500), 30, ct); }
        catch (ProviderException ex) { warnings.Add("Каталог для рекомендаций недоступен: " + ex.Message); return []; }

        var viewed = history.ViewedObjects.Select(v => v.ObjectId).ToHashSet();
        return nearby
            .Where(c => c.Object.Id != obj.Id && !(prefs.AvoidViewed && viewed.Contains(c.Object.Id)))
            .Select(c => (c, match: prefs.ObjectCategories.Count == 0 || c.Object.Categories.Intersect(prefs.ObjectCategories).Any(),
                d: Geo.DistanceMeters(obj.Location, c.Object.Location ?? obj.Location)))
            .OrderByDescending(x => x.match).ThenBy(x => x.d)
            .Take(3)
            .Select(x => new Recommendation
            {
                Object = x.c.Object.Plain(),
                Reason = $"≈{Math.Round(x.d / 10) * 10:F0} м по прямой" + (x.match && prefs.ObjectCategories.Count > 0 ? "; совпадает с выбранными категориями" : "") +
                         ". Полный маршрут — POST /api/v1/routes/generate.",
            }).ToList();
    }
}
