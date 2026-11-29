using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Core.Models;
using NovguGuide.Core.Tools;

namespace NovguGuide.Core.Services;

/// <summary>
/// Клиент OpenAI-совместимого Chat Completions API (Yandex AI Studio, Ollama Cloud и т. п.)
/// без SDK — «голые» HTTP-запросы, чтобы было видно, что уходит в модель.
///
/// Схема: модель получает инструменты поиска (web_search, wiki_*, fetch_url) и инструмент
/// submit_card, параметры которого — JSON-схема карточки. Структурированный вывод = вызов submit_card.
/// </summary>
public sealed partial class LlmService(HttpClient http, GuideOptions options, OpenSourceTools tools)
{
    public const string SystemPrompt = """
        Ты — увлечённый экскурсовод по Великому Новгороду. Пользователь стоит перед историческим объектом
        и сфотографировал его. Расскажи о нём так, чтобы было интересно дочитать, — но ТОЛЬКО по открытым источникам.

        Порядок работы:
        1. По данным распознавания (заголовки страниц с похожими фото, координаты) определи объект.
        2. Найди информацию инструментами: wiki_search и wiki_page, затем web_search
           (сайты музеев, энциклопедии, краеведы). Ищи не только даты, но и истории про людей,
           войну, реставрацию, необычные детали. Сделай 2–5 вызовов, не больше нужного.
        3. Вызови submit_card с итоговой карточкой.

        Как подать материал (стиль и длину задаёт пользователь — см. его сообщение):
        - Главное — story: СВЯЗНЫЙ РАССКАЗ, а не набор фактов. Построй сюжет:
          крючок → как и зачем объект появился → главный поворот его судьбы (люди, беды, спасение)
          → что человек видит перед собой сегодня. Абзацы связывай переходами («Но через сто лет…»),
          абзацы разделяй пустой строкой. Факты вплетай в сюжет, не перечисляй.
        - hook — 1–2 предложения-крючок. Только достоверный факт; легенды в hook не используй.
        - sections — короткие врезки (2–3 предложения) о том, что НЕ вошло в story: необычная деталь,
          человек, легенда. Темы выбери сам. kind: history | architecture | people | war | legend | detail | today.
        - Предания и легенды — только врезками kind=legend; в тексте прямо скажи, что это легенда.
        - look_closer — 2–4 подсказки, что найти глазами прямо сейчас, стоя перед объектом.
        - eras — 3–5 снимков из списка исторических фото PastVu (только photo_id из списка!), чтобы
          показать объект в разные эпохи; caption — 1 предложение, что видно и что изменилось.
          Если в списке нет снимков этого объекта — оставь eras пустым.
        - quiz — один вопрос посетителю с ответом, по материалу карточки.

        Правила:
        - Не выдумывай. Каждое утверждение — из прочитанного источника; спорное помечай («по одной из версий…»).
        - В sources — только реально открытые тобой страницы (title + url).
        - Пиши по-русски, без канцелярита, обращайся к читателю на «вы».
        - Если объект определить не удалось, верни карточку с confidence ниже 0.3 и объясни в short_summary.
        """;

    /// <summary>Этап map: извлечь факты из ОДНОГО источника.</summary>
    public const string ExtractPrompt = """
        Ты — внимательный исследователь-фактчекер. Тебе дан текст ОДНОГО источника.
        Выпиши из него факты об указанном объекте и вызови submit_facts.

        Правила:
        - Только то, что прямо написано в этом тексте. Ничего не добавляй от себя и из своей памяти.
        - Один факт — одно законченное предложение с конкретикой: кто, когда, сколько, почему.
        - Предпочитай живые детали (люди, события, необычные подробности) общим словам.
        - Каждый факт обязан содержать конкретику: имя, число, дату, предмет или место (что именно, где именно).
        - Пропускай пустые общие фразы: «является одним из значимых памятников», «сильно пострадал»
          (без подробностей — как и что), «был заказчиком строительства» (если это уже есть), «имеет большое значение».
        - Предания, легенды, «по преданию», «говорят» — is_legend = true.
        - Не больше 15 фактов. Если об объекте в тексте ничего нет — верни пустой список.
        """;

    /// <summary>Этап reduce: один рассказ из фактов нескольких источников.</summary>
    public const string ComposePrompt = """
        Ты — увлечённый экскурсовод по Великому Новгороду. Пользователь стоит перед историческим объектом.
        Тебе даны факты, заранее извлечённые из нескольких источников; у каждого факта — номер источника [S1], [S2]…
        Собери из них карточку и вызови submit_card.

        Как подать материал (стиль и длину задаёт пользователь — см. его сообщение):
        - Главное — story: СВЯЗНЫЙ РАССКАЗ, а не набор фактов. Построй сюжет:
          крючок → как и зачем объект появился → главный поворот его судьбы (люди, беды, спасение)
          → что человек видит перед собой сегодня. Абзацы связывай переходами («Но через сто лет…»),
          абзацы разделяй пустой строкой. Факты вплетай в сюжет, не перечисляй.
        - hook — 1–2 предложения-крючок. Только достоверный факт; легенды в hook не используй.
        - sections — врезки (2–4 предложения) о том, что НЕ вошло в story: необычная деталь,
          человек, легенда. kind: history | architecture | people | war | legend | detail | today.
          В каждой врезке — минимум одна конкретная деталь из фактов (имя, число, предмет, что видно глазами)
          и объяснение «почему это интересно». Не хватает фактов на врезку — НЕ делай её:
          две сильные врезки лучше пяти пустых. Не повторяй в врезке то, что уже сказано в story.
        - Легенды (факты с пометкой «легенда») — только врезками kind=legend; в тексте прямо скажи, что это легенда.
        - look_closer — 2–4 подсказки, что найти глазами прямо сейчас, стоя перед объектом.
        - eras — 3–5 снимков из списка исторических фото PastVu (только photo_id из списка!);
          caption — 1 предложение, что видно и что изменилось. Нет снимков этого объекта — eras пустой.
        - quiz — один вопрос посетителю с ответом, по материалу карточки.

        Правила:
        - Используй ТОЛЬКО переданные факты. Ничего не добавляй из своей памяти.
        - ТОЧНОСТЬ ВАЖНЕЕ КРАСОТЫ. Год, имя и событие бери только из ОДНОЙ строки факта — не переноси
          дату или имя из одного факта в другое событие и не склеивай факты разных эпох в одно предложение.
        - Не придумывай причинно-следственных связей, которых нет в фактах («во время штурма…», «из-за…»).
        - Хронология: события в story — в порядке лет; не называй событие XIX века «послевоенным» и т. п.
        - Имена и фамилии пиши ровно так, как в фактах.
        - Если источники расходятся (разные годы, имена) — скажи об этом («по одним данным…, по другим…»).
        - Факты, подтверждённые несколькими источниками, надёжнее — опирайся на них в первую очередь.
        - Номера источников [S1] в текст карточки не вставляй.
        - Пиши по-русски, без канцелярита, обращайся к читателю на «вы».
        - Запрещены пустые фразы: «является одним из наиболее значимых», «имеет большое значение»,
          «сильно пострадал» без подробностей, «уникальный памятник», «по сей день радует».
        - Не начинай предложения подряд с года («В 1151 году… В 1893 году…») — это летопись, а не рассказ.
        """;

    /// <summary>Журнал шагов (для отладки и для демонстрации студентам).</summary>
    public event Action<string>? Log;

    public async Task<MonumentCard> BuildCardAsync(RecognitionResult recognition, GeoPoint? location,
        IReadOnlyList<HistoricalPhoto> historicalPhotos, StoryOptions? story = null, CancellationToken ct = default)
    {
        story ??= StoryOptions.Default;
        var user = new StringBuilder();
        user.AppendLine(recognition.ToPromptText());
        user.AppendLine(location is null ? "Координаты пользователя неизвестны." : $"Координаты пользователя: {location}.");
        user.AppendLine();
        if (historicalPhotos.Count == 0)
            user.AppendLine("Исторических фото PastVu рядом не найдено — eras оставь пустым.");
        else
        {
            user.AppendLine("Исторические фото PastVu рядом с объектом (photo_id | год | название | расстояние):");
            foreach (var p in historicalPhotos)
                user.AppendLine($"{p.Cid} | {p.YearText} | {p.Title} | {(p.DistanceKm ?? 0) * 1000:F0} м");
        }
        user.AppendLine();
        user.AppendLine($"Стиль рассказа: «{story.Style.Title}». {story.Style.Prompt}");
        user.AppendLine($"Длина story: около {story.Detail.Words} слов (≈ {story.Detail.Title} чтения). " +
                        $"Врезок sections: {story.Detail.Sections}.");
        user.AppendLine("Подготовь карточку объекта.");

        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
            new JsonObject { ["role"] = "user", ["content"] = user.ToString() },
        };

        var toolDefs = OpenSourceTools.Definitions();
        toolDefs.Add(SubmitCardTool());

        for (int step = 0; step < options.LlmMaxSteps; step++)
        {
            bool last = step == options.LlmMaxSteps - 1;
            var message = await ChatAsync(messages, toolDefs, last ? "submit_card" : null, ct);
            messages.Add(message.DeepClone());

            var calls = message["tool_calls"]?.AsArray();
            if (calls is null || calls.Count == 0)
            {
                // Модель ответила текстом. Пробуем вытащить JSON, иначе просим вызвать submit_card.
                var text = message["content"]?.GetValue<string>() ?? "";
                if (TryParseCard(text, out var fromText)) return fromText!;
                Log?.Invoke("Модель ответила текстом без submit_card — просим оформить карточку.");
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = "Оформи ответ вызовом функции submit_card." });
                continue;
            }

            foreach (var call in calls)
            {
                var id = call!["id"]?.GetValue<string>() ?? "";
                var name = call["function"]!["name"]!.GetValue<string>();
                var args = call["function"]!["arguments"]?.ToString() ?? "{}";

                if (name == "submit_card")
                {
                    if (TryParseCard(args, out var card)) return card!;
                    Log?.Invoke("submit_card: невалидный JSON, просим исправить.");
                    messages.Add(ToolResult(id, "Ошибка: аргументы не соответствуют схеме, повтори submit_card."));
                    continue;
                }

                Log?.Invoke($"→ {name}({args})");
                var result = await tools.InvokeAsync(name, args, ct);
                Log?.Invoke($"← {result.Length} символов");
                messages.Add(ToolResult(id, result));
            }
        }
        throw new InvalidOperationException("Модель не вернула карточку за отведённое число шагов.");
    }

    /// <summary>
    /// Один запрос с обязательной функцией — для этапов map/reduce: модель должна вернуть JSON по схеме.
    /// Если модель всё же ответила текстом, пытаемся вытащить JSON из текста; иначе повторяем.
    /// </summary>
    public async Task<JsonObject> CallToolAsync(string system, string user, JsonObject tool, CancellationToken ct, double temperature = 0.2)
    {
        var name = tool["function"]!["name"]!.GetValue<string>();
        var toolDefs = new JsonArray(tool.DeepClone());
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var messages = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user },
            };
            var msg = await ChatAsync(messages, toolDefs, name, ct, temperature);
            var args = msg["tool_calls"]?[0]?["function"]?["arguments"]?.ToString()
                       ?? msg["content"]?.GetValue<string>() ?? "";
            var m = JsonBlockRe().Match(args);
            if (m.Success)
            {
                try { return JsonNode.Parse(m.Value)!.AsObject(); }
                catch (JsonException) { /* повторим */ }
            }
            Log?.Invoke($"{name}: ответ не по схеме, повтор.");
        }
        throw new InvalidOperationException($"Модель не вернула {name}.");
    }

    // Основная модель + запасные. «Больная» модель (503) пропускается до перезапуска; таймаут — только для одного запроса.
    private List<string> Models => [options.LlmModel, .. options.LlmFallbackModels.Where(m => !string.IsNullOrWhiteSpace(m))];
    // static: рабочая модель запоминается на всю сессию приложения — следующая карточка не тратит минуты на «больные» модели.
    private static int _modelIndex;
    public string CurrentModel => Models[Math.Min(_modelIndex, Models.Count - 1)];

    /// <summary>Лимит длины ответа модели (токены).</summary>
    public int MaxTokens { get; set; } = 6000;

    /// <summary>Сколько раз пробуем запрос при 429/502/503 (бесплатные маршруты часто заняты).</summary>
    public int MaxAttempts { get; set; } = 6;

    /// <summary>Сколько раз пробовать при полном отсутствии ответа (обрыв сети, DNS).</summary>
    public int NetworkAttempts { get; set; } = 3;

    // Один запрос к LLM за раз на всё приложение: шлюз держит очередь на IP,
    // и параллельные запросы к бесплатному маршруту только чаще получают 503.
    private static readonly SemaphoreSlim Gate = new(1);

    private static TimeSpan? RetryAfterFromBody(string body)
    {
        try
        {
            var s = JsonNode.Parse(body)?["error"]?["retry_after"]?.GetValue<double>();
            return s is > 0 ? TimeSpan.FromSeconds(s.Value) : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>gpt-oss по умолчанию долго «думает» и не укладывается в минуту шлюза — просим рассуждать кратко.</summary>
    private static void SetReasoning(JsonObject body, string model)
    {
        if (model.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase)) body["reasoning_effort"] = "low";
        else body.Remove("reasoning_effort");
    }

    private async Task<JsonObject> ChatAsync(JsonArray messages, JsonArray toolDefs, string? forceTool, CancellationToken ct,
        double temperature = 0.2)
    {
        await Gate.WaitAsync(ct);
        try { return await ChatOnceAsync(messages, toolDefs, forceTool, ct, temperature); }
        finally { Gate.Release(); }
    }

    private async Task<JsonObject> ChatOnceAsync(JsonArray messages, JsonArray toolDefs, string? forceTool, CancellationToken ct,
        double temperature = 0.2)
    {
        // idx — модель для ЭТОГО запроса. Таймаут (502) меняет только её; «больная» модель (503 routes_exhausted)
        // меняет и _modelIndex — тогда следующие запросы сразу идут на рабочую.
        int idx = Math.Min(_modelIndex, Models.Count - 1);
        var body = new JsonObject
        {
            ["model"] = Models[idx],
            ["messages"] = messages.DeepClone(),
            ["tools"] = toolDefs.DeepClone(),
            ["temperature"] = temperature,
            // Явно: у части бесплатных маршрутов (Workers AI) по умолчанию всего 256 токенов ответа —
            // карточка/факты обрезаются и не разбираются.
            ["max_tokens"] = MaxTokens,
            ["tool_choice"] = forceTool is not null
                ? new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = forceTool } }
                : "auto",
        };
        SetReasoning(body, Models[idx]);

        var url = options.LlmBaseUrl.TrimEnd('/') + "/chat/completions";
        string text;
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.LlmApiKey);
            if (url.Contains("yandex", StringComparison.OrdinalIgnoreCase) && options.YandexFolderId.Length > 0)
                req.Headers.Add("OpenAI-Project", options.YandexFolderId);
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(req, ct);
                text = await resp.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException { StatusCode: null } or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // Нет ответа вообще: обрыв сети, DNS, таймаут HttpClient. Короткая пауза и повтор;
                // если сеть так и не появилась — честно говорим, что это связь, а не перегрузка модели.
                bool timeout = ex is TaskCanceledException;
                if (timeout && idx < Models.Count - 1)
                {
                    Log?.Invoke($"Модель {Models[idx]} не ответила вовремя — этот шаг делает {Models[idx + 1]}");
                    idx++;
                    body["model"] = Models[idx];
                    SetReasoning(body, Models[idx]);
                    attempt--;
                    continue;
                }
                if (attempt < NetworkAttempts)
                {
                    var pause = TimeSpan.FromSeconds(3 * attempt);
                    Log?.Invoke($"Нет связи с LLM-шлюзом ({ex.Message}), повтор через {pause.TotalSeconds:F0} с (попытка {attempt + 1}/{NetworkAttempts})");
                    await Task.Delay(pause, ct);
                    continue;
                }
                throw new LlmUnavailableException(timeout
                    ? "LLM-шлюз не отвечает (таймаут) ни на одной модели."
                    : $"Нет связи с LLM-шлюзом ({new Uri(url).Host}): {ex.Message}. Проверьте интернет и адрес LLM в настройках.",
                    network: !timeout, ex);
            }
            using var _ = resp;
            if (resp.IsSuccessStatusCode) break;

            // 429/503 — бесплатный маршрут занят (шлюз пишет retry_after в теле), 502 — провайдер не ответил.
            // Ждём столько, сколько просит шлюз (не дольше 2 мин), и повторяем — до MaxAttempts раз.
            int code = (int)resp.StatusCode;
            // Маршрут модели «нездоров» на шлюзе — ждать бессмысленно, сразу берём запасную модель.
            // То же при 502 (таймаут провайдера): каждый такой ответ — минута ожидания, повторять дорого.
            bool sick = code == 503 && text.Contains("routes_exhausted");
            if ((sick || code == 502) && idx < Models.Count - 1)
            {
                var from = Models[idx];
                idx++;
                if (sick) _modelIndex = Math.Max(_modelIndex, idx);
                body["model"] = Models[idx];
                SetReasoning(body, Models[idx]);
                Log?.Invoke(code == 502
                    ? $"Модель {from} не ответила вовремя — этот шаг делает {Models[idx]}"
                    : $"Модель {from} сейчас недоступна на шлюзе — переключаюсь на {Models[idx]}");
                attempt--;
                continue;
            }
            if ((code == 429 || code == 502 || code == 503) && attempt < MaxAttempts)
            {
                var wait = RetryAfterFromBody(text) ?? resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * attempt);
                if (wait < TimeSpan.FromSeconds(2)) wait = TimeSpan.FromSeconds(2);
                if (wait > TimeSpan.FromSeconds(120)) wait = TimeSpan.FromSeconds(120);
                Log?.Invoke(code == 502
                    ? $"Модель не ответила, повтор через {wait.TotalSeconds:F0} с (попытка {attempt + 1}/{MaxAttempts})"
                    : $"Бесплатная модель занята, жду {wait.TotalSeconds:F0} с (попытка {attempt + 1}/{MaxAttempts})");
                await Task.Delay(wait, ct);
                continue;
            }
            if (code is 429 or 502 or 503)
                throw new LlmUnavailableException($"Бесплатная LLM сейчас перегружена (HTTP {code}). Попробуйте через пару минут.", network: false);
            throw new HttpRequestException($"LLM {code}: {(text.Length > 300 ? text[..300] : text)}");
        }

        var msg = JsonNode.Parse(text)?["choices"]?[0]?["message"]?.AsObject()
                  ?? throw new InvalidOperationException("LLM: нет choices[0].message: " + text);
        // Некоторые провайдеры возвращают content=null вместе с tool_calls — это нормально.
        msg["role"] ??= "assistant";
        // …но некоторые маршруты (например, Workers AI) не принимают null обратно в истории — подставляем "".
        msg["content"] ??= "";
        // Служебные поля провайдера (reasoning и т. п.) в историю не возвращаем.
        foreach (var extra in msg.Select(p => p.Key).Where(k => k is not ("role" or "content" or "tool_calls")).ToList())
            msg.Remove(extra);
        return msg;
    }

    private static JsonObject ToolResult(string id, string content) =>
        new() { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = content };

    public static bool TryParseCard(string text, out MonumentCard? card)
    {
        card = null;
        var m = JsonBlockRe().Match(text);
        if (!m.Success) return false;
        try
        {
            card = JsonSerializer.Deserialize<MonumentCard>(m.Value);
            return card is not null && !string.IsNullOrWhiteSpace(card.Name);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Инструмент для структурированного вывода: его параметры — схема карточки.</summary>
    public static JsonObject SubmitCardTool()
    {
        static JsonObject S(string d) => new() { ["type"] = "string", ["description"] = d };
        static JsonObject A(string d) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = d };
        static JsonObject Obj(JsonObject props, params string[] required) => new()
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        };
        static JsonObject Arr(string d, JsonObject item) => new() { ["type"] = "array", ["description"] = d, ["items"] = item };

        var kinds = new JsonArray("history", "architecture", "people", "war", "legend", "detail", "today");
        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "submit_card",
                ["description"] = "Отправить итоговую карточку объекта. Вызывать один раз в конце.",
                ["parameters"] = Obj(new JsonObject
                {
                    ["name"] = S("Официальное название объекта"),
                    ["hook"] = S("1–2 предложения-крючок: самое удивительное"),
                    ["short_summary"] = S("1–2 предложения: что это"),
                    ["dating"] = S("Датировка: годы постройки/создания"),
                    ["story"] = S("Главный связный рассказ в заданном стиле и длине; абзацы через пустую строку"),
                    ["sections"] = Arr("Короткие врезки о том, что не вошло в story", Obj(new JsonObject
                    {
                        ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = kinds },
                        ["title"] = S("Короткий живой заголовок"),
                        ["text"] = S("2–3 предложения с конкретикой"),
                    }, "kind", "title", "text")),
                    ["look_closer"] = A("2–4 подсказки: что найти глазами на месте"),
                    ["eras"] = Arr("3–5 исторических снимков из списка PastVu", Obj(new JsonObject
                    {
                        ["photo_id"] = new JsonObject { ["type"] = "integer", ["description"] = "photo_id из списка PastVu" },
                        ["caption"] = S("Что видно на снимке и что изменилось"),
                    }, "photo_id", "caption")),
                    ["quiz"] = Obj(new JsonObject { ["question"] = S("Вопрос посетителю"), ["answer"] = S("Ответ") }, "question", "answer"),
                    ["sources"] = Arr("Использованные источники", Obj(new JsonObject { ["title"] = S("Название"), ["url"] = S("Адрес") }, "title", "url")),
                    ["confidence"] = new JsonObject { ["type"] = "number", ["description"] = "Уверенность в определении объекта 0..1" },
                }, "name", "hook", "short_summary", "dating", "story", "sections", "look_closer", "eras", "quiz", "sources", "confidence"),
            },
        };
    }

    [GeneratedRegex(@"\{[\s\S]*\}")]
    private static partial Regex JsonBlockRe();
}

/// <summary>LLM недоступна: нет связи со шлюзом (<see cref="Network"/>) или бесплатные модели перегружены.</summary>
public sealed class LlmUnavailableException(string message, bool network, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>true — проблема связи (сеть, DNS, адрес), false — шлюз ответил, но модели перегружены.</summary>
    public bool Network { get; } = network;
}
