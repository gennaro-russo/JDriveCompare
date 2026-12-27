using System.IO;
using System.Windows;
using JDriveCompare.Core;
using JDriveCompare.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace JDriveCompare.Windows;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JDriveCompare");
        // WebView2 salva i suoi dati qui, così l'app funziona anche da una cartella non scrivibile (es. Programmi)
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(dataDir, "WebView2"));
        var settings = new SettingsStore(Path.Combine(dataDir, "impostazioni.json"));
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
#if DEBUG
        services.AddBlazorWebViewDeveloperTools();
#endif
        var net = new JDriveCompare.Core.Net.ConnectionManager(new JDriveCompare.Core.Net.DnsNetworkProbe());
        var platform = new WindowsPlatform(settings, dataDir, net);
        services.AddSingleton(settings);
        services.AddSingleton(net);
        services.AddSingleton<IPlatform>(platform);
        var state = new AppState(settings, net, platform);
        platform.IsBusy = () => state.IsBusy;
        services.AddSingleton(state);
        Resources.Add("services", services.BuildServiceProvider());
        InitializeComponent();
        WebView.Services = (IServiceProvider)Resources["services"];
    }
}
