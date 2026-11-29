using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace NovguGuide.Guide.Onnx;

/// <summary>Результат распознавания. ClassId == null означает «не знаю».</summary>
public sealed record Recognition(string? ClassId, string? NameRu, float Confidence, IReadOnlyList<(string ClassId, float Score)> Top3);

public enum Method { Knn1, LogReg }

/// <summary>
/// Офлайн-распознавание памятника: DINOv2-small (ONNX) -> вектор 384 -> сравнение с эталонами.
/// Класс можно без изменений перенести в MAUI-проект (зависимости: Microsoft.ML.OnnxRuntime, SkiaSharp).
/// </summary>
public sealed class LandmarkRecognizer : IDisposable
{
    const int Size = 224, Shortest = 256, Dim = 384;
    static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    static readonly float[] Std = { 0.229f, 0.224f, 0.225f };

    readonly InferenceSession _session;
    readonly string[] _classes, _namesRu;
    readonly float[][][] _refs;      // [class][photo][384], L2-нормированы
    readonly float[][] _w;           // logreg [class][384]
    readonly float[] _b;
    readonly float _knnThr, _lrThr;

    public IReadOnlyList<string> Classes => _classes;

    public LandmarkRecognizer(string onnxPath, string referencesJsonPath, int threads = 4)
    {
        var opt = new SessionOptions { IntraOpNumThreads = threads, InterOpNumThreads = 1 };
        _session = new InferenceSession(onnxPath, opt);

        using var doc = JsonDocument.Parse(File.ReadAllText(referencesJsonPath));
        var r = doc.RootElement;
        if (r.GetProperty("dim").GetInt32() != Dim) throw new InvalidDataException("unexpected embedding size");
        _classes = r.GetProperty("classes").EnumerateArray().Select(e => e.GetString()!).ToArray();
        _namesRu = r.GetProperty("class_names_ru").EnumerateArray().Select(e => e.GetString()!).ToArray();
        var knn = r.GetProperty("knn1");
        _knnThr = knn.GetProperty("threshold").GetSingle();
        var vecs = knn.GetProperty("vectors");
        _refs = _classes.Select(c => vecs.GetProperty(c).EnumerateArray().Select(ReadVec).ToArray()).ToArray();
        var lr = r.GetProperty("logreg");
        _lrThr = lr.GetProperty("threshold").GetSingle();
        _w = lr.GetProperty("W").EnumerateArray().Select(ReadVec).ToArray();
        _b = ReadVec(lr.GetProperty("b"));
    }

    static float[] ReadVec(JsonElement e) => e.EnumerateArray().Select(x => x.GetSingle()).ToArray();

    /// <summary>Вектор фото (L2-нормированный, 384 числа).</summary>
    public float[] Embed(Stream imageStream)
    {
        var input = Preprocess(imageStream);
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor("pixel_values", input) });
        var v = results.First().AsEnumerable<float>().ToArray();
        var n = MathF.Sqrt(v.Sum(x => x * x));
        for (int i = 0; i < v.Length; i++) v[i] /= n;
        return v;
    }

    public Recognition Recognize(Stream imageStream, Method method = Method.LogReg) => Classify(Embed(imageStream), method);

    public Recognition Classify(float[] q, Method method)
    {
        var scores = new float[_classes.Length];
        float thr;
        if (method == Method.Knn1)
        {
            for (int c = 0; c < _classes.Length; c++)
                scores[c] = _refs[c].Max(r => Dot(r, q));     // максимум косинуса по эталонам объекта
            thr = _knnThr;
        }
        else
        {
            for (int c = 0; c < _classes.Length; c++) scores[c] = Dot(_w[c], q) + _b[c];
            var max = scores.Max(); var sum = 0f;
            for (int c = 0; c < scores.Length; c++) { scores[c] = MathF.Exp(scores[c] - max); sum += scores[c]; }
            for (int c = 0; c < scores.Length; c++) scores[c] /= sum;   // softmax -> вероятности
            thr = _lrThr;
        }
        var order = Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).ToArray();
        var top3 = order.Take(3).Select(i => (_classes[i], scores[i])).ToList();
        var best = order[0];
        return scores[best] >= thr
            ? new Recognition(_classes[best], _namesRu[best], scores[best], top3)
            : new Recognition(null, null, scores[best], top3);
    }

    static float Dot(float[] a, float[] b) { float s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }

    /// <summary>
    /// Как HF-процессор DINOv2: учёт EXIF-ориентации -> короткая сторона 256 (bicubic) -> центр 224x224 -> /255 -> (x-mean)/std, NCHW.
    /// </summary>
    public static DenseTensor<float> Preprocess(Stream imageStream)
    {
        using var codec = SKCodec.Create(imageStream) ?? throw new InvalidDataException("cannot decode image");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(info);
        codec.GetPixels(info, decoded.GetPixels());
        using var oriented = ApplyOrientation(decoded, codec.EncodedOrigin);

        // короткая сторона -> 256, длинная -> int(256 * long / short), как в transformers
        int w = oriented.Width, h = oriented.Height;
        int nw = w <= h ? Shortest : (int)(Shortest * (double)w / h);
        int nh = w <= h ? (int)(Shortest * (double)h / w) : Shortest;

        // RGB-байты исходного фото
        var src = new byte[w * h * 3];
        var px = oriented.Pixels;
        for (int i = 0; i < px.Length; i++) { src[i * 3] = px[i].Red; src[i * 3 + 1] = px[i].Green; src[i * 3 + 2] = px[i].Blue; }

        // bicubic с антиалиасингом, тот же алгоритм, что Image.resize(BICUBIC) в Pillow (его использует HF-процессор)
        var resized = ResizePil(src, w, h, nw, nh);

        int left = (nw - Size) / 2, top = (nh - Size) / 2;
        var t = new DenseTensor<float>(new[] { 1, 3, Size, Size });
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int o = ((y + top) * nw + (x + left)) * 3;
                for (int c = 0; c < 3; c++) t[0, c, y, x] = (resized[o + c] / 255f - Mean[c]) / Std[c];
            }
        return t;
    }

    // ---- Порт Pillow Resample.c (BICUBIC, a = -0.5): сначала по горизонтали, потом по вертикали, промежуточный результат в байтах.
    static double Bicubic(double x)
    {
        const double a = -0.5;
        x = Math.Abs(x);
        if (x < 1) return ((a + 2) * x - (a + 3)) * x * x + 1;
        if (x < 2) return (((x - 5) * x + 8) * x - 4) * a;
        return 0;
    }

    static (int[] bounds, double[] k, int ksize) Coeffs(int inSize, int outSize)
    {
        double scale = (double)inSize / outSize, filterscale = Math.Max(scale, 1.0), support = 2.0 * filterscale;
        int ksize = (int)Math.Ceiling(support) * 2 + 1;
        var k = new double[outSize * ksize]; var bounds = new int[outSize * 2];
        for (int xx = 0; xx < outSize; xx++)
        {
            double center = (xx + 0.5) * scale, ss = 1.0 / filterscale, ww = 0;
            int xmin = Math.Max((int)(center - support + 0.5), 0);
            int xmax = Math.Min((int)(center + support + 0.5), inSize) - xmin;
            for (int x = 0; x < xmax; x++) { double v = Bicubic((x + xmin - center + 0.5) * ss); k[xx * ksize + x] = v; ww += v; }
            for (int x = 0; x < xmax; x++) if (ww != 0) k[xx * ksize + x] /= ww;
            bounds[xx * 2] = xmin; bounds[xx * 2 + 1] = xmax;
        }
        return (bounds, k, ksize);
    }

    static byte Clip8(double v) => (byte)Math.Clamp((int)Math.Floor(v + 0.5), 0, 255);

    static byte[] ResizePil(byte[] src, int w, int h, int nw, int nh)
    {
        // по горизонтали: h строк, nw столбцов
        var (bx, kx, sx) = Coeffs(w, nw);
        var tmp = new byte[h * nw * 3];
        Parallel.For(0, h, y =>
        {
            for (int xx = 0; xx < nw; xx++)
            {
                int xmin = bx[xx * 2], xmax = bx[xx * 2 + 1];
                double r = 0, g = 0, b = 0;
                for (int x = 0; x < xmax; x++)
                {
                    double kk = kx[xx * sx + x]; int o = (y * w + xmin + x) * 3;
                    r += src[o] * kk; g += src[o + 1] * kk; b += src[o + 2] * kk;
                }
                int d = (y * nw + xx) * 3; tmp[d] = Clip8(r); tmp[d + 1] = Clip8(g); tmp[d + 2] = Clip8(b);
            }
        });
        // по вертикали
        var (by, ky, sy) = Coeffs(h, nh);
        var dst = new byte[nh * nw * 3];
        Parallel.For(0, nh, yy =>
        {
            int ymin = by[yy * 2], ymax = by[yy * 2 + 1];
            for (int xx = 0; xx < nw; xx++)
            {
                double r = 0, g = 0, b = 0;
                for (int y = 0; y < ymax; y++)
                {
                    double kk = ky[yy * sy + y]; int o = ((ymin + y) * nw + xx) * 3;
                    r += tmp[o] * kk; g += tmp[o + 1] * kk; b += tmp[o + 2] * kk;
                }
                int d = (yy * nw + xx) * 3; dst[d] = Clip8(r); dst[d + 1] = Clip8(g); dst[d + 2] = Clip8(b);
            }
        });
        return dst;
    }

    static SKBitmap ApplyOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft) return src.Copy();
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dst = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height, src.ColorType, src.AlphaType);
        using var c = new SKCanvas(dst);
        c.SetMatrix(origin switch
        {
            SKEncodedOrigin.TopRight => SKMatrix.CreateScale(-1, 1, src.Width / 2f, 0),
            SKEncodedOrigin.BottomRight => SKMatrix.CreateRotationDegrees(180, src.Width / 2f, src.Height / 2f),
            SKEncodedOrigin.BottomLeft => SKMatrix.CreateScale(1, -1, 0, src.Height / 2f),
            SKEncodedOrigin.RightTop => SKMatrix.CreateTranslation(src.Height, 0).PreConcat(SKMatrix.CreateRotationDegrees(90)),
            SKEncodedOrigin.LeftBottom => SKMatrix.CreateTranslation(0, src.Width).PreConcat(SKMatrix.CreateRotationDegrees(270)),
            SKEncodedOrigin.LeftTop => SKMatrix.CreateTranslation(src.Height, 0).PreConcat(SKMatrix.CreateRotationDegrees(90)).PreConcat(SKMatrix.CreateScale(1, -1, 0, src.Height / 2f)),
            SKEncodedOrigin.RightBottom => SKMatrix.CreateTranslation(0, src.Width).PreConcat(SKMatrix.CreateRotationDegrees(270)).PreConcat(SKMatrix.CreateScale(1, -1, 0, src.Height / 2f)),
            _ => SKMatrix.Identity
        });
        c.DrawBitmap(src, 0, 0);
        return dst;
    }

    public void Dispose() => _session.Dispose();
}
