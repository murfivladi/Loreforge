using System.IO;
using System.Text.Json;

namespace Loreforge.Services;

/// <summary>Настройки пользователя: %AppData%\Loreforge\settings.json</summary>
public sealed class Settings
{
    public string? LastFile { get; set; }
    public string Language { get; set; } = "it";
    public string? SkippedVersion { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool Maximized { get; set; }

    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Loreforge");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* битые настройки — начинаем с чистых */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* не критично */ }
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(Path.Combine(Dir, "loreforge.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }
}
