using System.Text.Json.Serialization;

namespace Loreforge.Models;

public enum EntityType { Character, Place, Faction, Item, Event, Concept }

public sealed record EntityTypeInfo(EntityType Value, string Label, string Color);

public static class EntityTypes
{
    public static readonly EntityTypeInfo[] All =
    [
        new(EntityType.Character, "Персонаж", "#E0795B"),
        new(EntityType.Place,     "Место",    "#4A9E7F"),
        new(EntityType.Faction,   "Фракция",  "#8A6FD1"),
        new(EntityType.Item,      "Предмет",  "#D4A853"),
        new(EntityType.Event,     "Событие",  "#4F8FD6"),
        new(EntityType.Concept,   "Понятие",  "#9A9A9A"),
    ];

    public static EntityTypeInfo Of(EntityType t) => All.First(x => x.Value == t);
}

/// <summary>Карточка кодекса: персонаж, место, фракция и т.д.</summary>
public sealed class Entity : Model
{
    private string _name = "";
    private EntityType _type = EntityType.Character;
    private List<string> _aliases = [];
    private string _description = "";

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get => _name; set => Set(ref _name, value); }

    public EntityType Type
    {
        get => _type;
        set
        {
            if (Set(ref _type, value))
            {
                Raise(nameof(TypeLabel));
                Raise(nameof(TypeColor));
            }
        }
    }

    /// <summary>Другие имена и формы: прозвища, перевод на другой язык ("Арвен"), склонения.</summary>
    public List<string> Aliases
    {
        get => _aliases;
        set { if (Set(ref _aliases, value ?? [])) Raise(nameof(AliasesText)); }
    }

    public string Description { get => _description; set => Set(ref _description, value); }

    [JsonIgnore]
    public string AliasesText
    {
        get => string.Join(", ", _aliases);
        set => Aliases = (value ?? "")
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [JsonIgnore] public string TypeLabel => EntityTypes.Of(Type).Label;
    [JsonIgnore] public string TypeColor => EntityTypes.Of(Type).Color;

    /// <summary>Все имена, по которым карточка ищется в тексте.</summary>
    public IEnumerable<string> Terms()
    {
        if (!string.IsNullOrWhiteSpace(Name)) yield return Name.Trim();
        foreach (var a in _aliases)
            if (!string.IsNullOrWhiteSpace(a)) yield return a.Trim();
    }
}
