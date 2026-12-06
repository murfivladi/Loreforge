using System.Text.RegularExpressions;
using Loreforge.Models;

namespace Loreforge.Services;

public readonly record struct Mention(Entity Entity, int Index, int Length);

/// <summary>
/// Находит в тексте упоминания карточек по имени и псевдонимам.
/// Один общий regex со всеми именами (длинные первыми); каждое имя — отдельная группа,
/// по номеру группы определяется карточка. Границы слова — по Unicode-буквам,
/// поэтому работает и для итальянского ("dell'Etna"), и для русского.
/// Русские слова ищутся во всех падежах: «Этна» найдёт «Этны», «Этне», «Этну», «Этной».
/// </summary>
public sealed class MentionIndex
{
    private Regex? _regex;
    private Entity[] _groupEntity = [];

    // Падежные окончания (длинные первыми). Используются и для отсечения окончания у имени,
    // и как допустимые хвосты при поиске.
    private static readonly string[] RuEndings =
    [
        "иями", "ями", "ами", "ого", "его", "ому", "ему", "ыми", "ими", "иях",
        "ях", "ах", "ой", "ей", "ою", "ею", "ом", "ем", "ам", "ям", "ов", "ев", "ий", "ый",
        "ая", "яя", "ую", "юю", "ые", "ие", "ых", "их", "ым", "им", "ью",
        "а", "я", "о", "е", "ы", "и", "у", "ю", "ь", "й",
    ];

    private static readonly string EndingsPattern = "(?:" + string.Join("|", RuEndings) + ")?";
    private static readonly Regex Cyrillic = new(@"^[\p{IsCyrillic}\-]+$", RegexOptions.CultureInvariant);

    public void Rebuild(IEnumerable<Entity> entities)
    {
        var terms = new List<(string Term, Entity Entity)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities)
            foreach (var term in e.Terms())
                if (term.Length >= 2 && seen.Add(term))
                    terms.Add((term, e));

        if (terms.Count == 0) { _regex = null; _groupEntity = []; return; }

        terms.Sort((a, b) => b.Term.Length.CompareTo(a.Term.Length));
        _groupEntity = terms.Select(t => t.Entity).ToArray();

        var alternatives = terms.Select(t => "(" + TermPattern(t.Term) + ")");
        var pattern = @"(?<![\p{L}\p{N}_])(?:" + string.Join("|", alternatives) + @")(?![\p{L}\p{N}_])";
        _regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static string TermPattern(string term) =>
        string.Join(@"\s+", term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(WordPattern));

    private static string WordPattern(string word)
    {
        if (word.Length < 3 || !Cyrillic.IsMatch(word)) return Regex.Escape(word);
        var stem = word;
        foreach (var ending in RuEndings)
        {
            if (word.Length - ending.Length >= 3 && word.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
            {
                stem = word[..^ending.Length];
                break;
            }
        }
        return Regex.Escape(stem) + EndingsPattern;
    }

    public IEnumerable<Mention> Find(string text) => Find(text, 0, text?.Length ?? 0);

    /// <summary>Поиск в части текста (для подсветки только видимых строк).</summary>
    public IEnumerable<Mention> Find(string? text, int start, int length)
    {
        if (_regex is null || string.IsNullOrEmpty(text)) yield break;
        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        var m = _regex.Match(text, start, length);
        while (m.Success)
        {
            for (var g = 1; g < m.Groups.Count; g++)
            {
                if (m.Groups[g].Success)
                {
                    yield return new Mention(_groupEntity[g - 1], m.Index, m.Length);
                    break;
                }
            }
            m = m.NextMatch();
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
