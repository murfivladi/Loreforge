using System.IO;
using System.Windows;
using Loreforge.Services;
using Loreforge.Views;

namespace Loreforge;

public partial class App : Application
{
    /// <summary>Запуск с --screenshots &lt;папка&gt;: снять состояния окна в PNG и выйти (для CI).</summary>
    public static bool ScreenshotMode { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args;
        var shotIndex = Array.IndexOf(args, "--screenshots");
        ScreenshotMode = shotIndex >= 0 && shotIndex + 1 < args.Length;

        DispatcherUnhandledException += (_, a) =>
        {
            Settings.Log("Unhandled: " + a.Exception);
            if (ScreenshotMode)
            {
                Console.Error.WriteLine(a.Exception);
                File.WriteAllText(Path.Combine(args[shotIndex + 1], "error.txt"), a.Exception.ToString());
                Shutdown(2);
                return;
            }
            Dialog.Error(MainWindow, "Произошла ошибка",
                a.Exception.Message + "\n\nПодробности в журнале: " + Path.Combine(Settings.Dir, "loreforge.log"));
            a.Handled = true;
        };

        var settings = Settings.Load();
        ThemeService.Apply(settings.Theme);

        var file = args.FirstOrDefault(a => a.EndsWith(".loreforge", StringComparison.OrdinalIgnoreCase) && File.Exists(a));
        var window = new MainWindow(file);
        MainWindow = window;

        if (ScreenshotMode)
        {
            window.WindowState = WindowState.Normal;
            window.Width = 1440;
            window.Height = 880;
            window.ShowActivated = false;
        }
        window.Show();

        if (ScreenshotMode)
        {
            window.Left = 0;
            window.Top = 0;
            window.Width = 1440;
            window.Height = 880;
            var dir = args[shotIndex + 1];
            try
            {
                await window.CaptureScreenshotsAsync(dir);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString());
                Shutdown(1);
            }
        }
    }
}
