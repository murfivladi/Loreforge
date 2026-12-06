using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Loreforge.Services;

namespace Loreforge.Views;

public enum DialogKind { Info, Question, Warning, Danger, Error }

/// <summary>Диалог в стиле приложения вместо системного MessageBox.</summary>
public partial class Dialog : Window
{
    private int _result = -1;

    private Dialog() => InitializeComponent();

    /// <summary>Возвращает индекс нажатой кнопки (0 — основная) или -1, если окно закрыто.</summary>
    public static int Show(Window? owner, string title, string message, DialogKind kind, params string[] buttons)
    {
        var d = new Dialog { Owner = owner?.IsVisible == true ? owner : null };
        if (d.Owner == null) d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.TitleText.Text = title;
        d.MessageText.Text = message;
        d.MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;

        (d.IconGlyph.Text, var accentKey, var softKey) = kind switch
        {
            DialogKind.Question => ("", "Accent", "AccentSoft"),
            DialogKind.Warning => ("", "Accent", "AccentSoft"),
            DialogKind.Danger => ("", "Danger", "DangerSoft"),
            DialogKind.Error => ("", "Danger", "DangerSoft"),
            _ => ("", "Accent", "AccentSoft"),
        };
        d.IconGlyph.SetResourceReference(ForegroundProperty, accentKey);
        d.IconBadge.SetResourceReference(Border.BackgroundProperty, softKey);

        if (buttons.Length == 0) buttons = ["OK"];
        // Основная кнопка — справа, остальные — левее
        for (var i = buttons.Length - 1; i >= 0; i--)
        {
            var index = i;
            var b = new Button
            {
                Content = buttons[i],
                MinWidth = 96,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = i == 0,
                IsCancel = i == buttons.Length - 1 && buttons.Length > 1,
            };
            b.SetResourceReference(StyleProperty,
                i == 0 ? (kind == DialogKind.Danger ? "DangerButton" : "PrimaryButton") : "SecondaryButton");
            b.Click += (_, _) => { d._result = index; d.Close(); };
            d.Buttons.Children.Insert(0, b);
        }

        d.SourceInitialized += (_, _) => ThemeService.StyleWindowFrame(d);
        d.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) d.Close(); };
        d.ShowDialog();
        return d._result;
    }

    public static void Info(Window? owner, string title, string message = "") =>
        Show(owner, title, message, DialogKind.Info, "OK");

    public static void Error(Window? owner, string title, string message) =>
        Show(owner, title, message, DialogKind.Error, "OK");

    public static bool Confirm(Window? owner, string title, string message, string yes, string no = "Отмена", bool danger = false) =>
        Show(owner, title, message, danger ? DialogKind.Danger : DialogKind.Question, yes, no) == 0;

    private void Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
