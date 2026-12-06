using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Loreforge.Services;

namespace Loreforge.Controls;

/// <summary>
/// Подсвечивает упоминания карточек прямо в тексте редактора: мягкая заливка цветом типа
/// и подчёркивание. Рисуется поверх TextBox только для видимых строк, поэтому не тормозит
/// даже на длинных сценах.
/// </summary>
public sealed class MentionHighlighter : Adorner
{
    private readonly TextBox _box;
    private readonly Func<MentionIndex> _index;
    private readonly Dictionary<string, (Brush Fill, Pen Line)> _paint = [];

    public bool Enabled { get; set; } = true;

    public MentionHighlighter(TextBox box, Func<MentionIndex> index) : base(box)
    {
        _box = box;
        _index = index;
        IsHitTestVisible = false;
        box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => Refresh()));
        box.TextChanged += (_, _) => Refresh();
        box.SizeChanged += (_, _) => Refresh();
    }

    /// <summary>Перерисовать после того, как TextBox пересчитает раскладку.</summary>
    public void Refresh() =>
        Dispatcher.BeginInvoke(InvalidateVisual, System.Windows.Threading.DispatcherPriority.Loaded);

    protected override void OnRender(DrawingContext dc)
    {
        if (!Enabled || !_box.IsLoaded || _box.ActualWidth < 1 || string.IsNullOrEmpty(_box.Text)) return;

        int first, last;
        try
        {
            first = _box.GetFirstVisibleLineIndex();
            last = _box.GetLastVisibleLineIndex();
        }
        catch { return; }
        if (first < 0 || last < 0) return;

        var text = _box.Text;
        var start = Math.Max(0, _box.GetCharacterIndexFromLineIndex(first) - 64);
        var endLineStart = _box.GetCharacterIndexFromLineIndex(last);
        var end = Math.Min(text.Length, endLineStart + _box.GetLineLength(last) + 64);
        if (end <= start) return;

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, _box.ActualWidth, _box.ActualHeight)));
        foreach (var m in _index().Find(text, start, end - start))
        {
            var (fill, line) = PaintFor(m.Entity.TypeColor);
            foreach (var r in SegmentRects(m.Index, m.Length))
            {
                var box = new Rect(r.X - 1, r.Y + 1, r.Width + 2, Math.Max(0, r.Height - 2));
                dc.DrawRoundedRectangle(fill, null, box, 3, 3);
                dc.DrawLine(line, new Point(box.Left + 1, box.Bottom), new Point(box.Right - 1, box.Bottom));
            }
        }
        dc.Pop();
    }

    /// <summary>Прямоугольники упоминания по строкам (имя может переноситься).</summary>
    private IEnumerable<Rect> SegmentRects(int index, int length)
    {
        Rect? current = null;
        for (var i = index; i < index + length; i++)
        {
            Rect a, b;
            try
            {
                a = _box.GetRectFromCharacterIndex(i);
                b = _box.GetRectFromCharacterIndex(i, trailingEdge: true);
            }
            catch { yield break; }
            if (a.IsEmpty || b.IsEmpty) continue;

            var charRect = new Rect(new Point(a.Left, a.Top), new Point(Math.Max(a.Left, b.Left), a.Bottom));
            if (current is { } c && Math.Abs(c.Top - charRect.Top) < 0.5)
            {
                current = Rect.Union(c, charRect);
            }
            else
            {
                if (current is { } done && done.Width > 0) yield return done;
                current = charRect;
            }
        }
        if (current is { } tail && tail.Width > 0) yield return tail;
    }

    private (Brush, Pen) PaintFor(string hex)
    {
        var key = hex + (ThemeService.IsDark ? "d" : "l");
        if (_paint.TryGetValue(key, out var p)) return p;
        var c = (Color)ColorConverter.ConvertFromString(hex);
        var fill = new SolidColorBrush(Color.FromArgb(ThemeService.IsDark ? (byte)0x2E : (byte)0x26, c.R, c.G, c.B));
        fill.Freeze();
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0xD0, c.R, c.G, c.B)), 1.6);
        pen.Freeze();
        return _paint[key] = (fill, pen);
    }
}
