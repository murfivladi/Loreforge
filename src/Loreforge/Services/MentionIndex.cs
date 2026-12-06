using System.Text.RegularExpressions;
using Loreforge.Models;

namespace Loreforge.Services;

public readonly record struct Mention(Entity Entity, int Index, int Length);

/// <summary>
/// Находит в тексте упоминания карточек по имени и псевдонимам.
/// Один общий regex со всеми именами (длинные первыми), границы слова — по Unicode-буквам,
/// поэтому работает и для итальянского ("dell'Etna"), и для русского.
/// </summary>
public sealed class MentionIndex
{
    private Regex? _regex;
    private Dictionary<string, Entity> _byTerm = new(StringComparer.OrdinalIgnoreCase);

    public void Rebuild(IEnumerable<Entity> entities)
    {
        var map = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities)
            foreach (var term in e.Terms())
                if (term.Length >= 2) map.TryAdd(term, e);

        _byTerm = map;
        if (map.Count == 0) { _regex = null; return; }

        var alternatives = map.Keys
            .OrderByDescending(k => k.Length)
            .Select(k => Regex.Escape(k).Replace(@"\ ", @"\s+"));
        var pattern = @"(?<![\p{L}\p{N}_])(?:" + string.Join("|", alternatives) + @")(?![\p{L}\p{N}_])";
        _regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public IEnumerable<Mention> Find(string text)
    {
        if (_regex is null || string.IsNullOrEmpty(text)) yield break;
        foreach (Match m in _regex.Matches(text))
        {
            var key = Regex.Replace(m.Value, @"\s+", " ");
            if (_byTerm.TryGetValue(key, out var e) || _byTerm.TryGetValue(m.Value, out e))
                yield return new Mention(e, m.Index, m.Length);
        }
    }

    public Dictionary<Entity, int> Count(string text)
    {
        var result = new Dictionary<Entity, int>();
        foreach (var m in Find(text))
            result[m.Entity] = result.GetValueOrDefault(m.Entity) + 1;
        return result;
    }

    public Mention? At(string text, int charIndex)
    {
        foreach (var m in Find(text))
            if (charIndex >= m.Index && charIndex <= m.Index + m.Length) return m;
        return null;
    }
}

public static class TextStats
{
    private static readonly Regex WordRx = new(@"[\p{L}\p{N}]+(?:['’\-][\p{L}\p{N}]+)*", RegexOptions.CultureInvariant);

    public static int Words(string? text) => string.IsNullOrEmpty(text) ? 0 : WordRx.Count(text);
}
