using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Тест по изученным материалам: модель видит только факты из materials (под короткими ID F1..Fn), каждый вопрос
/// проверяется кодом — уникальные варианты, один правильный, ссылки только на переданные факты. Результаты не хранятся.
/// </summary>
public sealed class QuizService(GuideLlm llm, ILogger<QuizService> log)
{
    public async Task<Quiz> GenerateAsync(QuizRequest req, CancellationToken ct)
    {
        if (req.Materials is null)
            throw new GuideValidationException("Нужен массив materials.", new Dictionary<string, string[]> { ["materials"] = ["Обязательное поле."] });
        if (req.QuestionCount is < 1 or > InputLimits.MaxQuestions)
            throw new GuideValidationException("Некорректное число вопросов.", new Dictionary<string, string[]> { ["questionCount"] = [$"Допустимо 1..{InputLimits.MaxQuestions}."] });
        var prefs = InputValidator.Prefs(req.Preferences);
        Validate(req.Materials);

        var quiz = new Quiz();
        var materials = req.Materials.Where(m => InPeriod(m, req.Period)).ToList();
        if (materials.Count < req.Materials.Count) quiz.Warnings.Add($"Вне периода исключено материалов: {req.Materials.Count - materials.Count}.");

        // Короткие ID фактов для модели → (материал, факт).
        var refs = new Dictionary<string, (QuizMaterial M, MaterialFact F)>();
        foreach (var m in materials)
            foreach (var f in m.Facts.Where(f => f.Kind != FactKind.Legend || true))
                refs[$"F{refs.Count + 1}"] = (m, f);

        if (refs.Count == 0)
        {
            quiz.Warnings.Add("Нет изученных фактов — вопросы не составлены.");
            return quiz;
        }

        var payload = new JsonObject
        {
            ["difficulty"] = prefs.QuizDifficulty.ToString().ToLowerInvariant(),
            ["language"] = prefs.Language,
            ["questionCount"] = Math.Min(req.QuestionCount, refs.Count),
            ["materials"] = new JsonArray(materials.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id,
                ["title"] = m.Title ?? "",
                ["facts"] = new JsonArray(refs.Where(r => r.Value.M == m).Select(r => (JsonNode)new JsonObject
                {
                    ["id"] = r.Key, ["text"] = r.Value.F.Text, ["kind"] = r.Value.F.Kind.ToString().ToLowerInvariant(), ["dateLabel"] = r.Value.F.DateLabel,
                }).ToArray()),
            }).ToArray()),
        };
        var r = await llm.RunAsync(Prompts.Task(LlmRole.QuizAuthor, "submit_quiz", RoleSchemas.QuizAuthor(), payload), ct);

        int rejected = 0;
        foreach (var q in r["questions"]!.AsArray())
        {
            if (quiz.Questions.Count >= req.QuestionCount) break;
            var text = q!["text"]!.GetValue<string>().Trim();
            var options = q["options"]!.AsArray().Select(o => o!.GetValue<string>().Trim()).ToList();
            int correct = q["correctIndex"]!.GetValue<int>();
            var factRefs = q["factIds"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            bool ok = options.Count >= 2 && options.All(o => o.Length > 0)
                      && options.Select(TextNorm.Normalize).Distinct().Count() == options.Count
                      && correct >= 0 && correct < options.Count
                      && factRefs.Count > 0 && factRefs.All(refs.ContainsKey)
                      && quiz.Questions.All(x => TextNorm.Normalize(x.Text) != TextNorm.Normalize(text));
            if (!ok) { rejected++; continue; }

            var used = factRefs.Select(x => refs[x]).ToList();
            var optionIds = options.Select((_, i) => ((char)('a' + i)).ToString()).ToList();
            quiz.Questions.Add(new QuizQuestion
            {
                Id = Ids.Stable("q-", text),
                Text = text,
                Options = options.Select((o, i) => new QuizOption { Id = optionIds[i], Text = o }).ToList(),
                CorrectOptionId = optionIds[correct],
                Explanation = q["explanation"]!.GetValue<string>().Trim(),
                MaterialRefs = used.SelectMany(u => new[] { u.M.Id, $"{u.M.Id}/{u.F.Id}" }).Distinct().ToList(),
                SourceIds = used.SelectMany(u => u.F.SourceIds.Where(s => u.M.Sources.Any(ms => ms.Id == s))).Distinct().ToList(),
            });
        }
        if (rejected > 0) quiz.Warnings.Add($"Отброшено вопросов, не прошедших проверку (варианты, ответ или ссылки на материалы): {rejected}.");
        if (quiz.Questions.Count < req.QuestionCount)
            quiz.Warnings.Add($"Материалов хватило на {quiz.Questions.Count} из {req.QuestionCount} вопросов.");
        foreach (var w in r["warnings"]!.AsArray()) quiz.Warnings.Add("Модель: " + w!.GetValue<string>());
        quiz.Warnings = quiz.Warnings.Distinct().ToList();
        log.LogInformation("Quiz: {Count} questions from {Materials} materials", quiz.Questions.Count, materials.Count);
        return quiz;
    }

    static bool InPeriod(QuizMaterial m, QuizPeriod? p) =>
        p is null || m.StudiedAt is null || ((p.From is null || m.StudiedAt >= p.From) && (p.To is null || m.StudiedAt <= p.To));

    static void Validate(List<QuizMaterial> materials)
    {
        var errors = new Dictionary<string, string[]>();
        if (materials.Count > InputLimits.MaxMaterials) errors["materials"] = [$"Не больше {InputLimits.MaxMaterials} материалов."];
        if (materials.Any(m => string.IsNullOrWhiteSpace(m.Id))) errors["materials.id"] = ["У каждого материала нужен id."];
        if (materials.Select(m => m.Id).Distinct().Count() != materials.Count) errors["materials.id "] = ["id материалов должны быть уникальны."];
        foreach (var m in materials)
        {
            m.Facts ??= [];
            m.Sources ??= [];
            if (m.Facts.Count > InputLimits.MaxFactsPerMaterial) errors[$"materials[{m.Id}].facts"] = [$"Не больше {InputLimits.MaxFactsPerMaterial} фактов."];
            if (m.Facts.Any(f => string.IsNullOrWhiteSpace(f.Id) || string.IsNullOrWhiteSpace(f.Text)))
                errors[$"materials[{m.Id}].facts"] = ["У каждого факта нужны id и text."];
            if (m.Facts.Any(f => (f.Text?.Length ?? 0) > InputLimits.MaxTextLength))
                errors[$"materials[{m.Id}].facts.text"] = [$"Текст факта не длиннее {InputLimits.MaxTextLength} символов."];
            if (m.Facts.Select(f => f.Id).Distinct().Count() != m.Facts.Count)
                errors[$"materials[{m.Id}].facts.id"] = ["id фактов в материале должны быть уникальны."];
        }
        if (errors.Count > 0) throw new GuideValidationException("Некорректные материалы.", errors, status: 422, code: "invalid_materials");
    }
}
