using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Loreforge.Models;

public sealed class World : Model
{
    private string _name = "Новый мир";

    public int SchemaVersion { get; set; } = 1;
    public string Name { get => _name; set => Set(ref _name, value); }

    /// <summary>Языки текста (рукопись хранится параллельно на каждом).</summary>
    public List<string> Languages { get; set; } = ["it", "ru"];

    public ObservableCollection<Book> Books { get; set; } = [];
    public ObservableCollection<Entity> Entities { get; set; } = [];

    public static World CreateNew()
    {
        var old = SuppressTracking;
        SuppressTracking = true;
        try
        {
            var w = new World();
            var book = new Book { Title = "Книга 1" };
            var chapter = new Chapter { Title = "Глава 1" };
            chapter.Scenes.Add(new Scene { Title = "Сцена 1" });
            book.Chapters.Add(chapter);
            w.Books.Add(book);
            return w;
        }
        finally { SuppressTracking = old; }
    }

    public IEnumerable<(Book Book, Chapter Chapter, Scene Scene)> AllScenes()
    {
        foreach (var b in Books)
            foreach (var c in b.Chapters)
                foreach (var s in c.Scenes)
                    yield return (b, c, s);
    }

    /// <summary>Возвращает книгу и главу, в которых находится узел.</summary>
    public (Book? Book, Chapter? Chapter) ParentsOf(Node node)
    {
        foreach (var b in Books)
        {
            if (ReferenceEquals(b, node)) return (null, null);
            foreach (var c in b.Chapters)
            {
                if (ReferenceEquals(c, node)) return (b, null);
                if (node is Scene s && c.Scenes.Contains(s)) return (b, c);
            }
        }
        return (null, null);
    }

    public string PathOf(Scene scene)
    {
        var (b, c) = ParentsOf(scene);
        return $"{b?.Title} › {c?.Title} › {scene.Title}";
    }
}

public sealed class Book : Node
{
    public ObservableCollection<Chapter> Chapters { get; set; } = [];
}

public sealed class Chapter : Node
{
    public ObservableCollection<Scene> Scenes { get; set; } = [];
}

public enum SceneStatus { Draft, Revision, Done }

public sealed class Scene : Node
{
    /// <summary>Языки текущего мира — нужны для пометки «нет перевода».</summary>
    public static IReadOnlyList<string> Languages { get; set; } = ["it", "ru"];

    private string _notes = "";
    private SceneStatus _status = SceneStatus.Draft;

    /// <summary>Текст сцены по языкам: "it" → "...", "ru" → "...".</summary>
    public Dictionary<string, string> Text { get; set; } = [];

    public string Notes { get => _notes; set => Set(ref _notes, value); }

    public SceneStatus Status
    {
        get => _status;
        set { if (Set(ref _status, value)) Raise(nameof(StatusColor)); }
    }

    public string GetText(string lang) => Text.TryGetValue(lang, out var t) ? t : "";

    public void SetText(string lang, string value)
    {
        var hadHint = TranslationHint;
        if (GetText(lang) == value) return;
        Text[lang] = value;
        Touch(this, nameof(Text));
        if (hadHint != TranslationHint) Raise(nameof(TranslationHint));
    }

    [JsonIgnore] public bool HasAnyText => Text.Values.Any(t => !string.IsNullOrWhiteSpace(t));

    /// <summary>"RU" — если на итальянском текст есть, а на русском нет (и наоборот).</summary>
    [JsonIgnore]
    public string TranslationHint
    {
        get
        {
            if (!HasAnyText) return "";
            var missing = Languages.Where(l => string.IsNullOrWhiteSpace(GetText(l))).ToList();
            return missing.Count == 0 ? "" : string.Join(" ", missing.Select(l => l.ToUpperInvariant()));
        }
    }

    [JsonIgnore]
    public string StatusColor => Status switch
    {
        SceneStatus.Done => "#4CAF7A",
        SceneStatus.Revision => "#D9A441",
        _ => "#7C7889",
    };

    public void RefreshTranslationHint() => Raise(nameof(TranslationHint));
}
