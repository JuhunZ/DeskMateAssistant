using System.Windows;
using DeskMateAssistant.Configuration;
using DeskMateAssistant.Services;

namespace DeskMateAssistant;

public partial class App : Application
{
    private LocalModelClient? _modelClient;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var store = new SettingsStore();
            var settings = store.Load();
            _modelClient = new LocalModelClient();
            new MainWindow(settings, store, _modelClient).Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"应用无法读取本地配置：{ex.Message}", "DeskMate Assistant", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _modelClient?.Dispose();
        base.OnExit(e);
    }
}
