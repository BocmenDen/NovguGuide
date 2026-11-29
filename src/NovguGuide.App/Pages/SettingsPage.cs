using NovguGuide.App.Services;
using NovguGuide.Core.Models;

namespace NovguGuide.App.Pages;

/// <summary>Ввод ключей для демо. Хранятся в SecureStorage устройства, в код не попадают.</summary>
public sealed class SettingsPage : ContentPage
{
    private readonly SettingsStore _store = IPlatformApplication.Current!.Services.GetRequiredService<SettingsStore>();

    private readonly Entry _yKey = new() { Placeholder = "API-ключ Yandex Cloud", IsPassword = true };
    private readonly Entry _folder = new() { Placeholder = "folderId" };
    private readonly Entry _llmUrl = new() { Placeholder = "https://<llm-host>/api/v1", Keyboard = Keyboard.Url };
    private readonly Entry _llmKey = new() { Placeholder = "Ключ LLM (pk_…)", IsPassword = true };
    private readonly Entry _llmModel = new() { Placeholder = "Модель с поддержкой tools, например gpt-oss-120b" };
    private readonly Entry _fallbacks = new() { Placeholder = "Запасные модели через запятую" };
    private readonly Entry _tavily = new() { Placeholder = "Ключ Tavily (tvly-…), необязательно", IsPassword = true };

    public SettingsPage()
    {
        Title = "Настройки";
        var save = new Button { Text = "Сохранить" };
        save.Clicked += async (_, _) => await SaveAsync();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(20),
                Spacing = 8,
                Children =
                {
                    new Label { Text = "Yandex Search API (поиск по фото)", FontAttributes = FontAttributes.Bold },
                    _yKey, _folder,
                    new Label { Text = "LLM (OpenAI-совместимый API)", FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, 12, 0, 0) },
                    _llmUrl, _llmKey, _llmModel, _fallbacks,
                    new Label { Text = "Веб-поиск Tavily (бесплатный тариф)", FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, 12, 0, 0) },
                    _tavily,
                    save,
                    new Label
                    {
                        Text = "Ключи хранятся только на этом устройстве (SecureStorage). Для Yandex AI Studio ключ LLM можно оставить пустым — возьмётся ключ Yandex Cloud.",
                        FontSize = 12, TextColor = Colors.Gray,
                    },
                },
            },
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        var o = await _store.LoadAsync();
        _yKey.Text = o.YandexApiKey;
        _folder.Text = o.YandexFolderId;
        _llmUrl.Text = o.LlmBaseUrl;
        _llmKey.Text = o.LlmApiKey;
        _llmModel.Text = o.LlmModel;
        _fallbacks.Text = string.Join(", ", o.LlmFallbackModels);
        _tavily.Text = o.TavilyApiKey;
    }

    private async Task SaveAsync()
    {
        var o = new GuideOptions
        {
            YandexApiKey = _yKey.Text?.Trim() ?? "",
            YandexFolderId = _folder.Text?.Trim() ?? "",
            LlmBaseUrl = _llmUrl.Text?.Trim() ?? "",
            LlmApiKey = _llmKey.Text?.Trim() ?? "",
            LlmModel = _llmModel.Text?.Trim() ?? "",
            LlmFallbackModels = (_fallbacks.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            TavilyApiKey = _tavily.Text?.Trim() ?? "",
        };
        o.LlmModel = o.LlmModel.Replace("{folder}", o.YandexFolderId);
        if (o.LlmApiKey.Length == 0 && o.LlmBaseUrl.Contains("yandex", StringComparison.OrdinalIgnoreCase))
            o.LlmApiKey = o.YandexApiKey;

        await _store.SaveAsync(o);
        var problems = o.Validate().ToList();
        await DisplayAlertAsync("Настройки", problems.Count == 0 ? "Сохранено." : "Сохранено, но:\n" + string.Join("\n", problems), "OK");
        if (problems.Count == 0) await Navigation.PopAsync();
    }
}
