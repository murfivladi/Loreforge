using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;

namespace Loreforge.Update;

/// <summary>
/// Один исполняемый файл — несколько режимов:
///   LoreforgeSetup.exe [--silent]                 → установка (если внутри есть payload.zip)
///   Update.exe --apply zip --pid N [--restart]    → применить обновление
///   Update.exe --uninstall [--silent]             → удалить программу
///   Update.exe --render-preview dir               → нарисовать все экраны в BMP (для CI)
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
            // Важно: процесс, у которого рабочая папка внутри current\, не даёт Windows переименовать current.
            // Апдейтер наследует рабочую папку от Loreforge.exe, поэтому сразу уходим во временную папку.
            try { Directory.SetCurrentDirectory(Path.GetTempPath()); } catch { }

            Log.Write($"--- {AppName} setup/update {Version}: {string.Join(' ', args)}");

            if (Arg(args, "--render-preview") is { } previewDir)
            {
                Gui.RenderPreviews(previewDir);
                return 0;
            }

            if (Has(args, "--apply"))
            {
                var zip = Arg(args, "--apply") ?? throw new ArgumentException("--apply требует путь к zip");
                var pid = int.TryParse(Arg(args, "--pid"), out var p) ? p : 0;
                return ApplyUpdate(zip, pid, Has(args, "--restart"), Has(args, "--silent"));
            }

            if (Has(args, "--uninstall"))
                return Uninstall(Has(args, "--silent"));

            using var payload = typeof(Program).Assembly.GetManifestResourceStream("payload.zip");
            if (payload != null)
                return Install(payload, Has(args, "--silent"));

            Gui.Run(new GuiState
            {
                Heading = AppName,
                Text = "Это служебная программа обновления. Запускайте Loreforge из меню «Пуск».",
                Primary = "Закрыть",
                OnPrimary = Gui.Close,
            });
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
        var needRuntime = !Runtime.IsDesktopRuntimeInstalled(DotnetMajor);

        var zipPath = Path.Combine(Path.GetTempPath(), $"{AppName}-setup-{Guid.NewGuid():N}.zip");
        using (var fs = File.Create(zipPath)) payload.CopyTo(fs);

        void Work(Action<string, double> report)
        {
            if (needRuntime)
                Runtime.Install(DotnetMajor, (text, p) => report(text, p * 0.45));

            double b = needRuntime ? 0.45 : 0;
            report("Закрываю запущенный Loreforge…", b + 0.02);
            AppProcess.CloseAll(dir);

            Directory.CreateDirectory(dir);
            Layout.Swap(dir, zipPath, p => report("Копирую файлы…", b + 0.05 + p * (0.85 - b)));

            var updaterSrc = Path.Combine(dir, "current", "Update.exe");
            var updaterDst = Path.Combine(dir, "Update.exe");
            if (File.Exists(updaterSrc)) Files.Retry(() => File.Copy(updaterSrc, updaterDst, overwrite: true));

            report("Создаю ярлыки…", 0.92);
            Shell.CreateShortcuts(currentExe);
            report("Регистрирую программу…", 0.97);
            Registration.Register(dir, currentExe, Version);
            report("Готово", 1);
            Log.Write("install ok: " + dir);
        }

        try
        {
            if (silent)
            {
                Work((_, _) => { });
                return 0;
            }

            var details = new List<string> { $"Версия {Version}  ·  {dir}" };
            if (needRuntime) details.Add($".NET {DotnetMajor} Desktop Runtime будет загружен с сайта Microsoft (≈ 60 МБ).");
            details.Add("Права администратора не нужны.");

            var state = new GuiState
            {
                Heading = reinstall ? "Переустановить Loreforge" : "Установить Loreforge",
                Text = "Студия мироздателя для писателей: рукопись, кодекс и связи вашего мира.",
                Detail = string.Join("\n", details),
                Primary = reinstall ? "Переустановить" : "Установить",
                Secondary = "Отмена",
            };
            state.OnPrimary = () => Gui.RunWork(
                "Устанавливаю Loreforge", "Это займёт несколько секунд.",
                Work,
                onSuccess: () => Gui.Set(s =>
                {
                    s.Heading = "Готово!";
                    s.Text = "Loreforge установлен. Ярлыки — в меню «Пуск» и на рабочем столе.";
                    s.Detail = "";
                    s.Progress = -1;
                    s.Primary = "Запустить";
                    s.Secondary = "Закрыть";
                    s.OnPrimary = () => { Launch(currentExe); Gui.Close(); };
                    s.OnSecondary = Gui.Close;
                }));
            state.OnSecondary = Gui.Close;

            Gui.Run(state);
            return 0;
        }
        finally
        {
            Files.TryDelete(zipPath);
        }
    }

    // ─────────────────────────── Обновление ───────────────────────────

    private static int ApplyUpdate(string zipPath, int pid, bool restart, bool silent)
    {
        var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (!Directory.Exists(Path.Combine(dir, "current")))
            throw new InvalidOperationException("Update.exe должен лежать в папке установки рядом с папкой current.");
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Файл обновления не найден", zipPath);

        var exe = Path.Combine(dir, "current", AppExe);

        void Work(Action<string, double> report)
        {
            report("Жду, пока Loreforge закроется…", 0.03);
            AppProcess.WaitForExit(pid, TimeSpan.FromSeconds(60));
            AppProcess.CloseAll(dir);

            Layout.Swap(dir, zipPath, p => report("Распаковываю новую версию…", 0.08 + p * 0.82));
            Files.TryDelete(zipPath);

            var newVersion = FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0] ?? Version;
            Registration.UpdateVersion(newVersion);
            report($"Версия {newVersion} установлена", 1);
            Log.Write("update ok → " + newVersion);
        }

        if (silent)
        {
            Work((_, _) => { });
            if (restart) Launch(exe);
            return 0;
        }

        var state = new GuiState { Busy = true, Heading = "Обновляю Loreforge", Progress = 0 };
        Gui.Run(state, onShown: () => Gui.RunWork(
            "Обновляю Loreforge", "Программа перезапустится сама через пару секунд.",
            Work,
            onSuccess: () =>
            {
                if (restart) Launch(exe);
                Thread.Sleep(400);
                Gui.Close();
            },
            onError: ex => Gui.Set(s =>
            {
                s.Busy = false;
                s.Heading = "Обновление не удалось";
                s.Text = ex.Message + "\nПредыдущая версия осталась на месте.";
                s.Detail = "Подробности в журнале: " + Log.FilePath;
                s.Progress = -1;
                s.Primary = "Запустить Loreforge";
                s.Secondary = "Закрыть";
                s.OnPrimary = () => { if (File.Exists(exe)) Launch(exe); Gui.Close(); };
                s.OnSecondary = Gui.Close;
            })));
        return 0;
    }

    // ─────────────────────────── Удаление ───────────────────────────

    private static int Uninstall(bool silent)
    {
        var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (!File.Exists(Path.Combine(dir, "current", AppExe)) && Directory.Exists(DefaultInstallDir))
            dir = DefaultInstallDir;

        var removed = false;

        void Work(Action<string, double> report)
        {
            report("Закрываю Loreforge…", 0.1);
            AppProcess.CloseAll(dir);
            report("Убираю ярлыки и записи в реестре…", 0.35);
            Shell.RemoveShortcuts();
            Registration.Unregister();
            report("Удаляю файлы…", 0.6);
            foreach (var sub in new[] { "current", "current.new", "current.old" })
                Files.TryDeleteDir(Path.Combine(dir, sub));
            report("Готово", 1);
            removed = true;
            Log.Write("uninstall ok");
        }

        if (silent)
        {
            Work((_, _) => { });
        }
        else
        {
            var state = new GuiState
            {
                Heading = "Удалить Loreforge?",
                Text = "Программа будет удалена с компьютера. Ваши миры (*.loreforge) останутся на месте.",
                Detail = dir,
                Primary = "Удалить",
                Secondary = "Отмена",
                Danger = true,
            };
            state.OnPrimary = () => Gui.RunWork("Удаляю Loreforge", "Это быстро.", Work,
                onSuccess: () => Gui.Set(s =>
                {
                    s.Danger = false;
                    s.Heading = "Loreforge удалён";
                    s.Text = "Спасибо, что писали вместе с нами. Ваши миры остались на месте.";
                    s.Detail = "";
                    s.Progress = -1;
                    s.Primary = "Закрыть";
                    s.Secondary = null;
                    s.OnPrimary = Gui.Close;
                }));
            state.OnSecondary = Gui.Close;
            Gui.Run(state);
        }

        // Себя удалить нельзя, пока работаем: поручаем это cmd после выхода
        if (removed)
        {
            Process.Start(new ProcessStartInfo("cmd.exe",
                $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{dir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = Path.GetTempPath(),
            });
        }
        return 0;
    }

    private static void Launch(string exe)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        }
        catch (Exception ex) { Log.Write("Launch: " + ex.Message); }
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
    public static void Swap(string dir, string zipPath, Action<double>? progress = null)
    {
        var current = Path.Combine(dir, "current");
        var next = Path.Combine(dir, "current.new");
        var old = Path.Combine(dir, "current.old");

        Files.TryDeleteDir(next);
        Files.TryDeleteDir(old);

        Extract(zipPath, next, progress);
        if (!File.Exists(Path.Combine(next, Program.AppExe)))
        {
            Files.TryDeleteDir(next);
            throw new InvalidDataException($"В архиве обновления нет {Program.AppExe}.");
        }

        if (Directory.Exists(current) && !TryMoveDir(current, old))
        {
            // Папку current держит какой-то процесс (её рабочая папка или открытый проводник).
            // Переименовать саму папку нельзя, но её содержимое — можно: меняем файлы поштучно.
            Log.Write("Swap: current занята, переношу содержимое поштучно");
            SwapContents(current, next, old);
            Files.TryDeleteDir(next);
            Files.TryDeleteDir(old);
            progress?.Invoke(1);
            return;
        }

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
        progress?.Invoke(1);
    }

    private static bool TryMoveDir(string from, string to)
    {
        try
        {
            Files.Retry(() => Directory.Move(from, to), 12);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write("TryMoveDir: " + ex.Message);
            return false;
        }
    }

    /// <summary>Старое содержимое current → current.old, новое из current.new → current. При сбое — откат.</summary>
    private static void SwapContents(string current, string next, string old)
    {
        Directory.CreateDirectory(old);
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var target = Path.Combine(old, Path.GetFileName(entry));
                if (Directory.Exists(entry)) Files.Retry(() => Directory.Move(entry, target));
                else Files.Retry(() => File.Move(entry, target));
                moved.Add((entry, target));
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(next))
            {
                var target = Path.Combine(current, Path.GetFileName(entry));
                if (Directory.Exists(entry)) Files.Retry(() => Directory.Move(entry, target));
                else Files.Retry(() => File.Move(entry, target));
            }
        }
        catch
        {
            // Откат: убираем частично перенесённое новое и возвращаем старое
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if (moved.Any(m => string.Equals(m.From, entry, StringComparison.OrdinalIgnoreCase))) continue;
                try { if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry); } catch { }
            }
            foreach (var (from, to) in moved)
            {
                try { if (Directory.Exists(to)) Directory.Move(to, from); else File.Move(to, from, overwrite: true); } catch { }
            }
            throw;
        }
    }

    private static void Extract(string zipPath, string target, Action<double>? progress)
    {
        Directory.CreateDirectory(target);
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        long total = Math.Max(1, zip.Entries.Sum(e => e.Length)), done = 0;
        foreach (var entry in zip.Entries)
        {
            var path = Path.GetFullPath(Path.Combine(target, entry.FullName));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Недопустимый путь в архиве: " + entry.FullName);
            if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: true);
            done += entry.Length;
            progress?.Invoke((double)done / total);
        }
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
