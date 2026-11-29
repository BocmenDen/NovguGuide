namespace NovguGuide.Guide;

/// <summary>Режим работы. Mock включается только явно (Guide:Mode=Mock); по умолчанию Real.</summary>
public enum GuideMode { Real, Mock }

/// <summary>Конфигурация сервиса (секция <c>Guide</c>). Ключи — только из конфигурации/переменных окружения.</summary>
public sealed class GuideOptions
{
    public GuideMode Mode { get; set; } = GuideMode.Real;
    public LimitsOptions Limits { get; set; } = new();
    public ResearchOptions Research { get; set; } = new();
    public LlmSettings Llm { get; set; } = new();
    public YandexSettings Yandex { get; set; } = new();
    public OnnxSettings Onnx { get; set; } = new();
    public CatalogSettings Catalog { get; set; } = new();
    public SourcesSettings Sources { get; set; } = new();
    public ImagesSettings Images { get; set; } = new();
    public RoutingSettings Routing { get; set; } = new();
    public RecognitionSettings Recognition { get; set; } = new();
    public MockSettings Mock { get; set; } = new();
    public MockLlmSettings MockLlm { get; set; } = new();
    public DiagnosticsSettings Diagnostics { get; set; } = new();
    public QualitySettings Quality { get; set; } = new();
    /// <summary>
    /// User-Agent для бесплатных открытых API (Wikipedia, OSM, PastVu): правила Wikimedia требуют контакт — адрес сайта,
    /// без персональных данных. Без контакта Wikimedia ограничивает запросы (429).
    /// </summary>
    public string UserAgent { get; set; } = "NovguGuide-AIGuide/1.0 (https://aiguide.bocmenden.ru)";
    /// <summary>Исходящий прокси для открытых источников (Tavily, Wikimedia, PastVu); пусто — напрямую.</summary>
    public Providers.ProxySettings Proxy { get; set; } = new();
}

public sealed class LimitsOptions
{
    public long MaxPhotoBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxPhotoMegapixels { get; set; } = 50;
    /// <summary>Длинная сторона фото после перекодирования перед отправкой во внешний сервис.</summary>
    public int PhotoMaxSide { get; set; } = 1600;
    public int RequestTimeoutSeconds { get; set; } = 180;
    /// <summary>Запросов в минуту с одного адреса (0 — без ограничения).</summary>
    public int RequestsPerMinute { get; set; } = 60;
    /// <summary>Радиус геокандидатов при распознавании.</summary>
    public int RecognitionRadiusMeters { get; set; } = 700;
}

/// <summary>Сбор и разбор источников (секция <c>Guide:Research</c>).</summary>
public sealed class ResearchOptions
{
    /// <summary>Сколько источников объекта разбирается (после удаления дублей по URL).</summary>
    public int MaxSources { get; set; } = 6;
    /// <summary>Размер куска текста для одного вызова выписки фактов, символов.</summary>
    public int ChunkChars { get; set; } = 6000;
    /// <summary>Перекрытие соседних кусков, символов (факт на границе не теряется).</summary>
    public int ChunkOverlap { get; set; } = 300;
    /// <summary>Сколько часов кешировать сведения об объекте (результат выписки и сведения; 0 — не кешировать).</summary>
    public double CacheHours { get; set; } = 24;
}

public sealed class LlmRoleSettings
{
    public string? Model { get; set; }
    /// <summary>Запасные модели роли (по порядку); null — общие <c>Llm:FallbackModels</c>.</summary>
    public List<string>? FallbackModels { get; set; }
    public double Temperature { get; set; } = 0.2;
    public int MaxOutputTokens { get; set; } = 4000;
    public int TimeoutSeconds { get; set; } = 90;
}

public sealed class LlmSettings
{
    /// <summary>OpenAI-compatible base URL (…/v1), без /chat/completions.</summary>
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public List<string> FallbackModels { get; set; } = [];
    /// <summary>Глобальный лимит одновременных вызовов модели на весь сервер (1 — строго последовательно).</summary>
    public int MaxParallelCalls { get; set; } = 4;
    /// <summary>Лимит одновременных вызовов модели в рамках одного HTTP-запроса.</summary>
    public int MaxParallelPerRequest { get; set; } = 4;
    /// <summary>Повторов при временных ошибках (429/502/503/504) на запрос.</summary>
    public int MaxTransientAttempts { get; set; } = 3;
    public int MaxRetryDelaySeconds { get; set; } = 15;
    /// <summary>Минимальная пауза перед повтором после 429/5xx (тесты эмулятора ставят 0).</summary>
    public double MinRetryDelaySeconds { get; set; } = 2;
    /// <summary><c>Tools</c> (по умолчанию) или <c>JsonSchema</c> — <c>response_format</c> со схемой роли (Ollama, vLLM).</summary>
    public Sdk.StructuredOutputMode StructuredOutput { get; set; } = Sdk.StructuredOutputMode.Tools;
    /// <summary>Настройки ролей по имени <see cref="Providers.LlmRole"/>; пропущенные поля — значения по умолчанию.</summary>
    public Dictionary<string, LlmRoleSettings> Roles { get; set; } = [];

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Model);

    public LlmRoleSettings For(Providers.LlmRole role) =>
        Roles.TryGetValue(role.ToString(), out var r) ? r : DefaultFor(role);

    public static LlmRoleSettings DefaultFor(Providers.LlmRole role) => role switch
    {
        Providers.LlmRole.ResearchExtractor => new() { Temperature = 0, MaxOutputTokens = 4000, TimeoutSeconds = 90 },
        Providers.LlmRole.FactConsolidator => new() { Temperature = 0, MaxOutputTokens = 3000, TimeoutSeconds = 90 },
        Providers.LlmRole.CardOutliner => new() { Temperature = 0.2, MaxOutputTokens = 2000, TimeoutSeconds = 60 },
        Providers.LlmRole.FactVerifier => new() { Temperature = 0, MaxOutputTokens = 2000, TimeoutSeconds = 60 },
        Providers.LlmRole.PersonalizedNarrator => new() { Temperature = 0.4, MaxOutputTokens = 6000, TimeoutSeconds = 120 },
        Providers.LlmRole.QuizAuthor => new() { Temperature = 0.3, MaxOutputTokens = 4000, TimeoutSeconds = 90 },
        Providers.LlmRole.TextJudge => new() { Temperature = 0, MaxOutputTokens = 1500, TimeoutSeconds = 60 },
        _ => new() { Temperature = 0.1, MaxOutputTokens = 2000, TimeoutSeconds = 60 },
    };
}

public sealed class YandexSettings
{
    public string ApiKey { get; set; } = "";
    public string FolderId { get; set; } = "";
    public string BaseUrl { get; set; } = "https://searchapi.api.cloud.yandex.net/v2";
    /// <summary>Платные запросы (поиск по картинке ~915 ₽/1000, веб-поиск) разрешены только при true.</summary>
    public bool AllowPaidRequests { get; set; }
    public bool UseImageSearch { get; set; } = true;
    public bool UseWebSearch { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(FolderId);
}

/// <summary>Офлайн-модель DINOv2-small INT8 (эталоны 6 объектов Великого Новгорода).</summary>
public sealed class OnnxSettings
{
    public bool Enabled { get; set; }
    public string ModelPath { get; set; } = "";
    public string ReferencesPath { get; set; } = "";
    /// <summary>Класс модели → ID объекта каталога (например sophia → osm:way/...).</summary>
    public Dictionary<string, string> ClassToObjectId { get; set; } = [];
}

public sealed class CatalogSettings
{
    /// <summary>overpass (OpenStreetMap) или none.</summary>
    public string Provider { get; set; } = "overpass";
    public string OverpassUrl { get; set; } = "https://overpass-api.de/api/interpreter";
    /// <summary>Зеркала Overpass на случай 502/504/таймаута основного (бесплатные публичные инстансы).</summary>
    /// <summary>Пауза перед вторым кругом по серверам Overpass, с (0 — без паузы, для тестов).</summary>
    public int OverpassRetryDelaySeconds { get; set; } = 5;
    public List<string> OverpassMirrors { get; set; } = ["https://maps.mail.ru/osm/tools/overpass/api/interpreter", "https://overpass.private.coffee/api/interpreter"];
    public string NominatimUrl { get; set; } = "https://nominatim.openstreetmap.org";
    public int TimeoutSeconds { get; set; } = 25;
    /// <summary>Папка дискового кэша ответов Overpass (приёмка, офлайн-повторы); пусто — только память.</summary>
    public string CacheDir { get; set; } = "";
    /// <summary>Радиус каталога города вокруг Routing:Center, м: загружается целиком один раз (0 — выключено, запрос на каждую точку).</summary>
    public int CityRadiusMeters { get; set; } = 0;
    /// <summary>Таймаут загрузки каталога города, с (запрос тяжелее обычного).</summary>
    public int CityTimeoutSeconds { get; set; } = 180;
}

public sealed class SourcesSettings
{
    public bool Wikipedia { get; set; } = true;
    public bool Wikidata { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 20;
    /// <summary>
    /// Получать текст страниц, для которых провайдер дал только URL, простой очисткой HTML. TODO: заменить сервисом
    /// готового текста сайтов пользователя (нужны его URL и ключ).
    /// </summary>
    public bool HtmlTextFallback { get; set; } = true;
}

public sealed class ImagesSettings
{
    public bool PastVu { get; set; } = true;
    public string PastVuUrl { get; set; } = "https://api.pastvu.com/api2";
    public bool WikimediaCommons { get; set; } = true;
    /// <summary>none или mock. Реальный генератор не подключён (нужно отдельное подтверждение).</summary>
    public string ReconstructionProvider { get; set; } = "none";
    public int TimeoutSeconds { get; set; } = 20;
}

public sealed class RoutingSettings
{
    /// <summary>
    /// Сколько ждать матрицу времён OSRM /table, с. Публичный сервер отвечает на неё от 0,3 до 10 с (его троттлят), а на /route — 0,2 с.
    /// Не дождались — планируем по прямой × 1,3, а ноги и итог всё равно считаем по /route: ответ не ждёт самый медленный вызов.
    /// </summary>
    public double TableTimeoutSeconds { get; set; } = 1.2;
    /// <summary>osrm (профиль foot) или none.</summary>
    public string Provider { get; set; } = "osrm";
    /// <summary>OSRM с пешеходным профилем. Публичный сервер FOSSGIS: https://routing.openstreetmap.de/routed-foot</summary>
    public string OsrmBaseUrl { get; set; } = "https://routing.openstreetmap.de/routed-foot";
    public string OsrmBikeUrl { get; set; } = "https://routing.openstreetmap.de/routed-bike";
    public string OsrmCarUrl { get; set; } = "https://routing.openstreetmap.de/routed-car";
    /// <summary>Куда вести путь A→B, если он не кольцо (центр города; по умолчанию — Новгородский кремль).</summary>
    /// <summary>Сколько ждать расчёта варианта на машине для разреженного района, с (он дополнение к ответу).</summary>
    public int AlternativeTimeoutSeconds { get; set; } = 25;
    public double CenterLatitude { get; set; } = 58.5215;
    public double CenterLongitude { get; set; } = 31.2755;
    /// <summary>Если геосервис недоступен: true — оценка по прямой со статусом approximate, false — unavailable.</summary>
    public bool AllowApproximateFallback { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 20;
}

public sealed class RecognitionSettings
{
    /// <summary>Уточнять неоднозначные случаи ролью RecognitionResolver (только по тексту выдачи, фото модели не передаётся).</summary>
    public bool UseLlmResolver { get; set; } = true;
    /// <summary>Во сколько раз лучший кандидат должен опережать второго, чтобы считаться распознанным.</summary>
    public double RecognizedMargin { get; set; } = 1.6;
    public int MaxCandidates { get; set; } = 3;
}

/// <summary>Переключатели mock-режима (для проверки деградации).</summary>
/// <summary>
/// Эмуляция нестабильного OpenAI-совместимого провайдера в mock-режиме (<c>Guide:MockLlm</c>). Ответы — записанные
/// fixtures, задержки и сбои — псевдослучайные (по <see cref="Seed"/>), сеть не используется. Реальный провайдер не вызывается.
/// </summary>
public sealed class MockLlmSettings
{
    /// <summary>Пропускать mock-ответы через настоящий HTTP-адаптер (повторы, запасные модели, исправление JSON).
    /// Включается и автоматически, если задана задержка или доля сбоев.</summary>
    public bool Http { get; set; }
    public int LatencyMsMin { get; set; }
    public int LatencyMsMax { get; set; }
    /// <summary>Доля ответов «шлюз не дождался модели» (HTTP 504 через <see cref="LatencyMsMax"/>).</summary>
    public double TimeoutRate { get; set; }
    /// <summary>Доля HTTP 429 (быстрый отказ).</summary>
    public double Rate429 { get; set; }
    /// <summary>Доля HTTP 503 (без routes_exhausted: повтор той же модели).</summary>
    public double Rate5xx { get; set; }
    /// <summary>Доля ответов 200 с обрезанным JSON в аргументах функции.</summary>
    public double InvalidJsonRate { get; set; }
    public int Seed { get; set; } = 1;

    public bool UsesHttp => Http || LatencyMsMax > 0 || TimeoutRate > 0 || Rate429 > 0 || Rate5xx > 0 || InvalidJsonRate > 0;
}

/// <summary>Подробный блок <c>diagnostics</c> в ответах API (иначе — только по <c>?diagnostics=true</c>).</summary>
public sealed class DiagnosticsSettings
{
    public bool Enabled { get; set; }
}

public sealed class MockSettings
{
    /// <summary>
    /// Mock-данные (каталог, источники, тексты), но настоящая модель из <c>Guide:Llm</c> — только локальная:
    /// адрес обязан быть loopback (например, Ollama <c>http://localhost:11434/v1</c>), иначе сервер не стартует.
    /// </summary>
    public bool LocalLlm { get; set; }
    /// <summary>false — mock-геосервис «недоступен» (маршрут со статусом approximate/unavailable).</summary>
    public bool RoutingAvailable { get; set; } = true;
    /// <summary>Подключить mock-генератор реконструкций (результат помечен как гипотетический и DEMO).</summary>
    public bool Reconstruction { get; set; } = true;
}

/// <summary>§3 плана: контроль качества текста карточки.</summary>
public sealed class QualitySettings
{
    /// <summary>LLM-судья по рубрике 1–5 (один вызов на карточку).</summary>
    public bool Judge { get; set; } = true;
    /// <summary>Порог: оценка ниже по любому пункту — один повтор написания с замечаниями.</summary>
    public int MinScore { get; set; } = 4;
    /// <summary>После повтора оценить ещё раз (в карточке — итоговые оценки).</summary>
    public bool RejudgeAfterRewrite { get; set; } = true;
}
