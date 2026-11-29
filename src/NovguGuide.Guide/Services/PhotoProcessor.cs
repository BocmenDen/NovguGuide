using SkiaSharp;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Проверка и очистка фото перед отправкой во внешние сервисы: размер (413), формат по сигнатуре (415),
/// декодируемость и разрешение (422/413). Перекодирует в JPEG без EXIF/IPTC/XMP (в т. ч. без GPS-меток):
/// SkiaSharp при кодировании метаданные не переносит. Поворот по EXIF применяется к пикселям,
/// длинная сторона уменьшается до <see cref="LimitsOptions.PhotoMaxSide"/>. Фото нигде не сохраняется.
/// </summary>
public sealed class PhotoProcessor(GuideOptions options)
{
    public static readonly string[] SupportedTypes = ["image/jpeg", "image/png", "image/webp"];

    public byte[] Sanitize(byte[] bytes)
    {
        var limits = options.Limits;
        if (bytes.Length == 0)
            throw new GuideValidationException("Фото пустое.", status: 400, code: "photo_missing");
        if (bytes.Length > limits.MaxPhotoBytes)
            throw new GuideValidationException($"Фото больше {limits.MaxPhotoBytes / 1024 / 1024} МБ.", status: 413, code: "photo_too_large");
        if (Detect(bytes) is null)
            throw new GuideValidationException("Поддерживаются JPEG, PNG и WebP.", status: 415, code: "unsupported_media_type");

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0) throw Corrupted();
        if ((long)codec.Info.Width * codec.Info.Height > (long)limits.MaxPhotoMegapixels * 1_000_000)
            throw new GuideValidationException($"Разрешение фото больше {limits.MaxPhotoMegapixels} Мп.", status: 413, code: "photo_too_large");

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(info);
        var result = codec.GetPixels(info, decoded.GetPixels());
        if (result != SKCodecResult.Success) throw Corrupted();

        using var oriented = Orient(decoded, codec.EncodedOrigin);
        var src = oriented ?? decoded;
        double scale = Math.Min(1.0, (double)limits.PhotoMaxSide / Math.Max(src.Width, src.Height));
        int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));

        // Белая подложка для прозрачных PNG/WebP, затем JPEG.
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.White);
        using (var img = SKImage.FromBitmap(src))
            surface.Canvas.DrawImage(img, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var snapshot = surface.Snapshot();
        using var jpeg = snapshot.Encode(SKEncodedImageFormat.Jpeg, 88);
        return jpeg?.ToArray() ?? throw Corrupted();
    }

    static GuideValidationException Corrupted() => new("Фото повреждено или не декодируется.", status: 422, code: "photo_corrupted");

    /// <summary>Применяет EXIF-ориентацию к пикселям (после перекодирования метки ориентации уже не будет).</summary>
    static SKBitmap? Orient(SKBitmap bmp, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return null;
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var result = new SKBitmap(swap ? bmp.Height : bmp.Width, swap ? bmp.Width : bmp.Height, bmp.ColorType, bmp.AlphaType);
        using var c = new SKCanvas(result);
        float w = bmp.Width, h = bmp.Height;
        // x' = a·x + b·y + c; y' = d·x + e·y + f (SKMatrix: scaleX, skewX, transX, skewY, scaleY, transY).
        c.SetMatrix(origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            _ /* LeftBottom */ => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        });
        c.DrawBitmap(bmp, 0, 0);
        return result;
    }

    /// <summary>MIME по сигнатуре файла (заявленному Content-Type не доверяем).</summary>
    public static string? Detect(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "image/webp";
        return null;
    }
}
