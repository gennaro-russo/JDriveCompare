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
        var net = new JDriveCompare.Core.Net.ConnectionManager(new JDriveCompare.Core.Net.DnsNetworkProbe());
        var platform = new AndroidPlatform(settings, net);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(net);
        builder.Services.AddSingleton<IPlatform>(platform);
        builder.Services.AddSingleton(new AppState(settings, net, platform));
        return builder.Build();
    }
}
