using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Loreforge.Update;

/// <summary>Окна сообщений Windows — без WPF/WinForms, чтобы exe оставался крошечным (NativeAOT).</summary>
internal static partial class Ui
{
    private const uint MB_OK = 0x0, MB_YESNO = 0x4, MB_ICONERROR = 0x10, MB_ICONQUESTION = 0x20,
        MB_ICONINFORMATION = 0x40, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
    private const int IDYES = 6;

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint hWnd, string text, string caption, uint type);

    public static void Info(string text) =>
        MessageBox(0, text, Program.AppName, MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST);

    public static void Error(string text) =>
        MessageBox(0, text, Program.AppName, MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST);

    public static bool Confirm(string text) =>
        MessageBox(0, text, Program.AppName, MB_YESNO | MB_ICONQUESTION | MB_SETFOREGROUND | MB_TOPMOST) == IDYES;
}

/// <summary>Проверка и установка .NET Desktop Runtime.</summary>
internal static class Runtime
{
    public static bool IsDesktopRuntimeInstalled(int major)
    {
        var roots = new[]
        {
            Environment.GetEnvironmentVariable("ProgramW6432"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
        };
        foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r)).Distinct())
        {
            var shared = root!.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App")
                : Path.Combine(root, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
            if (Directory.Exists(shared) &&
                Directory.EnumerateDirectories(shared).Any(d => Path.GetFileName(d).StartsWith(major + ".", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    public static void Install(int major, Action<string, double>? report = null)
    {
        var url = $"https://aka.ms/dotnet/{major}.0/windowsdesktop-runtime-win-x64.exe";
        var file = Path.Combine(Path.GetTempPath(), $"windowsdesktop-runtime-{major}-win-x64.exe");
        Log.Write("download runtime: " + url);

        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
        using (var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            using var src = resp.Content.ReadAsStream();
            using var dst = File.Create(file);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                dst.Write(buffer, 0, read);
                done += read;
                if (total > 0)
                    report?.Invoke($"Загружаю .NET {major} Desktop Runtime… {done / 1048576} из {total / 1048576} МБ",
                        0.8 * done / total);
            }
        }

        report?.Invoke($"Устанавливаю .NET {major} Desktop Runtime — подтвердите запрос Windows…", 0.85);
        using var p = Process.Start(new ProcessStartInfo(file, "/install /quiet /norestart")
        {
            UseShellExecute = true,
            Verb = "runas", // установщик Microsoft ставит runtime для всей системы
        }) ?? throw new InvalidOperationException("Не удалось запустить установщик .NET");
        p.WaitForExit();
        Files.TryDelete(file);

        // 0 — успех, 3010 — успех, нужна перезагрузка, 1638 — уже установлена более новая версия
        if (p.ExitCode is not (0 or 3010 or 1638))
            throw new InvalidOperationException($"Установщик .NET завершился с кодом {p.ExitCode}.");
        if (!IsDesktopRuntimeInstalled(major))
            throw new InvalidOperationException(".NET Desktop Runtime так и не появился в системе.");
    }
}

/// <summary>Ярлыки в «Пуске» и на рабочем столе.</summary>
internal static class Shell
{
    private static string StartMenuLink => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName + ".lnk");

    private static string DesktopLink => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Program.AppName + ".lnk");

    public static void CreateShortcuts(string targetExe)
    {
        var workDir = Path.GetDirectoryName(targetExe)!;
        var script = string.Join(';',
            "$w=New-Object -ComObject WScript.Shell",
            Link(StartMenuLink, targetExe, workDir),
            Link(DesktopLink, targetExe, workDir));
        RunPowerShell(script);
    }

    public static void RemoveShortcuts()
    {
        Files.TryDelete(StartMenuLink);
        Files.TryDelete(DesktopLink);
    }

    private static string Link(string lnk, string target, string workDir) =>
        $"$s=$w.CreateShortcut('{Q(lnk)}');$s.TargetPath='{Q(target)}';$s.WorkingDirectory='{Q(workDir)}';" +
        $"$s.IconLocation='{Q(target)},0';$s.Description='{Program.AppName}';$s.Save()";

    private static string Q(string s) => s.Replace("'", "''");

    private static void RunPowerShell(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi);
        if (p != null && !p.WaitForExit(30000)) p.Kill();
        if (p is { ExitCode: not 0 }) Log.Write("shortcut powershell exit " + p.ExitCode);
    }
}

/// <summary>Запись в «Приложения и возможности» и связь с файлами .loreforge (всё в HKCU).</summary>
internal static partial class Registration
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Loreforge";
    private const string ProgId = "Loreforge.World";
    private const string Ext = ".loreforge";

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
    private const int SHCNE_ASSOCCHANGED = 0x08000000;

    public static void Register(string dir, string exe, string version)
    {
        var updater = Path.Combine(dir, "Update.exe");
        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", Program.AppName);
            k.SetValue("DisplayVersion", version);
            k.SetValue("Publisher", Program.Publisher);
            k.SetValue("DisplayIcon", exe + ",0");
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", $"\"{updater}\" --uninstall");
            k.SetValue("QuietUninstallString", $"\"{updater}\" --uninstall --silent");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            k.SetValue("EstimatedSize", (int)(DirSize(dir) / 1024), RegistryValueKind.DWord);
            k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        }

        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Ext}"))
            k.SetValue("", ProgId);
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
            k.SetValue("", "Мир Loreforge");
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\DefaultIcon"))
            k.SetValue("", exe + ",0");
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\shell\open\command"))
            k.SetValue("", $"\"{exe}\" \"%1\"");

        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, 0, 0);
    }

    public static void UpdateVersion(string version)
    {
        using var k = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
        k?.SetValue("DisplayVersion", version);
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false);
        using (var k = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{Ext}", writable: true))
        {
            if (k?.GetValue("") as string == ProgId)
            {
                k.Close();
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{Ext}", throwOnMissingSubKey: false);
            }
        }
        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, 0, 0);
    }

    private static long DirSize(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch { return 0; }
    }
}
