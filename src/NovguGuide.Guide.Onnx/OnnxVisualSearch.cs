using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Onnx;

/// <summary>
/// Офлайн-визуальный провайдер: DINOv2-small INT8 + logreg по эталонам (6 объектов Великого Новгорода).
/// Бесплатный, без сети. Отдаёт кандидата только при уверенности выше порога модели; класс сопоставляется
/// с ID каталога через Guide:Onnx:ClassToObjectId, а подпись (русское название) — для сверки по названию.
/// Ограничение: знает только обученные объекты, на прочих отвечает «не знаю».
/// </summary>
public sealed class OnnxVisualSearch : IVisualSearchProvider, IDisposable
{
    private readonly LandmarkRecognizer _recognizer;
    private readonly IReadOnlyDictionary<string, string> _classToObjectId;

    public OnnxVisualSearch(OnnxSettings settings)
    {
        if (!File.Exists(settings.ModelPath) || !File.Exists(settings.ReferencesPath))
            throw new InvalidOperationException("Guide:Onnx включён, но файлы модели или references.json не найдены по указанным путям.");
        _recognizer = new LandmarkRecognizer(settings.ModelPath, settings.ReferencesPath, threads: 2);
        _classToObjectId = settings.ClassToObjectId;
    }

    public string Name => "onnx-dinov2";
    public bool IsPaid => false;

    public Task<IReadOnlyList<VisualHit>> SearchAsync(byte[] jpeg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Recognition r;
        try
        {
            using var ms = new MemoryStream(jpeg, writable: false);
            r = _recognizer.Recognize(ms, Method.LogReg);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ProviderException.BadResponse(Name, "Офлайн-модель не смогла обработать фото.", ex);
        }
        if (r.ClassId is null) return Task.FromResult<IReadOnlyList<VisualHit>>([]);
        _classToObjectId.TryGetValue(r.ClassId, out var objectId);
        IReadOnlyList<VisualHit> hits = [new VisualHit(Name, r.NameRu, null, null, objectId, Math.Round(r.Confidence, 3))];
        return Task.FromResult(hits);
    }

    public void Dispose() => _recognizer.Dispose();
}
