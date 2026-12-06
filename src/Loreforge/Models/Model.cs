using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Loreforge.Models;

/// <summary>Базовый класс с уведомлениями об изменениях и глобальным событием «что-то поменялось».</summary>
public abstract class Model : INotifyPropertyChanged
{
    /// <summary>Срабатывает при любом изменении данных мира (sender, имя свойства).</summary>
    public static event Action<object, string>? AnyChanged;

    /// <summary>Отключает отслеживание изменений (во время загрузки файла).</summary>
    public static bool SuppressTracking { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = "", bool track = true)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        if (track) Touch(this, name);
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static void Touch(object sender, string what)
    {
        if (!SuppressTracking) AnyChanged?.Invoke(sender, what);
    }
}

/// <summary>Узел дерева рукописи: книга, глава или сцена.</summary>
public abstract class Node : Model
{
    private string _title = "";
    private bool _isSelected, _isExpanded;

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get => _title; set => Set(ref _title, value); }

    [JsonIgnore] public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value, track: false); }
    [JsonIgnore] public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value, track: false); }
}
