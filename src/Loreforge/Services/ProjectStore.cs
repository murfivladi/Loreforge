using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loreforge.Models;

namespace Loreforge.Services;

/// <summary>
/// Мир хранится одним JSON-файлом *.loreforge — человекочитаемым (кириллица без \u-экранирования),
/// поэтому его удобно класть в Git, Dropbox или OneDrive.
/// </summary>
public static class ProjectStore
{
    public const string Extension = ".loreforge";
    public const string DialogFilter = "Миры Loreforge (*.loreforge)|*.loreforge|Все файлы (*.*)|*.*";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    public static World Load(string path)
    {
        var old = Model.SuppressTracking;
        Model.SuppressTracking = true;
        try
        {
            using var fs = File.OpenRead(path);
            var world = JsonSerializer.Deserialize<World>(fs, Json)
                        ?? throw new InvalidDataException("Файл пустой или повреждён.");
            if (world.Languages.Count == 0) world.Languages = ["it", "ru"];
            return world;
        }
        finally { Model.SuppressTracking = old; }
    }

    /// <summary>Атомарное сохранение: пишем во временный файл, затем подменяем (с резервной копией .bak).</summary>
    public static void Save(World world, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, world, Json);
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
            File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tmp, path);
    }
}
