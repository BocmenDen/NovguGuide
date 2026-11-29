namespace NovguGuide.Guide;

/// <summary>
/// Ошибки ядра с машинным кодом. HTTP-слой переводит их в Problem Details (RFC 9457):
/// <see cref="Status"/> — HTTP-статус, <see cref="Code"/> — стабильный код для клиента.
/// Сообщения не содержат секретов, фото, координат и пользовательского текста.
/// </summary>
public class GuideException(int status, string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    /// <summary>Ошибки по полям (для 400/422).</summary>
    public IDictionary<string, string[]>? Errors { get; init; }
}

/// <summary>Некорректный ввод: 400 (формат/диапазон), 422 (смысловая ошибка), 413, 415.</summary>
public sealed class GuideValidationException : GuideException
{
    public GuideValidationException(string message, IDictionary<string, string[]>? errors = null, int status = 400, string code = "validation_failed")
        : base(status, code, message) => Errors = errors;
}

/// <summary>Внешний сервис недоступен, перегружен, ответил мусором или не ответил вовремя.</summary>
public sealed class ProviderException : GuideException
{
    public string Provider { get; }

    private ProviderException(int status, string code, string provider, string message, Exception? inner)
        : base(status, code, message, inner) => Provider = provider;

    public static ProviderException Unavailable(string provider, string message, Exception? inner = null) =>
        new(503, "provider_unavailable", provider, message, inner);
    public static ProviderException NotConfigured(string provider, string message) =>
        new(503, "provider_not_configured", provider, message, null);
    public static ProviderException RateLimited(string provider, string message, Exception? inner = null) =>
        new(429, "provider_rate_limited", provider, message, inner);
    public static ProviderException Timeout(string provider, string message, Exception? inner = null) =>
        new(504, "provider_timeout", provider, message, inner);
    public static ProviderException BadResponse(string provider, string message, Exception? inner = null) =>
        new(502, "provider_bad_response", provider, message, inner);
}
