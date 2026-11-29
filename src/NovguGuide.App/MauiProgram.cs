using Microsoft.Extensions.Logging;
using NovguGuide.App.Pages;
using NovguGuide.App.Services;

namespace NovguGuide.App;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		builder.Services.AddSingleton<SettingsStore>();
		builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(120) });
		builder.Services.AddTransient<MainPage>();
		builder.Services.AddTransient<SettingsPage>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
