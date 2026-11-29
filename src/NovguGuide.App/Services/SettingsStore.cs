using System.Text.Json;
using NovguGuide.Core.Models;

namespace NovguGuide.App.Services;

/// <summary>
/// Хранение ключей на устройстве. Ключи вводятся на экране «Настройки» и лежат в SecureStorage.
/// Для демо можно положить Resources/Raw/secrets.json (тот же формат, что у консольного теста) —
/// он подхватится при первом запуске. Этот файл исключён из git.
/// </summary>
public sealed class SettingsStore
{
    private const string Key = "guide_options";

    public async Task<GuideOptions> LoadAsync()
    {
        try
        {
            var json = await SecureStorage.Default.GetAsync(Key);
            if (!string.IsNullOrEmpty(json))
            {
                var stored = JsonSerializer.Deserialize<GuideOptions>(json) ?? new GuideOptions();
                // Настройки, сохранённые старой версией, без запасных моделей — берём их из комплектного файла.
                if (stored.LlmFallbackModels.Count == 0 && await TryLoadBundledAsync() is { } b && b.LlmFallbackModels.Count > 0)
                {
                    stored.LlmFallbackModels = b.LlmFallbackModels;
                    await SaveAsync(stored);
                }
                return stored;
            }
        }
        catch (Exception) { /* SecureStorage может быть сброшен после переустановки */ }

        var bundled = await TryLoadBundledAsync();
        if (bundled is not null) await SaveAsync(bundled);
        return bundled ?? new GuideOptions();
    }

    public Task SaveAsync(GuideOptions options) =>
        SecureStorage.Default.SetAsync(Key, JsonSerializer.Serialize(options));

    private static async Task<GuideOptions?> TryLoadBundledAsync()
    {
        try
        {
            if (!await FileSystem.Current.AppPackageFileExistsAsync("secrets.json")) return null;
            await using var s = await FileSystem.Current.OpenAppPackageFileAsync("secrets.json");
            using var reader = new StreamReader(s);
            var path = Path.Combine(FileSystem.Current.CacheDirectory, "secrets.json");
            await File.WriteAllTextAsync(path, await reader.ReadToEndAsync());
            var o = GuideOptions.Load(path); // подставит {folder} и ключ для Яндекса
            File.Delete(path);
            return o;
        }
        catch (Exception) { return null; }
    }
}
