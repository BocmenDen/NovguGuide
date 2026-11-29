using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Maui.Controls.Shapes;
using NovguGuide.Core.Models;
using NovguGuide.Core.Services;

namespace NovguGuide.App.Pages;

/// <summary>
/// Карточка объекта. Разделы не зашиты: экран рисует то, что выбрала модель
/// (sections), плюс ленту «Сквозь эпохи», «Найдите глазами» и загадку.
/// </summary>
public sealed class CardPage : ContentPage
{
    private static readonly Color Accent = Color.FromArgb("#7A2E1D");      // кирпич новгородских храмов
    private static readonly Color Parchment = Color.FromArgb("#F6EEDC");   // фон легенд
    private static readonly Color ParchmentDark = Color.FromArgb("#3A3125");
    private static readonly Color Soft = Color.FromArgb("#F3F0EC");
    private static readonly Color SoftDark = Color.FromArgb("#2A2A2A");

    /// <param name="onContinue">Запуск рассказа о соседнем объекте; true — карточка открыта.</param>
    public CardPage(MonumentCard card, RecognitionResult recognition, byte[]? photo,
        Func<MonumentCard, NearbyStop, Action<string>, Task<bool>>? onContinue = null)
    {
        Title = card.Name;
        var stack = new VerticalStackLayout { Spacing = 12, Padding = new Thickness(0, 0, 0, 24) };

        // --- Шапка: снимок пользователя, название, датировка ---
        if (photo is not null)
            stack.Add(new Image { Source = ImageSource.FromStream(() => new MemoryStream(photo)), HeightRequest = 240, Aspect = Aspect.AspectFill });
        else
            stack.Add(new BoxView { HeightRequest = 12, Color = Colors.Transparent });
        var body = new VerticalStackLayout { Spacing = 12, Padding = new Thickness(20, 0) };
        stack.Add(body);

        body.Add(new Label { Text = card.Name, FontSize = 26, FontAttributes = FontAttributes.Bold, TextColor = Accent });
        if (!string.IsNullOrWhiteSpace(card.Dating))
            body.Add(Chip("🕰 " + card.Dating));

        if (card.Confidence < 0.5)
            body.Add(new Label { Text = $"⚠ Модель не уверена в определении объекта ({card.Confidence:P0}).", TextColor = Colors.DarkOrange });

        // --- Крючок ---
        if (!string.IsNullOrWhiteSpace(card.Hook))
            body.Add(Callout(new Label { Text = card.Hook, FontSize = 18, FontAttributes = FontAttributes.Italic }, Soft, SoftDark, Accent));

        // --- Главный рассказ ---
        if (!string.IsNullOrWhiteSpace(card.Story))
        {
            // Абзацы разделены пустой строкой (символы 13/10 — CR/LF).
            var lf = ((char)10).ToString();
            var paragraphs = card.Story.Replace(((char)13).ToString(), "")
                .Split(lf + lf, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var para in paragraphs)
                body.Add(new Label { Text = para, FontSize = 16, LineHeight = 1.25 });
        }
        else if (!string.IsNullOrWhiteSpace(card.ShortSummary))
            body.Add(new Label { Text = card.ShortSummary, FontSize = 16 });

        // --- Сквозь эпохи ---
        if (card.Eras.Count > 0)
        {
            body.Add(Header("📷 Сквозь эпохи"));
            var strip = new HorizontalStackLayout { Spacing = 12 };
            foreach (var era in card.Eras) strip.Add(EraTile(era));
            if (photo is not null) strip.Add(NowTile(photo));
            body.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Never });
            body.Add(new Label { Text = "Фото: архив PastVu, права у авторов. Нажмите на снимок, чтобы открыть его страницу.", FontSize = 11, TextColor = Colors.Gray });
        }

        // --- Разделы, выбранные моделью ---
        foreach (var s in card.Sections)
        {
            if (s.IsLegend)
            {
                var legend = new VerticalStackLayout { Spacing = 6 };
                legend.Add(new Label { Text = "📜 ЛЕГЕНДА · " + s.Title, FontSize = 14, FontAttributes = FontAttributes.Bold, TextColor = Accent });
                legend.Add(new Label { Text = s.Text, FontSize = 15, FontAttributes = FontAttributes.Italic });
                body.Add(Callout(legend, Parchment, ParchmentDark, Color.FromArgb("#C8A96A")));
            }
            else
            {
                body.Add(Header($"{Icon(s.Kind)} {s.Title}"));
                body.Add(new Label { Text = s.Text, FontSize = 15, LineHeight = 1.2 });
            }
        }

        // --- Найдите глазами (с галочками — маленькая игра на месте) ---
        if (card.LookCloser.Count > 0)
        {
            body.Add(Header("👀 Найдите глазами"));
            foreach (var hint in card.LookCloser)
            {
                var check = new CheckBox { Color = Accent, VerticalOptions = LayoutOptions.Start };
                var text = new Label { Text = hint, FontSize = 15, VerticalOptions = LayoutOptions.Center };
                check.CheckedChanged += (_, e) => text.TextDecorations = e.Value ? TextDecorations.Strikethrough : TextDecorations.None;
                body.Add(new Grid { ColumnDefinitions = [new(GridLength.Auto), new(GridLength.Star)], Children = { check, Cell(text, 1) } });
            }
        }

        // --- Загадка ---
        if (card.Quiz is { Question.Length: > 0 } quiz)
        {
            var answer = new Label { Text = quiz.Answer, FontSize = 15, IsVisible = false, TextColor = Accent };
            var show = new Button { Text = "Показать ответ", BackgroundColor = Accent, TextColor = Colors.White, HorizontalOptions = LayoutOptions.Start };
            show.Clicked += (_, _) => { answer.IsVisible = true; show.IsVisible = false; };
            var q = new VerticalStackLayout { Spacing = 8 };
            q.Add(new Label { Text = "❓ Проверьте себя", FontSize = 14, FontAttributes = FontAttributes.Bold, TextColor = Accent });
            q.Add(new Label { Text = quiz.Question, FontSize = 16 });
            q.Add(show);
            q.Add(answer);
            body.Add(Callout(q, Soft, SoftDark, Accent));
        }

        // --- Рядом: продолжение прогулки ---
        var here = recognition.Best?.Landmark ?? Nearby.ByName(card.Name);
        if (onContinue is not null && here is not null)
            body.Add(NearbySection(card, here, onContinue));

        // --- Источники ---
        if (card.Sources.Count > 0)
        {
            body.Add(Header("🔗 Источники"));
            foreach (var s in card.Sources)
                body.Add(Link(string.IsNullOrWhiteSpace(s.Title) ? s.Url : s.Title, s.Url));
        }

        // Для учебных целей: что вернул поиск по картинке и «сырой» JSON модели.
        var json = JsonSerializer.Serialize(card, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });
        var details = new Label { Text = recognition.ToPromptText() + "\n\nJSON:\n" + json, FontSize = 11, FontFamily = "monospace", IsVisible = false };
        var toggle = new Button { Text = "Данные распознавания и JSON", BackgroundColor = Colors.Transparent, TextColor = Colors.Gray };
        toggle.Clicked += (_, _) => details.IsVisible = !details.IsVisible;
        body.Add(toggle);
        body.Add(details);
        body.Add(new Label { Text = "Текст подготовлен языковой моделью по открытым источникам и может содержать неточности.", FontSize = 12, TextColor = Colors.Gray });

        Content = new ScrollView { Content = stack };
    }

    /// <summary>
    /// «А если пройдёте ≈ 80 шагов на восток…» — кнопки к соседним объектам.
    /// Расстояние и направление считает код (по прямой), рассказ о соседе генерируется по нажатию.
    /// </summary>
    private static View NearbySection(MonumentCard card, Landmark here,
        Func<MonumentCard, NearbyStop, Action<string>, Task<bool>> onContinue)
    {
        var stops = Nearby.Find(here);
        var box = new VerticalStackLayout { Spacing = 8 };
        if (stops.Count == 0) return box;

        var first = stops[0];
        box.Add(new Label { Text = "🚶 Идём дальше?", FontSize = 14, FontAttributes = FontAttributes.Bold, TextColor = Accent });
        box.Add(new Label
        {
            Text = $"Если пройдёте {first.DistanceText.Replace("≈ ", "примерно ")}, увидите: {first.Landmark.Name}. Продолжим рассказ там?",
            FontSize = 15,
        });

        var status = new Label { FontSize = 13, TextColor = Colors.Gray, IsVisible = false };
        var busy = new ActivityIndicator { IsRunning = false, IsVisible = false, Color = Accent };
        var buttons = new List<Button>();
        foreach (var stop in stops)
        {
            var b = new Button
            {
                Text = $"→ {stop.Landmark.Name} · {stop.DistanceText}",
                BackgroundColor = Colors.Transparent, TextColor = Accent, BorderColor = Accent, BorderWidth = 1,
                LineBreakMode = LineBreakMode.WordWrap,
            };
            b.Clicked += async (_, _) =>
            {
                foreach (var x in buttons) x.IsEnabled = false;
                busy.IsRunning = busy.IsVisible = status.IsVisible = true;
                status.Text = "Готовлю рассказ о следующем объекте…";
                await onContinue(card, stop, s => status.Text = s);
                busy.IsRunning = busy.IsVisible = false;
                foreach (var x in buttons) x.IsEnabled = true;
            };
            buttons.Add(b);
            box.Add(b);
        }
        box.Add(busy);
        box.Add(status);
        box.Add(new Label { Text = "Расстояние по прямой, по дорожкам может быть чуть больше.", FontSize = 11, TextColor = Colors.Gray });
        return Callout(box, Soft, SoftDark, Accent);
    }

    private static View EraTile(EraPhoto era)
    {
        var tile = new VerticalStackLayout { WidthRequest = 240, Spacing = 4 };
        tile.Add(new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = 0,
            Content = LoadRemoteImage(era.ImageUrl!),
        });
        tile.Add(new Label { Text = era.Year, FontSize = 22, FontAttributes = FontAttributes.Bold, TextColor = Accent });
        tile.Add(new Label { Text = era.Caption, FontSize = 13, MaxLines = 4, LineBreakMode = LineBreakMode.TailTruncation });
        tile.GestureRecognizers.Add(OpenOnTap(era.PageUrl));
        return tile;
    }

    /// <summary>
    /// Картинка из интернета. Загружаем своим HttpClient (таймаут 120 с): встроенный загрузчик
    /// (Glide, 2,5 с) не дожидается ответа PastVu и показывает пустое место.
    /// </summary>
    private static View LoadRemoteImage(string url)
    {
        var image = new Image { HeightRequest = 170, WidthRequest = 240, Aspect = Aspect.AspectFill };
        var spinner = new ActivityIndicator { IsRunning = true, Color = Accent, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        var grid = new Grid { HeightRequest = 170, WidthRequest = 240, BackgroundColor = Soft, Children = { image, spinner } };

        _ = Task.Run(async () =>
        {
            try
            {
                var http = IPlatformApplication.Current!.Services.GetRequiredService<HttpClient>();
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("NovguGuideDemo/0.1 (https://www.novsu.ru; educational prototype)");
                using var resp = await http.SendAsync(req);
                resp.EnsureSuccessStatusCode();
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                MainThread.BeginInvokeOnMainThread(() => image.Source = ImageSource.FromStream(() => new MemoryStream(bytes)));
            }
            catch (Exception)
            {
                MainThread.BeginInvokeOnMainThread(() => grid.Add(new Label
                {
                    Text = "Фото не загрузилось",
                    TextColor = Colors.Gray,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                }));
            }
            finally
            {
                MainThread.BeginInvokeOnMainThread(() => spinner.IsRunning = spinner.IsVisible = false);
            }
        });
        return grid;
    }

    private static View NowTile(byte[] photo)
    {
        var tile = new VerticalStackLayout { WidthRequest = 240, Spacing = 4 };
        tile.Add(new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Stroke = Accent,
            StrokeThickness = 3,
            Content = new Image { Source = ImageSource.FromStream(() => new MemoryStream(photo)), HeightRequest = 170, WidthRequest = 240, Aspect = Aspect.AspectFill },
        });
        tile.Add(new Label { Text = "Сейчас", FontSize = 22, FontAttributes = FontAttributes.Bold, TextColor = Accent });
        tile.Add(new Label { Text = "Ваш снимок", FontSize = 13 });
        return tile;
    }

    private static string Icon(string kind) => kind.ToLowerInvariant() switch
    {
        "architecture" => "🏛",
        "people" => "👤",
        "war" => "⚔",
        "detail" => "🔍",
        "today" => "📍",
        _ => "📖",
    };

    private static Label Header(string text) =>
        new() { Text = text, FontSize = 19, FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, 10, 0, 0), TextColor = Accent };

    private static View Chip(string text) => new Border
    {
        StrokeShape = new RoundRectangle { CornerRadius = 14 },
        Stroke = Accent,
        Padding = new Thickness(10, 4),
        HorizontalOptions = LayoutOptions.Start,
        Content = new Label { Text = text, FontSize = 14, TextColor = Accent },
    };

    private static View Callout(View content, Color light, Color dark, Color bar)
    {
        var border = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            StrokeThickness = 0,
            Padding = new Thickness(0),
            Content = new Grid
            {
                ColumnDefinitions = [new(new GridLength(4)), new(GridLength.Star)],
                Children = { new BoxView { Color = bar }, Cell(new ContentView { Padding = new Thickness(12, 10), Content = content }, 1) },
            },
        };
        border.SetAppThemeColor(Border.BackgroundColorProperty, light, dark);
        return border;
    }

    private static View Cell(View v, int column) { Grid.SetColumn(v, column); return v; }

    private static Label Link(string text, string? url)
    {
        var link = new Label { Text = text, TextColor = Colors.SteelBlue, TextDecorations = TextDecorations.Underline };
        link.GestureRecognizers.Add(OpenOnTap(url));
        return link;
    }

    private static TapGestureRecognizer OpenOnTap(string? url) => new()
    {
        Command = new Command(async () =>
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) await Launcher.Default.OpenAsync(uri);
        }),
    };
}
