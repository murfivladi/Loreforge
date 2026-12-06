using System.IO;
using System.Windows;
using Loreforge.Services;

namespace Loreforge;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Settings.Log("Unhandled: " + args.Exception);
            MessageBox.Show(
                "Произошла ошибка:\n\n" + args.Exception.Message +
                "\n\nПодробности в журнале: " + Path.Combine(Settings.Dir, "loreforge.log"),
                "Loreforge", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var file = e.Args.FirstOrDefault(File.Exists);
        var window = new MainWindow(file);
        MainWindow = window;
        window.Show();
    }
}
