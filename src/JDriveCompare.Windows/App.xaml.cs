using System.Windows;

namespace JDriveCompare.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "JDriveCompare", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);
        // dopo un aggiornamento: la versione di prima può essere ancora in chiusura
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            JDriveCompare.Core.Update.FileUpdateClient.CleanUp(AppContext.BaseDirectory);
        });
    }
}
