using Microsoft.Maui.Controls.Shapes;
using Path = System.IO.Path;
using Microsoft.Maui.Graphics.Platform;
using NovguGuide.App.Services;
using NovguGuide.Core.Models;
using NovguGuide.Core.Services;
using ImageFormat = Microsoft.Maui.Graphics.ImageFormat;

namespace NovguGuide.App.Pages;

/// <summary>Главный экран: снять/выбрать фото → координаты → распознавание → карточка.</summary>
public sealed class MainPage : ContentPage
{
    private readonly SettingsStore _settings = Svc<SettingsStore>();
    private readonly HttpClient _http = Svc<HttpClient>();

    private readonly Image _preview = new() { HeightRequest = 260, Aspect = Aspect.AspectFit, IsVisible = false };
    private readonly Label _status = new() { FontSize = 14, TextColor = Colors.Gray };
    private readonly ActivityIndicator _busy = new() { IsRunning = false, IsVisible = false };
    private readonly Button _cameraBtn, _galleryBtn, _listBtn;
    private CancellationTokenSource? _cts;

    // Стиль и подробность рассказа — выбираются перед генерацией и запоминаются.
    private string _styleId = Preferences.Default.Get("story_style", "guide");
    private string _detailId = Preferences.Default.Get("story_detail", "medium");
    private static readonly Color Accent = Color.FromArgb("#7A2E1D");

    public MainPage()
    {
        Title = "ИИ-гид по Великому Новгороду";
        ToolbarItems.Add(new ToolbarItem("Последняя", null, async () => await OpenLastCardAsync()));
        ToolbarItems.Add(new ToolbarItem("Настройки", null, async () => await Navigation.PushAsync(new SettingsPage())));

        _cameraBtn = new Button { Text = "📷  Сфотографировать объект" };
        _cameraBtn.Clicked += async (_, _) => await RunAsync(fromCamera: true);
        _galleryBtn = new Button { Text = "🖼  Выбрать фото из галереи" };
        _galleryBtn.Clicked += async (_, _) => await RunAsync(fromCamera: false);
        // Отладка и демо без фото: объект из справочника, без платного поиска по картинке.
        _listBtn = new Button { Text = "🏛  Выбрать объект из списка", BackgroundColor = Colors.Transparent, TextColor = Accent, BorderColor = Accent, BorderWidth = 1 };
        _listBtn.Clicked += async (_, _) => await PickFromListAsync();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(20),
                Spacing = 16,
                Children =
                {
                    new Label
                    {
                        Text = "Наведите камеру на памятник — приложение определит объект и расскажет о нём по открытым источникам.",
                        FontSize = 16,
                    },
                    new Label { Text = "Как рассказать?", FontSize = 15, FontAttributes = FontAttributes.Bold },
                    ChipRow(StoryStyle.All.Select(x => (x.Id, x.Title)), () => _styleId,
                            id => { _styleId = id; Preferences.Default.Set("story_style", id); }),
                    new Label { Text = "Насколько подробно?", FontSize = 15, FontAttributes = FontAttributes.Bold },
                    ChipRow(StoryDetail.All.Select(x => (x.Id, x.Title)), () => _detailId,
                            id => { _detailId = id; Preferences.Default.Set("story_detail", id); }),
                    _cameraBtn, _galleryBtn, _listBtn, _preview, _busy, _status,
                },
            },
        };
    }

    private async Task<GuideOptions?> LoadOptionsAsync()
    {
        var options = await _settings.LoadAsync();
        var problems = options.Validate().ToList();
        if (problems.Count == 0) return options;
        await DisplayAlertAsync("Нужны настройки", string.Join("\n", problems), "Открыть настройки");
        await Navigation.PushAsync(new SettingsPage());
        return null;
    }

    /// <summary>Отладка и демо без фото: объект из справочника, без платного поиска по картинке.</summary>
    private async Task PickFromListAsync()
    {
        var names = Landmarks.All.Select(l => l.Name).ToArray();
        var choice = await DisplayActionSheetAsync("Какой объект?", "Отмена", null, names);
        var landmark = Landmarks.All.FirstOrDefault(l => l.Name == choice);
        if (landmark is null) return;
        _preview.IsVisible = false;
        await GenerateAsync(photo: null, location: landmark.Location, knownName: landmark.Name);
    }

    private async Task RunAsync(bool fromCamera)
    {
        if (await LoadOptionsAsync() is null) return;

        FileResult? file;
        try
        {
            file = fromCamera
                ? await MediaPicker.Default.CapturePhotoAsync()
                // Для галереи — FilePicker: MediaPicker.PickPhotosAsync в MAUI 11 на Android иногда
                // зависает с «pending AndroidX result replay».
                : await FilePicker.Default.PickAsync(new PickOptions { FileTypes = FilePickerFileType.Images, PickerTitle = "Фото объекта" });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Фото", ex.Message, "OK");
            return;
        }
        if (file is null) return;

        var photo = await PrepareJpegAsync(file);
        _preview.Source = ImageSource.FromStream(() => new MemoryStream(photo));
        _preview.IsVisible = true;
        Status("Определяю координаты…");
        var location = await GetLocationAsync();
        Status(location is null ? "Координаты недоступны — распознаю только по фото." : $"Координаты: {location}");
        await GenerateAsync(photo, location, knownName: null);
    }

    /// <summary>Общая часть: распознавание (если нет knownName) → источники → факты → рассказ → карточка.</summary>
    /// <param name="previous">Предыдущая остановка прогулки — новый рассказ начнётся со связки с ней.</param>
    /// <param name="status">Куда писать ход работы, если запуск идёт с экрана карточки («Рядом»).</param>
    private async Task<bool> GenerateAsync(byte[]? photo, GeoPoint? location, string? knownName,
        PreviousStop? previous = null, Action<string>? status = null)
    {
        var options = await LoadOptionsAsync();
        if (options is null) return false;

        void Report(string s) { Status(s); status?.Invoke(s); }
        SetBusy(true);
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(15)); // многоэтапный режим на бесплатных моделях небыстрый
        try
        {
            var pipeline = new GuidePipeline(options, _http)
            {
                // То же фото повторно не отправляем в платный поиск по картинке.
                RecognitionCacheDirectory = Path.Combine(FileSystem.Current.CacheDirectory, "recognition"),
            };
            pipeline.Log += s =>
            {
                Console.WriteLine("[guide] " + s); // ход конвейера в logcat (adb logcat | grep guide)
                MainThread.BeginInvokeOnMainThread(() => Report(s));
            };
            var story = new StoryOptions(StoryStyle.Get(_styleId), StoryDetail.Get(_detailId));
            var (recognition, card) = await pipeline.RunAsync(photo ?? [], location, _cts.Token,
                knownName: knownName, story: story, previous: previous);

            await SaveLastCardAsync(card, photo);
            await Navigation.PushAsync(new CardPage(card, recognition, photo, ContinueAsync));
            Report("Готово.");
            return true;
        }
        catch (Exception ex)
        {
            Report("Ошибка: " + ex.Message);
            SetBusy(false);
            // Перегрузка или связь — временная проблема: предлагаем повторить (фото уже распознано и закэшировано,
            // повтор не тратит платный поиск по картинке).
            bool transient = ex is LlmUnavailableException || ex.InnerException is LlmUnavailableException;
            if (status is null && transient)
            {
                var title = ex is LlmUnavailableException { Network: true } ? "Нет связи с LLM" : "LLM перегружена";
                if (await DisplayAlertAsync(title, ex.Message, "Повторить", "Отмена"))
                    return await GenerateAsync(photo, location, knownName, previous, status);
            }
            else if (status is null) await DisplayAlertAsync("Не получилось", ex.Message, "OK");
            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Кнопка «Рядом» на карточке: следующий объект прогулки, без фото и поиска по картинке.</summary>
    private Task<bool> ContinueAsync(MonumentCard from, NearbyStop next, Action<string> status) =>
        GenerateAsync(photo: null, next.Landmark.Location, next.Landmark.Name,
            new PreviousStop(from.Name, from.ShortSummary, next.Steps, next.Direction), status);

    // Последняя карточка сохраняется, чтобы проверять экран без повторных платных вызовов.
    private static string LastCardPath => Path.Combine(FileSystem.Current.AppDataDirectory, "last_card.json");
    private static string LastPhotoPath => Path.Combine(FileSystem.Current.AppDataDirectory, "last_photo.jpg");

    private static async Task SaveLastCardAsync(MonumentCard card, byte[]? photo)
    {
        await File.WriteAllTextAsync(LastCardPath, System.Text.Json.JsonSerializer.Serialize(card));
        if (photo is not null) await File.WriteAllBytesAsync(LastPhotoPath, photo);
        else File.Delete(LastPhotoPath);
    }

    private async Task OpenLastCardAsync()
    {
        if (!File.Exists(LastCardPath))
        {
            await DisplayAlertAsync("Последняя карточка", "Пока нет сохранённой карточки.", "OK");
            return;
        }
        var card = System.Text.Json.JsonSerializer.Deserialize<MonumentCard>(await File.ReadAllTextAsync(LastCardPath))!;
        var photo = File.Exists(LastPhotoPath) ? await File.ReadAllBytesAsync(LastPhotoPath) : null;
        await Navigation.PushAsync(new CardPage(card, new RecognitionResult(), photo, ContinueAsync));
    }

    /// <summary>Уменьшаем фото до 1280 px по длинной стороне: меньше трафика и укладываемся в лимит API.</summary>
    private static async Task<byte[]> PrepareJpegAsync(FileResult file)
    {
        await using var stream = await file.OpenReadAsync();
        var image = PlatformImage.FromStream(stream);
        if (Math.Max(image.Width, image.Height) > 1280)
            image = image.Downsize(1280, disposeOriginal: true);
        return await image.AsBytesAsync(ImageFormat.Jpeg, 0.85f);
    }

    private static async Task<GeoPoint?> GetLocationAsync()
    {
        try
        {
            var status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            if (status != PermissionStatus.Granted) return null;
            var loc = await Geolocation.Default.GetLocationAsync(
                          new GeolocationRequest(GeolocationAccuracy.Medium, TimeSpan.FromSeconds(8)))
                      ?? await Geolocation.Default.GetLastKnownLocationAsync();
            return loc is null ? null : new GeoPoint(loc.Latitude, loc.Longitude);
        }
        catch (Exception)
        {
            return null; // GPS — только подсказка, без него тоже работаем
        }
    }

    /// <summary>Ряд «таблеток» для выбора одного варианта.</summary>
    private static View ChipRow(IEnumerable<(string Id, string Title)> items, Func<string> selected, Action<string> select)
    {
        var row = new HorizontalStackLayout { Spacing = 8 };
        var chips = new List<(string Id, Border Chip, Label Text)>();

        void Refresh()
        {
            foreach (var (id, chip, text) in chips)
            {
                bool on = id == selected();
                chip.BackgroundColor = on ? Accent : Colors.Transparent;
                text.TextColor = on ? Colors.White : Accent;
            }
        }

        foreach (var (id, title) in items)
        {
            var text = new Label { Text = title, FontSize = 14 };
            var chip = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 16 },
                Stroke = Accent,
                Padding = new Thickness(14, 6),
                Content = text,
            };
            chip.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => { select(id); Refresh(); }) });
            chips.Add((id, chip, text));
            row.Add(chip);
        }
        Refresh();
        return new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Never };
    }

    private void Status(string text) => _status.Text = text;

    private void SetBusy(bool busy)
    {
        _busy.IsRunning = _busy.IsVisible = busy;
        _cameraBtn.IsEnabled = _galleryBtn.IsEnabled = _listBtn.IsEnabled = !busy;
    }

    private static T Svc<T>() where T : notnull =>
        IPlatformApplication.Current!.Services.GetRequiredService<T>();
}
