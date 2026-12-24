using JDriveCompare.Core;
using JDriveCompare.UI.Services;

namespace JDriveCompare.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        builder.Services.AddMauiBlazorWebView();
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
#endif
        var settings = new SettingsStore(Path.Combine(FileSystem.AppDataDirectory, "impostazioni.json"));
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<AppState>();
        builder.Services.AddSingleton<IPlatform>(sp => new AndroidPlatform(settings));
        return builder.Build();
    }
}
