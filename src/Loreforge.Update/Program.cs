using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;

namespace Loreforge.Update;

/// <summary>
/// Один исполняемый файл — три режима:
///   LoreforgeSetup.exe            → установка (если внутри есть payload.zip)
///   Update.exe --apply zip --pid N [--restart]  → применить обновление
///   Update.exe --uninstall [--silent]           → удалить программу
///
/// Раскладка установки (права администратора не нужны):
///   %LocalAppData%\Programs\Loreforge\
///       Update.exe
///       current\Loreforge.exe (+ Update.exe новой версии)
/// Обновление подменяет папку current целиком: current.new → current, старая уходит в current.old
/// и удаляется. При сбое старая версия возвращается на место.
/// </summary>
internal static class Program
{
    internal const string AppName = "Loreforge";
    internal const string AppExe = "Loreforge.exe";
    internal const string Publisher = "Vlad Editore";
    internal const int DotnetMajor = 10;

    internal static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    internal static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Log.Write($"--- {AppName} setup/update {Version}: {string.Join(' ', args)}");

            if (Has(args, "--apply"))
            {
                var zip = Arg(args, "--apply") ?? throw new ArgumentException("--apply требует путь к zip");
                var pid = int.TryParse(Arg(args, "--pid"), out var p) ? p : 0;
                return ApplyUpdate(zip, pid, Has(args, "--restart"));
            }

            if (Has(args, "--uninstall"))
                return Uninstall(Has(args, "--silent"));

            using var payload = typeof(Program).Assembly.GetManifestResourceStream("payload.zip");
            if (payload != null)
                return Install(payload, Has(args, "--silent"));

            Ui.Info($"Это служебная программа обновления {AppName}.\nЗапускайте {AppName} из меню «Пуск».");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write(ex.ToString());
            Ui.Error($"Что-то пошло не так:\n\n{ex.Message}\n\nЖурнал: {Log.FilePath}");
            return 1;
        }
    }

    // ─────────────────────────── Установка ───────────────────────────

    private static int Install(Stream payload, bool silent)
    {
        var dir = DefaultInstallDir;
        var currentExe = Path.Combine(dir, "current", AppExe);
        var reinstall = File.Exists(currentExe);

        if (!silent && !Ui.Confirm(reinstall
                ? $"{AppName} уже установлен. Установить версию {Version} поверх?\n\nВаши миры и настройки не затрагиваются."
                : $"Установить {AppName} {Version}?\n\nПапка: {dir}\nПрава администратора не нужны."))
            return 0;

        if (!Runtime.IsDesktopRuntimeInstalled(DotnetMajor))
        {
            if (!silent && !Ui.Confirm(
                    $"Для работы нужен .NET {DotnetMajor} Desktop Runtime от Microsoft (≈ 60 МБ).\n\n" +
                    "Скачать и установить его сейчас? Windows попросит подтверждение."))
                return 0;
            Runtime.Install(DotnetMajor);
        }

        AppProcess.CloseAll(dir);

        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(Path.GetTempPath(), $"{AppName}-setup-{Guid.NewGuid():N}.zip");
        using (var fs = File.Create(zipPath)) payload.CopyTo(fs);
        try { Layout.Swap(dir, zipPath); }
        finally { Files.TryDelete(zipPath); }

        // Апдейтер — в корень папки установки
        var updaterSrc = Path.Combine(dir, "current", "Update.exe");
        var updaterDst = Path.Combine(dir, "Update.exe");
        if (File.Exists(updaterSrc)) Files.Retry(() => File.Copy(updaterSrc, updaterDst, overwrite: true));

        Shell.CreateShortcuts(currentExe);
        Registration.Register(dir, currentExe, Version);
        Log.Write("install ok: " + dir);

        if (!silent) Ui.Info($"{AppName} {Version} установлен.\nЯрлык — в меню «Пуск» и на рабочем столе.");
        Process.Start(new ProcessStartInfo(currentExe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(currentExe)! });
        return 0;
    }

    // ─────────────────────────── Обновление ───────────────────────────

    private static int ApplyUpdate(string zipPath, int pid, bool restart)
    {
        var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (!Directory.Exists(Path.Combine(dir, "current")))
            throw new InvalidOperationException("Update.exe должен лежать в папке установки рядом с папкой current.");
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Файл обновления не найден", zipPath);

        AppProcess.WaitForExit(pid, TimeSpan.FromSeconds(60));
        AppProcess.CloseAll(dir);

        Layout.Swap(dir, zipPath);
        Files.TryDelete(zipPath);

        var exe = Path.Combine(dir, "current", AppExe);
        var newVersion = FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0] ?? Version;
        Registration.UpdateVersion(newVersion);
        Log.Write("update ok → " + newVersion);

        if (restart)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        return 0;
    }

    // ─────────────────────────── Удаление ───────────────────────────

    private static int Uninstall(bool silent)
    {
        var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (!File.Exists(Path.Combine(dir, "current", AppExe)) && Directory.Exists(DefaultInstallDir))
            dir = DefaultInstallDir;

        if (!silent && !Ui.Confirm($"Удалить {AppName}?\n\nВаши файлы миров (*.loreforge) останутся на месте."))
            return 0;

        AppProcess.CloseAll(dir);
        Shell.RemoveShortcuts();
        Registration.Unregister();

        foreach (var sub in new[] { "current", "current.new", "current.old" })
            Files.TryDeleteDir(Path.Combine(dir, sub));

        // Себя удалить нельзя, пока работаем: поручаем это cmd через пару секунд
        Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{dir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(),
        });

        Log.Write("uninstall ok");
        if (!silent) Ui.Info($"{AppName} удалён.");
        return 0;
    }

    // ─────────────────────────── Аргументы ───────────────────────────

    private static bool Has(string[] args, string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string? Arg(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

/// <summary>Атомарная подмена папки current.</summary>
internal static class Layout
{
    public static void Swap(string dir, string zipPath)
    {
        var current = Path.Combine(dir, "current");
        var next = Path.Combine(dir, "current.new");
        var old = Path.Combine(dir, "current.old");

        Files.TryDeleteDir(next);
        Files.TryDeleteDir(old);

        ZipFile.ExtractToDirectory(zipPath, next, overwriteFiles: true);
        if (!File.Exists(Path.Combine(next, Program.AppExe)))
        {
            Files.TryDeleteDir(next);
            throw new InvalidDataException($"В архиве обновления нет {Program.AppExe}.");
        }

        if (Directory.Exists(current))
            Files.Retry(() => Directory.Move(current, old));

        try
        {
            Files.Retry(() => Directory.Move(next, current));
        }
        catch
        {
            if (!Directory.Exists(current) && Directory.Exists(old))
                Directory.Move(old, current); // откат
            throw;
        }

        Files.TryDeleteDir(old);
    }
}

internal static class AppProcess
{
    public static void WaitForExit(int pid, TimeSpan timeout)
    {
        if (pid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.WaitForExit(timeout)) p.Kill();
        }
        catch (ArgumentException) { /* уже завершился */ }
        catch (Exception ex) { Log.Write("WaitForExit: " + ex.Message); }
    }

    /// <summary>Закрывает запущенные копии программы из папки установки.</summary>
    public static void CloseAll(string installDir)
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Program.AppExe)))
        {
            using (p)
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (path == null || !path.StartsWith(installDir, StringComparison.OrdinalIgnoreCase)) continue;

                    p.CloseMainWindow(); // программа сама предложит сохранить мир
                    if (!p.WaitForExit(15000)) { p.Kill(); p.WaitForExit(5000); }
                }
                catch (Exception ex) { Log.Write("CloseAll: " + ex.Message); }
            }
        }
    }
}

internal static class Files
{
    public static void Retry(Action action, int attempts = 20)
    {
        for (var i = 1; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (i < attempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250); // антивирус или индексатор держит файл
            }
        }
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) { Log.Write("TryDelete: " + ex.Message); }
    }

    public static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Retry(() => Directory.Delete(path, recursive: true), 8); }
        catch (Exception ex) { Log.Write("TryDeleteDir: " + ex.Message); }
    }
}

internal static class Log
{
    public static readonly string FilePath = Path.Combine(Path.GetTempPath(), "Loreforge-setup.log");

    public static void Write(string message)
    {
        try { File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); }
        catch { }
    }
}
