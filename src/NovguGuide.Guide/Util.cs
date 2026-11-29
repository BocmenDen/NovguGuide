using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide;

public static class Geo
{
    /// <summary>Расстояние по большому кругу, м (НЕ пешеходное).</summary>
    public static double DistanceMeters(GeoPoint a, GeoPoint b)
    {
        static double R(double d) => d * Math.PI / 180;
        double h = Math.Pow(Math.Sin(R(b.Latitude - a.Latitude) / 2), 2) +
                   Math.Cos(R(a.Latitude)) * Math.Cos(R(b.Latitude)) * Math.Pow(Math.Sin(R(b.Longitude - a.Longitude) / 2), 2);
        return 2 * 6371000 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public static bool IsValid(GeoPoint? p) =>
        p is not null && double.IsFinite(p.Latitude) && double.IsFinite(p.Longitude) &&
        p.Latitude is >= -90 and <= 90 && p.Longitude is >= -180 and <= 180;

    /// <summary>Средняя скорость пешехода для оценок approximate, м/с (≈ 4,5 км/ч).</summary>
    public const double WalkingSpeed = 1.25;
    /// <summary>Коэффициент извилистости улиц для приблизительной оценки по прямой.</summary>
    public const double DetourFactor = 1.3;
}

public static class Ids
{
    /// <summary>Детерминированный короткий ID из частей (одинаковый вход — одинаковый ID между запросами и рестартами).</summary>
    public static string Stable(string prefix, params string?[] parts)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u001f", parts.Select(p => p ?? ""))));
        return prefix + Convert.ToHexString(bytes, 0, 6).ToLowerInvariant();
    }
}

public static class TextNorm
{
    /// <summary>Нормализация названия для сравнения: нижний регистр, ё→е, без кавычек и пунктуации.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant().Replace('ё', 'е'))
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Совпадение запроса с названием: все слова запроса (по префиксу ≥ 4 букв или целиком) есть в названии.</summary>
    public static double MatchScore(string query, string name)
    {
        var q = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var n = Normalize(name);
        if (q.Length == 0 || n.Length == 0) return 0;
        if (n == string.Join(' ', q)) return 1.0;
        var words = n.Split(' ');
        int hit = q.Count(w => words.Any(x => x == w || (w.Length >= 4 && x.StartsWith(w[..Math.Min(w.Length, Math.Max(4, w.Length - 2))], StringComparison.Ordinal))));
        return hit == q.Length ? 0.6 + 0.3 * hit / Math.Max(words.Length, q.Length) : 0;
    }

    public static int WordCount(string? s) => string.IsNullOrWhiteSpace(s) ? 0 : s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    public static string Invariant(FormattableString f) => f.ToString(CultureInfo.InvariantCulture);
}
