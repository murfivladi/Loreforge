using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Loreforge.Services;

public sealed record UpdateInfo(
    Version Version, string Tag, string Notes, string PageUrl,
    string? ZipUrl, string? SumsUrl, bool IsNewer);

/// <summary>
/// Автообновление через GitHub Releases.
/// Структура установки (её создаёт LoreforgeSetup.exe):
///   %LocalAppData%\Programs\Loreforge\
///       Update.exe          ← апдейтер
///       current\Loreforge.exe
/// Приложение скачивает новый zip, проверяет SHA-256 и передаёт его в Update.exe,
/// который дожидается закрытия программы, подменяет папку current и запускает новую версию.
/// </summary>
public static class UpdateService
{
    public const string ZipAssetName = "Loreforge-win-x64.zip";
    public const string SumsAssetName = "SHA256SUMS.txt";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Loreforge/{CurrentVersion.ToString(3)}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    public static string Repo =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepo")?.Value ?? "";

    public static bool RepoConfigured => Repo.Contains('/') && !Repo.StartsWith("OWNER/", StringComparison.Ordinal);

    public static Version CurrentVersion => Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0));

    /// <summary>Корень установки, если программа запущена из установленной копии; иначе null (портативный/отладочный запуск).</summary>
    public static string? InstallRoot
    {
        get
        {
            var baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (!string.Equals(Path.GetFileName(baseDir), "current", StringComparison.OrdinalIgnoreCase)) return null;
            var root = Path.GetDirectoryName(baseDir);
            return root != null && File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
        }
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null; // релизов ещё нет
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseTag(tag, out var version)) return null;

        string? zip = null, sums = null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var url = asset.GetProperty("browser_download_url").GetString();
            if (name == ZipAssetName) zip = url;
            else if (name == SumsAssetName) sums = url;
        }

        return new UpdateInfo(
            version, tag,
            root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            root.TryGetProperty("html_url", out var page) ? page.GetString() ?? "" : $"https://github.com/{Repo}/releases",
            zip, sums,
            IsNewer: version > CurrentVersion);
    }

    public static async Task DownloadAndLaunchUpdaterAsync(UpdateInfo info, IProgress<int>? progress, CancellationToken ct = default)
    {
        var root = InstallRoot ?? throw new InvalidOperationException("Автообновление доступно только в установленной версии.");
        if (info.ZipUrl is null) throw new InvalidOperationException($"В релизе {info.Tag} нет файла {ZipAssetName}.");
        if (info.SumsUrl is null) throw new InvalidOperationException($"В релизе {info.Tag} нет {SumsAssetName} — обновление без проверки отклонено.");

        var zipPath = Path.Combine(Path.GetTempPath(), $"Loreforge-{info.Version.ToString(3)}.zip");

        using (var resp = await Http.GetAsync(info.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zipPath);
            var buffer = new byte[81920];
            long done = 0;
            int read, lastPct = -1;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0)
                {
                    var pct = (int)(done * 100 / total);
                    if (pct != lastPct) { lastPct = pct; progress?.Report(pct); }
                }
            }
        }

        // Проверка контрольной суммы
        var sums = await Http.GetStringAsync(info.SumsUrl, ct);
        var expected = sums.Split('\n')
            .Select(l => l.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*').Trim() == ZipAssetName)?[0];
        if (expected is null)
            throw new InvalidDataException($"В {SumsAssetName} нет строки для {ZipAssetName}.");

        string actual;
        await using (var fs = File.OpenRead(zipPath))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));

        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(zipPath);
            throw new InvalidDataException("Контрольная сумма не совпала — файл обновления повреждён. Попробуйте ещё раз.");
        }

        // Рабочая папка — НЕ current\: иначе Windows не даст апдейтеру переименовать её
        var psi = new ProcessStartInfo(Path.Combine(root, "Update.exe"))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(),
        };
        psi.ArgumentList.Add("--apply");
        psi.ArgumentList.Add(zipPath);
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("--restart");
        Process.Start(psi);
    }

    /// <summary>
    /// Update.exe не может заменить сам себя, поэтому новая версия апдейтера приезжает внутри current\,
    /// а приложение при запуске копирует её в корень.
    /// </summary>
    public static async Task SyncUpdaterAsync()
    {
        var root = InstallRoot;
        if (root is null) return;
        await Task.Delay(TimeSpan.FromSeconds(5)); // даём старому Update.exe завершиться
        try
        {
            var fresh = Path.Combine(AppContext.BaseDirectory, "Update.exe");
            var installed = Path.Combine(root, "Update.exe");
            if (!File.Exists(fresh)) return;
            if (File.Exists(installed) && Hash(fresh) == Hash(installed)) return;
            File.Copy(fresh, installed, overwrite: true);
            Settings.Log("Update.exe обновлён");
        }
        catch (Exception ex) { Settings.Log("SyncUpdater: " + ex.Message); }

        static string Hash(string path)
        {
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
    }

    public static void OpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static bool TryParseTag(string tag, out Version version)
    {
        var s = tag.TrimStart('v', 'V');
        var dash = s.IndexOfAny(['-', '+']);
        if (dash >= 0) s = s[..dash];
        if (Version.TryParse(s, out var v)) { version = Normalize(v); return true; }
        version = new Version(0, 0, 0);
        return false;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
