using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Loreforge.Controls;
using Loreforge.Models;
using Loreforge.Services;
using Loreforge.Views;
using Microsoft.Win32;

namespace Loreforge;

public sealed record MentionRow(Entity Entity, int Count);
public sealed record BacklinkRow(Scene Scene, string Path, int Count);
public sealed record TypeFilterItem(string Label, EntityType? Type, string Color);
public sealed record OverviewRow(Node Node, string Title, string Meta, string Words, string Dot);

public sealed record SearchHit(
    string Glyph, string GlyphColor, string Title, string Subtitle, string Badge,
    Scene? Scene = null, Entity? Entity = null, string? Lang = null, int Index = -1, int Length = 0);

public partial class MainWindow : Window
{
    private readonly Settings _settings = Settings.Load();
    private readonly MentionIndex _index = new();
    private readonly ObservableCollection<MentionRow> _sceneMentions = [];
    private readonly ObservableCollection<BacklinkRow> _backlinks = [];
    private readonly ObservableCollection<SearchHit> _searchHits = [];
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _autosaveTimer;
    private MentionHighlighter? _highlighter;

    private World _world = null!;
    private string? _path;
    private bool _dirty;
    private string _lang = "it";
    private Node? _node;
    private Scene? _scene;
    private Entity? _entity;
    private ICollectionView? _codexView;
    private bool _loadingText, _reindexPending, _selectingEntity, _closingForUpdate, _settingStatus;
    private UpdateInfo? _pendingUpdate;

    private static readonly Dictionary<string, string> LanguageNames = new()
    {
        ["it"] = "итальянский", ["ru"] = "русский", ["en"] = "английский",
    };

    public MainWindow(string? fileToOpen)
    {
        InitializeComponent();

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshDerived(); };
        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _autosaveTimer.Tick += (_, _) => { _autosaveTimer.Stop(); if (_dirty && _path != null) Save(); };

        SceneMentionsList.ItemsSource = _sceneMentions;
        BacklinksList.ItemsSource = _backlinks;
        SearchResults.ItemsSource = _searchHits;
        EntityTypeChips.ItemsSource = EntityTypes.All;
        TypeFilter.ItemsSource = new[] { new TypeFilterItem("Все", null, "") }
            .Concat(EntityTypes.All.Select(t => new TypeFilterItem(t.Label, t.Value, t.Color))).ToList();
        TypeFilter.SelectedIndex = 0;

        VersionText.Text = "Loreforge " + UpdateService.CurrentVersion.ToString(3) +
                           (UpdateService.InstallRoot == null ? " · портативный запуск" : "");

        Model.AnyChanged += OnModelChanged;
        Closing += OnClosing;
        Loaded += OnLoaded;
        SourceInitialized += (_, _) =>
        {
            ThemeService.StyleWindowFrame(this);
            if (App.ScreenshotMode) AllowOversizeWindow();
        };
        StateChanged += (_, _) => UpdateWindowState();
        ThemeService.Changed += () => { UpdateThemeButton(); _highlighter?.Refresh(); };
        UpdateThemeButton();
        if (_settings.Maximized) WindowState = WindowState.Maximized;

        var file = fileToOpen ?? _settings.LastFile;
        if (file != null && File.Exists(file)) TryOpen(file);
        else LoadWorld(World.CreateNew(), null);
    }

    // ═══════════════════════════ Окно ═══════════════════════════

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateWindowState()
    {
        var max = WindowState == WindowState.Maximized;
        // В развёрнутом окне WindowChrome выходит за край экрана — компенсируем.
        var b = SystemParameters.WindowResizeBorderThickness;
        Root.Padding = max ? new Thickness(b.Left + 4, b.Top + 4, b.Right + 4, b.Bottom + 4) : new Thickness(0);
        MaxButton.Content = max ? "" : "";
        if (WindowState != WindowState.Minimized)
        {
            _settings.Maximized = max;
            _settings.Save();
        }
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        _settings.Theme = ThemeService.IsDark ? AppTheme.Light : AppTheme.Dark;
        _settings.Save();
        ThemeService.Apply(_settings.Theme);
    }

    private void UpdateThemeButton() => ThemeButton.Content = ThemeService.IsDark ? "" : "";

    private void FileMenu_Click(object sender, RoutedEventArgs e) => FileMenu.IsOpen = true;
    private void AddMenu_Click(object sender, RoutedEventArgs e) => AddMenu.IsOpen = true;
    private void NodeMenu_Click(object sender, RoutedEventArgs e) => NodeMenu.IsOpen = true;

    private void CloseMenus() => AddMenu.IsOpen = NodeMenu.IsOpen = FileMenu.IsOpen = false;

    // ═══════════════════════════ Загрузка и сохранение ═══════════════════════════

    private void LoadWorld(World world, string? path)
    {
        _world = world;
        _path = path;
        Scene.Languages = world.Languages;

        Tree.ItemsSource = world.Books;
        WorldName.DataContext = world;

        _codexView = CollectionViewSource.GetDefaultView(world.Entities);
        _codexView.Filter = CodexFilter;
        _codexView.SortDescriptions.Clear();
        _codexView.SortDescriptions.Add(new SortDescription(nameof(Entity.Name), ListSortDirection.Ascending));
        CodexList.ItemsSource = _codexView;

        _lang = world.Languages.Contains(_settings.Language) ? _settings.Language : world.Languages[0];
        BuildLanguageSwitch();
        ApplyEditorLanguage();

        _index.Rebuild(world.Entities);
        SelectEntity(null);

        var first = world.AllScenes().FirstOrDefault();
        if (first.Scene != null) SelectNode(first.Scene);
        else ShowNode(null);

        if (path != null) { _settings.LastFile = path; _settings.Save(); }

        _dirty = false;
        UpdateTitle();
        UpdateTotals();
        SetSaveState(path == null ? "Не сохранено" : "Открыт " + Path.GetFileName(path), path == null ? "#D9A441" : "#4CAF7A");
    }

    private void BuildLanguageSwitch()
    {
        LangPanel.Children.Clear();
        foreach (var lang in _world.Languages)
        {
            var rb = new RadioButton
            {
                Content = lang.ToUpperInvariant(),
                GroupName = "Lang",
                Tag = lang,
                Padding = new Thickness(10, 3, 10, 3),
                IsChecked = lang == _lang,
                ToolTip = LanguageNames.GetValueOrDefault(lang, lang),
            };
            rb.SetResourceReference(StyleProperty, "Segment");
            rb.Checked += (_, _) => SwitchLanguage(lang);
            LangPanel.Children.Add(rb);
        }
    }

    private void TryOpen(string path)
    {
        try
        {
            LoadWorld(ProjectStore.Load(path), path);
        }
        catch (Exception ex)
        {
            Settings.Log("Open failed: " + ex);
            Dialog.Error(this, "Не удалось открыть мир", $"{path}\n\n{ex.Message}");
            LoadWorld(World.CreateNew(), null);
        }
    }

    private bool Save()
    {
        if (_path == null) return SaveAs();
        try
        {
            ProjectStore.Save(_world, _path);
            _dirty = false;
            _autosaveTimer.Stop();
            SetSaveState($"Сохранено в {DateTime.Now:HH:mm}", "#4CAF7A");
            UpdateTitle();
            UpdateTotals();
            return true;
        }
        catch (Exception ex)
        {
            Settings.Log("Save failed: " + ex);
            SetSaveState("Ошибка сохранения", "#E5534B");
            Dialog.Error(this, "Не удалось сохранить", ex.Message);
            return false;
        }
    }

    private bool SaveAs()
    {
        var dlg = new SaveFileDialog
        {
            Filter = ProjectStore.DialogFilter,
            DefaultExt = ProjectStore.Extension,
            FileName = SafeFileName(_world.Name) + ProjectStore.Extension,
        };
        if (dlg.ShowDialog(this) != true) return false;
        _path = dlg.FileName;
        _settings.LastFile = _path;
        _settings.Save();
        return Save();
    }

    /// <summary>true — можно продолжать (сохранено или пользователь отказался), false — отмена.</summary>
    private bool ConfirmDiscard()
    {
        if (!_dirty) return true;
        if (_path != null) return Save();
        var r = Dialog.Show(this, $"Сохранить мир «{_world.Name}»?",
            "Мир ещё ни разу не сохранялся. Без сохранения изменения пропадут.",
            DialogKind.Question, "Сохранить", "Не сохранять", "Отмена");
        return r switch { 0 => SaveAs(), 1 => true, _ => false };
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (!ConfirmDiscard()) return;
        LoadWorld(World.CreateNew(), null);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = ProjectStore.DialogFilter };
        if (dlg.ShowDialog(this) == true) TryOpen(dlg.FileName);
    }

    private void Save_Click(object sender, RoutedEventArgs e) { CloseMenus(); Save(); }
    private void SaveAs_Click(object sender, RoutedEventArgs e) { CloseMenus(); SaveAs(); }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingForUpdate || App.ScreenshotMode) return;
        if (!ConfirmDiscard()) e.Cancel = true;
    }

    private void OnModelChanged(object sender, string property)
    {
        _dirty = true;
        UpdateTitle();
        SetSaveState("Изменено", "#D9A441");
        if (_path != null) { _autosaveTimer.Stop(); _autosaveTimer.Start(); }

        if (sender is Entity && property is nameof(Entity.Name) or nameof(Entity.Aliases))
            _reindexPending = true;
        if (sender is Node node && property == nameof(Node.Title) && node == _node)
            UpdateBreadcrumb();
        ScheduleRefresh();
    }

    private void SetSaveState(string text, string color)
    {
        SaveState.Text = text;
        SaveDot.Fill = (Brush)new BrushConverter().ConvertFromString(color)!;
    }

    private void UpdateTitle() => Title = $"{(_dirty ? "• " : "")}{_world.Name} — Loreforge";

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(s) ? "Мир" : s;
    }

    // ═══════════════════════════ Дерево рукописи ═══════════════════════════

    private Node? SelectedNode => Tree.SelectedItem as Node;

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        ShowNode(e.NewValue as Node);

    private void ShowNode(Node? node)
    {
        _node = node;
        _scene = node as Scene;
        NodeTitle.DataContext = node;
        NotesBox.DataContext = _scene;
        NotesBox.IsEnabled = _scene != null;

        var hasWorldContent = _world.Books.Count > 0;
        EmptyState.Visibility = node == null && !hasWorldContent ? Visibility.Visible : Visibility.Collapsed;
        NodeTitle.Visibility = SceneMeta.Visibility = node == null ? Visibility.Collapsed : Visibility.Visible;

        _loadingText = true;
        Editor.Text = _scene?.GetText(_lang) ?? "";
        _loadingText = false;
        Editor.Visibility = _scene != null ? Visibility.Visible : Visibility.Collapsed;
        StatusHost.Visibility = _scene != null ? Visibility.Visible : Visibility.Collapsed;

        if (_scene != null)
        {
            _settingStatus = true;
            (_scene.Status switch
            {
                SceneStatus.Done => StatusDone,
                SceneStatus.Revision => StatusRevision,
                _ => StatusDraft,
            }).IsChecked = true;
            _settingStatus = false;
        }

        ShowOverview(node);
        UpdateBreadcrumb();
        RefreshSceneMentions();
        UpdateSceneWords();
        _highlighter?.Refresh();
    }

    private void ShowOverview(Node? node)
    {
        var rows = new List<OverviewRow>();
        switch (node)
        {
            case Book b:
                foreach (var c in b.Chapters)
                {
                    var words = c.Scenes.Sum(s => TextStats.Words(s.GetText(_lang)));
                    var done = c.Scenes.Count(s => s.Status == SceneStatus.Done);
                    rows.Add(new OverviewRow(c, c.Title, $"Сцен: {c.Scenes.Count} · готово: {done}",
                        $"{words:N0} сл.", done == c.Scenes.Count && c.Scenes.Count > 0 ? "#4CAF7A" : "#7C7889"));
                }
                break;
            case Chapter ch:
                foreach (var s in ch.Scenes)
                {
                    var hint = s.TranslationHint;
                    rows.Add(new OverviewRow(s, s.Title,
                        (s.Status switch { SceneStatus.Done => "Готово", SceneStatus.Revision => "Правка", _ => "Черновик" }) +
                        (hint.Length > 0 ? $" · нет текста: {hint}" : ""),
                        $"{TextStats.Words(s.GetText(_lang)):N0} сл.", s.StatusColor));
                }
                break;
        }
        OverviewList.ItemsSource = rows;
        OverviewList.Visibility = node is Book or Chapter ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Overview_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (OverviewList.SelectedItem is OverviewRow row) SelectNode(row.Node);
    }

    private void UpdateBreadcrumb()
    {
        var (book, chapter) = _node == null ? (null, null) : _world.ParentsOf(_node);
        Breadcrumb.Text = _node switch
        {
            Scene => $"{book?.Title}  ›  {chapter?.Title}",
            Chapter => $"{book?.Title}  ›  глава",
            Book => "Книга",
            _ => "",
        };
        UpdateSceneMeta();
    }

    private void UpdateSceneMeta()
    {
        SceneMeta.Text = _node switch
        {
            Scene => $"{LanguageNames.GetValueOrDefault(_lang, _lang).ToUpperInvariant()}  ·  {TextStats.Words(Editor.Text):N0} слов  ·  {_sceneMentions.Count} в кодексе",
            Chapter c => $"{c.Scenes.Count} сцен  ·  {c.Scenes.Sum(s => TextStats.Words(s.GetText(_lang))):N0} слов",
            Book b => $"{b.Chapters.Count} глав  ·  {b.Chapters.SelectMany(c => c.Scenes).Sum(s => TextStats.Words(s.GetText(_lang))):N0} слов",
            _ => "",
        };
    }

    private void SelectNode(Node node)
    {
        var (book, chapter) = _world.ParentsOf(node);
        if (book != null) book.IsExpanded = true;
        if (chapter != null) chapter.IsExpanded = true;
        if (node is Book or Chapter) node.IsExpanded = true;
        node.IsSelected = true;
        if (Tree.SelectedItem != node) ShowNode(node);
    }

    private Book? CurrentBook() => SelectedNode switch
    {
        Book b => b,
        Node n when _world.ParentsOf(n).Book is { } b => b,
        _ => _world.Books.LastOrDefault(),
    };

    private Chapter? CurrentChapter() => SelectedNode switch
    {
        Chapter c => c,
        Scene s => _world.ParentsOf(s).Chapter,
        Book b => b.Chapters.LastOrDefault(),
        _ => _world.Books.LastOrDefault()?.Chapters.LastOrDefault(),
    };

    private void AddBook_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var book = new Book { Title = $"Книга {_world.Books.Count + 1}" };
        var chapter = new Chapter { Title = "Глава 1" };
        var scene = new Scene { Title = "Сцена 1" };
        chapter.Scenes.Add(scene);
        book.Chapters.Add(chapter);
        _world.Books.Add(book);
        Model.Touch(_world, "Books");
        SelectNode(scene);
    }

    private void AddChapter_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var book = CurrentBook();
        if (book == null) { AddBook_Click(sender, e); return; }
        var chapter = new Chapter { Title = $"Глава {book.Chapters.Count + 1}" };
        var scene = new Scene { Title = "Сцена 1" };
        chapter.Scenes.Add(scene);

        var index = SelectedNode is Chapter sel ? book.Chapters.IndexOf(sel) + 1
                  : SelectedNode is Scene s && _world.ParentsOf(s).Chapter is { } pc ? book.Chapters.IndexOf(pc) + 1
                  : book.Chapters.Count;
        book.Chapters.Insert(index, chapter);
        Model.Touch(book, "Chapters");
        SelectNode(scene);
    }

    private void AddScene_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var chapter = CurrentChapter();
        if (chapter == null) { AddChapter_Click(sender, e); return; }
        var scene = new Scene { Title = $"Сцена {chapter.Scenes.Count + 1}" };
        var index = SelectedNode is Scene sel && chapter.Scenes.Contains(sel)
            ? chapter.Scenes.IndexOf(sel) + 1
            : chapter.Scenes.Count;
        chapter.Scenes.Insert(index, scene);
        Model.Touch(chapter, "Scenes");
        SelectNode(scene);
        Dispatcher.BeginInvoke(() => { NodeTitle.Focus(); NodeTitle.SelectAll(); }, DispatcherPriority.Background);
    }

    private void DeleteNode_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var node = SelectedNode;
        if (node == null) return;
        var what = node switch { Book => "книгу", Chapter => "главу", _ => "сцену" };
        if (!Dialog.Confirm(this, $"Удалить {what} «{node.Title}»?",
                "Всё содержимое будет удалено. Если файл мира сохранён, предыдущая версия останется в резервной копии .bak.",
                "Удалить", danger: true)) return;

        var (book, chapter) = _world.ParentsOf(node);
        switch (node)
        {
            case Book b: _world.Books.Remove(b); break;
            case Chapter c: book?.Chapters.Remove(c); break;
            case Scene s: chapter?.Scenes.Remove(s); break;
        }
        Model.Touch(_world, "Delete");
        ShowNode(null);
        _reindexPending = true;
        ScheduleRefresh();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) { CloseMenus(); MoveSelected(-1); }
    private void MoveDown_Click(object sender, RoutedEventArgs e) { CloseMenus(); MoveSelected(+1); }

    private void MoveSelected(int delta)
    {
        var node = SelectedNode;
        if (node == null) return;
        var (book, chapter) = _world.ParentsOf(node);
        var moved = node switch
        {
            Book b => Move(_world.Books, b, delta),
            Chapter c when book != null => Move(book.Chapters, c, delta),
            Scene s when chapter != null => Move(chapter.Scenes, s, delta),
            _ => false,
        };
        if (moved)
        {
            Model.Touch(_world, "Order");
            SelectNode(node);
        }
    }

    private static bool Move<T>(ObservableCollection<T> list, T item, int delta)
    {
        var i = list.IndexOf(item);
        var j = i + delta;
        if (i < 0 || j < 0 || j >= list.Count) return false;
        list.Move(i, j);
        return true;
    }

    private void Status_Checked(object sender, RoutedEventArgs e)
    {
        if (_settingStatus || _scene == null || sender is not RadioButton { Tag: string tag }) return;
        _scene.Status = Enum.Parse<SceneStatus>(tag);
    }

    // ═══════════════════════════ Редактор ═══════════════════════════

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingText || _scene == null) return;
        _scene.SetText(_lang, Editor.Text);
    }

    private void SwitchLanguage(string lang)
    {
        if (lang == _lang) return;
        _lang = lang;
        _settings.Language = lang;
        _settings.Save();
        foreach (RadioButton rb in LangPanel.Children) rb.IsChecked = (string)rb.Tag == lang;
        ApplyEditorLanguage();
        ShowNode(_node);
        UpdateTotals();
    }

    private void ApplyEditorLanguage()
    {
        var tag = _lang switch { "it" => "it-IT", "ru" => "ru-RU", "en" => "en-US", _ => _lang };
        try { Editor.Language = XmlLanguage.GetLanguage(tag); } catch { }
    }

    private void Editor_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        var idx = Editor.GetCharacterIndexFromPoint(e.GetPosition(Editor), snapToText: true);
        if (idx < 0) return;
        if (_index.At(Editor.Text, idx) is { } m)
        {
            SelectEntity(m.Entity);
            e.Handled = true;
        }
    }

    private void UpdateSceneWords()
    {
        SceneWords.Text = _scene == null ? "Сцена не выбрана" : $"Сцена: {TextStats.Words(Editor.Text):N0} слов";
        UpdateSceneMeta();
    }

    private void UpdateTotals()
    {
        var total = _world.AllScenes().Sum(x => TextStats.Words(x.Scene.GetText(_lang)));
        TotalWords.Text = $"Всего {_lang.ToUpperInvariant()}: {total:N0} слов · {_world.Entities.Count} карточек";
    }

    // ═══════════════════════════ Упоминания и связи ═══════════════════════════

    private void ScheduleRefresh()
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private void RefreshDerived()
    {
        if (_reindexPending)
        {
            _reindexPending = false;
            _index.Rebuild(_world.Entities);
            _codexView?.Refresh();
            _highlighter?.Refresh();
        }
        RefreshSceneMentions();
        RefreshBacklinks();
        UpdateSceneWords();
    }

    private void RefreshSceneMentions()
    {
        _sceneMentions.Clear();
        if (_scene == null)
        {
            SceneMentionsHeader.Text = "Откройте сцену, чтобы увидеть, кто и что в ней упомянуто.";
            return;
        }
        foreach (var (entity, count) in _index.Count(Editor.Text).OrderByDescending(p => p.Value).ThenBy(p => p.Key.Name))
            _sceneMentions.Add(new MentionRow(entity, count));

        SceneMentionsHeader.Text = _sceneMentions.Count == 0
            ? "Пока никого. Добавьте карточки в кодекс — имена в тексте найдутся сами."
            : $"Упомянуто в сцене: {_sceneMentions.Count}";
    }

    private void RefreshBacklinks()
    {
        _backlinks.Clear();
        if (_entity == null) return;

        var total = 0;
        foreach (var (_, _, scene) in _world.AllScenes())
        {
            var count = scene.Text.Values.Sum(t => _index.Find(t).Count(m => m.Entity == _entity));
            if (count == 0) continue;
            total += count;
            _backlinks.Add(new BacklinkRow(scene, _world.PathOf(scene), count));
        }
        BacklinksHeader.Text = total == 0
            ? "УПОМИНАНИЙ ПОКА НЕТ"
            : $"УПОМИНАНИЯ · {total} В {_backlinks.Count} {Plural(_backlinks.Count, "СЦЕНЕ", "СЦЕНАХ", "СЦЕНАХ")}";
    }

    private static string Plural(int n, string one, string few, string many)
    {
        var m10 = n % 10; var m100 = n % 100;
        return m10 == 1 && m100 != 11 ? one : m10 is >= 2 and <= 4 && m100 is < 12 or > 14 ? few : many;
    }

    private void SceneMentions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SceneMentionsList.SelectedItem is MentionRow row) SelectEntity(row.Entity);
    }

    private void Backlink_DoubleClick(object sender, MouseButtonEventArgs e) => GoToBacklink();

    private void Backlink_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) GoToBacklink();
    }

    private void GoToBacklink()
    {
        if (BacklinksList.SelectedItem is not BacklinkRow row || _entity == null) return;
        var entity = _entity;
        var scene = row.Scene;
        var lang = _index.Find(scene.GetText(_lang)).Any(m => m.Entity == entity)
            ? _lang
            : _world.Languages.FirstOrDefault(l => _index.Find(scene.GetText(l)).Any(m => m.Entity == entity)) ?? _lang;
        var hit = _index.Find(scene.GetText(lang)).FirstOrDefault(m => m.Entity == entity);
        Navigate(scene, lang, hit.Entity != null ? hit.Index : -1, hit.Length);
    }

    /// <summary>Открыть сцену на нужном языке и выделить фрагмент.</summary>
    private void Navigate(Scene scene, string lang, int index, int length)
    {
        if (lang != _lang) SwitchLanguage(lang);
        SelectNode(scene);
        Dispatcher.BeginInvoke(() =>
        {
            if (_scene != scene) ShowNode(scene);
            Editor.Focus();
            if (index >= 0 && index + length <= Editor.Text.Length)
            {
                Editor.Select(index, length);
                var line = Editor.GetLineIndexFromCharacterIndex(index);
                Editor.ScrollToLine(Math.Max(0, line - 3));
            }
        }, DispatcherPriority.Background);
    }

    // ═══════════════════════════ Правая панель и кодекс ═══════════════════════════

    private void RightTab_Checked(object sender, RoutedEventArgs e)
    {
        if (ScenePanel == null) return; // ещё строится разметка
        ScenePanel.Visibility = TabScene.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CodexPanel.Visibility = TabCodex.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NotesPanel.Visibility = TabNotes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool CodexFilter(object o)
    {
        if (o is not Entity e) return false;
        if (TypeFilter.SelectedItem is TypeFilterItem { Type: { } t } && e.Type != t) return false;
        var q = CodexSearch.Text.Trim();
        return q.Length == 0 || e.Terms().Any(term => term.Contains(q, StringComparison.CurrentCultureIgnoreCase));
    }

    private void CodexSearch_TextChanged(object sender, TextChangedEventArgs e) => _codexView?.Refresh();
    private void TypeFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => _codexView?.Refresh();

    private void CodexList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_selectingEntity && CodexList.SelectedItem is Entity entity) SelectEntity(entity);
    }

    private void SelectEntity(Entity? entity)
    {
        _entity = entity;
        EntityCard.DataContext = entity;
        EntityCard.Visibility = entity == null ? Visibility.Collapsed : Visibility.Visible;
        EntityEmpty.Visibility = entity == null ? Visibility.Visible : Visibility.Collapsed;

        _selectingEntity = true;
        try { CodexList.SelectedItem = entity; }
        finally { _selectingEntity = false; }

        RefreshBacklinks();
    }

    private void AddEntity_Click(object sender, RoutedEventArgs e)
    {
        var type = TypeFilter.SelectedItem is TypeFilterItem { Type: { } t } ? t : EntityType.Character;
        CreateEntity("Новая карточка", type, focusName: true);
    }

    private void EntityFromSelection_Click(object sender, RoutedEventArgs e) => EntityFromSelection();

    private void EntityFromSelection()
    {
        var text = Editor.SelectedText.Trim().Trim('.', ',', ';', ':', '!', '?', '«', '»', '"', '\'');
        if (text.Length < 2 || text.Contains('\n'))
        {
            Dialog.Info(this, "Выделите имя в тексте",
                "Выделите в рукописи имя персонажа, места или предмета и нажмите Ctrl+E — появится карточка.");
            return;
        }
        var existing = _world.Entities.FirstOrDefault(x => x.Terms().Any(t => t.Equals(text, StringComparison.CurrentCultureIgnoreCase)));
        if (existing != null) { SelectEntity(existing); return; }
        CreateEntity(text, EntityType.Character, focusName: false);
    }

    private void CreateEntity(string name, EntityType type, bool focusName)
    {
        var entity = new Entity { Name = name, Type = type };
        _world.Entities.Add(entity);
        Model.Touch(_world, "Entities");
        _reindexPending = true;

        if (!CodexFilter(entity)) { CodexSearch.Text = ""; TypeFilter.SelectedIndex = 0; }
        TabCodex.IsChecked = true;
        SelectEntity(entity);
        CodexList.ScrollIntoView(entity);
        RefreshDerived();
        UpdateTotals();

        if (focusName)
            Dispatcher.BeginInvoke(() => { EntityName.Focus(); EntityName.SelectAll(); }, DispatcherPriority.Background);
    }

    private void DeleteEntity_Click(object sender, RoutedEventArgs e)
    {
        if (_entity == null) return;
        if (!Dialog.Confirm(this, $"Удалить карточку «{_entity.Name}»?",
                "Текст рукописи не изменится — пропадут только сама карточка и её подсветка.", "Удалить", danger: true)) return;
        _world.Entities.Remove(_entity);
        Model.Touch(_world, "Entities");
        SelectEntity(null);
        _reindexPending = true;
        RefreshDerived();
        UpdateTotals();
    }

    // ═══════════════════════════ Поиск по миру (Ctrl+F) ═══════════════════════════

    private void OpenSearch_Click(object sender, RoutedEventArgs e) => OpenSearch();

    private void OpenSearch()
    {
        CloseMenus();
        SearchOverlay.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(Editor.SelectedText) && !Editor.SelectedText.Contains('\n'))
            SearchBox.Text = Editor.SelectedText.Trim();
        RunSearch();
        Dispatcher.BeginInvoke(() => { SearchBox.Focus(); SearchBox.SelectAll(); }, DispatcherPriority.Input);
    }

    private void CloseSearch()
    {
        SearchOverlay.Visibility = Visibility.Collapsed;
        Editor.Focus();
    }

    private void SearchOverlay_MouseDown(object sender, MouseButtonEventArgs e) => CloseSearch();
    private void SearchCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RunSearch();

    private void RunSearch()
    {
        _searchHits.Clear();
        var q = SearchBox.Text.Trim();
        if (q.Length < 2)
        {
            SearchEmpty.Text = "Введите хотя бы два символа: имя, слово или фразу на любом языке.";
            SearchEmpty.Visibility = Visibility.Visible;
            return;
        }

        const int limit = 60;
        foreach (var e in _world.Entities.Where(e => e.Terms().Any(t => t.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
                     .OrderBy(e => e.Name).Take(8))
        {
            _searchHits.Add(new SearchHit("", e.TypeColor, e.Name,
                string.IsNullOrWhiteSpace(e.Description) ? e.TypeLabel : e.TypeLabel + " · " + OneLine(e.Description, 90),
                "КАРТОЧКА", Entity: e));
        }

        foreach (var (_, _, scene) in _world.AllScenes())
        {
            if (_searchHits.Count >= limit) break;
            var path = _world.PathOf(scene);
            if (scene.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                _searchHits.Add(new SearchHit("", "#A29FB0", scene.Title, path, "СЦЕНА", Scene: scene, Lang: _lang));

            foreach (var lang in _world.Languages)
            {
                var text = scene.GetText(lang);
                var idx = text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase);
                while (idx >= 0 && _searchHits.Count < limit)
                {
                    _searchHits.Add(new SearchHit("", "#A29FB0", Snippet(text, idx, q.Length), path,
                        lang.ToUpperInvariant(), Scene: scene, Lang: lang, Index: idx, Length: q.Length));
                    idx = text.IndexOf(q, idx + q.Length, StringComparison.CurrentCultureIgnoreCase);
                }
            }
        }

        SearchEmpty.Text = "Ничего не найдено.";
        SearchEmpty.Visibility = _searchHits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_searchHits.Count > 0) SearchResults.SelectedIndex = 0;
        SearchFooter.Text = $"Найдено: {_searchHits.Count}{(_searchHits.Count >= limit ? "+" : "")}     ↑ ↓  выбрать     Enter  открыть     Esc  закрыть";
    }

    private static string Snippet(string text, int index, int length)
    {
        var start = Math.Max(0, index - 40);
        var end = Math.Min(text.Length, index + length + 60);
        var s = OneLine(text[start..end], 200);
        return (start > 0 ? "…" : "") + s + (end < text.Length ? "…" : "");
    }

    private static string OneLine(string s, int max)
    {
        var one = string.Join(' ', s.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return one.Length > max ? one[..max] + "…" : one;
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                if (_searchHits.Count > 0) SearchResults.SelectedIndex = Math.Min(_searchHits.Count - 1, SearchResults.SelectedIndex + 1);
                SearchResults.ScrollIntoView(SearchResults.SelectedItem);
                e.Handled = true; break;
            case Key.Up:
                if (_searchHits.Count > 0) SearchResults.SelectedIndex = Math.Max(0, SearchResults.SelectedIndex - 1);
                SearchResults.ScrollIntoView(SearchResults.SelectedItem);
                e.Handled = true; break;
            case Key.Enter:
                OpenSearchHit(SearchResults.SelectedItem as SearchHit);
                e.Handled = true; break;
            case Key.Escape:
                CloseSearch();
                e.Handled = true; break;
        }
    }

    private void SearchResults_DoubleClick(object sender, MouseButtonEventArgs e) => OpenSearchHit(SearchResults.SelectedItem as SearchHit);
    private void SearchResults_MouseUp(object sender, MouseButtonEventArgs e) => OpenSearchHit(SearchResults.SelectedItem as SearchHit);

    private void OpenSearchHit(SearchHit? hit)
    {
        if (hit == null) return;
        SearchOverlay.Visibility = Visibility.Collapsed;
        if (hit.Entity != null)
        {
            TabCodex.IsChecked = true;
            SelectEntity(hit.Entity);
        }
        else if (hit.Scene != null)
        {
            Navigate(hit.Scene, hit.Lang ?? _lang, hit.Index, hit.Length);
        }
    }

    // ═══════════════════════════ Горячие клавиши ═══════════════════════════

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchOverlay.Visibility == Visibility.Visible) { CloseSearch(); e.Handled = true; return; }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (!ctrl) return;

        switch (e.Key)
        {
            case Key.S when shift: SaveAs(); break;
            case Key.S: Save(); break;
            case Key.O: Open_Click(this, e); break;
            case Key.N when shift: AddScene_Click(this, e); break;
            case Key.N: New_Click(this, e); break;
            case Key.E: EntityFromSelection(); break;
            case Key.F: OpenSearch(); break;
            default: return;
        }
        e.Handled = true;
    }

    // ═══════════════════════════ Запуск и обновления ═══════════════════════════

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateWindowState();
        if (AdornerLayer.GetAdornerLayer(Editor) is { } layer)
        {
            _highlighter = new MentionHighlighter(Editor, () => _index);
            layer.Add(_highlighter);
            _highlighter.Refresh();
        }

        if (App.ScreenshotMode || UpdateService.InstallRoot == null || !UpdateService.RepoConfigured) return;
        _ = UpdateService.SyncUpdaterAsync();
        await Task.Delay(TimeSpan.FromSeconds(3));
        await CheckForUpdates(silent: true);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        await CheckForUpdates(silent: false);
    }

    private async Task CheckForUpdates(bool silent)
    {
        if (!UpdateService.RepoConfigured)
        {
            if (!silent)
                Dialog.Info(this, "Локальная сборка", "Репозиторий обновлений не задан. Автообновление работает в версиях, собранных GitHub Actions.");
            return;
        }

        UpdateInfo? info;
        try { info = await UpdateService.CheckAsync(); }
        catch (Exception ex)
        {
            Settings.Log("Update check failed: " + ex.Message);
            if (!silent) Dialog.Error(this, "Не удалось проверить обновления", ex.Message);
            return;
        }

        var current = UpdateService.CurrentVersion.ToString(3);
        if (info == null)
        {
            if (!silent) Dialog.Info(this, "Опубликованных версий пока нет");
            return;
        }
        if (!info.IsNewer)
        {
            if (!silent) Dialog.Info(this, "У вас последняя версия", $"Loreforge {current}");
            return;
        }
        if (silent && _settings.SkippedVersion == info.Tag) return;

        _pendingUpdate = info;
        UpdatePillText.Text = $"Версия {info.Version.ToString(3)}";
        UpdatePill.Visibility = Visibility.Visible;
        if (!silent) await OfferUpdate();
    }

    private async void UpdatePill_Click(object sender, RoutedEventArgs e) => await OfferUpdate();

    private async Task OfferUpdate()
    {
        if (_pendingUpdate is not { } info) return;
        var current = UpdateService.CurrentVersion.ToString(3);
        var notes = string.IsNullOrWhiteSpace(info.Notes) ? "" : "\n\n" + OneLine(info.Notes, 400);

        if (UpdateService.InstallRoot == null)
        {
            if (Dialog.Show(this, $"Доступна версия {info.Version.ToString(3)}",
                    $"У вас {current}. Автообновление работает в установленной версии — скачайте установщик со страницы релиза.{notes}",
                    DialogKind.Info, "Открыть страницу", "Закрыть") == 0)
                UpdateService.OpenUrl(info.PageUrl);
            return;
        }

        var choice = Dialog.Show(this, $"Обновить Loreforge до {info.Version.ToString(3)}?",
            $"Сейчас у вас {current}. Мир сохранится, программа перезапустится через несколько секунд.{notes}",
            DialogKind.Question, "Обновить", "Позже", "Пропустить версию");
        if (choice == 2)
        {
            _settings.SkippedVersion = info.Tag;
            _settings.Save();
            UpdatePill.Visibility = Visibility.Collapsed;
            return;
        }
        if (choice != 0) return;

        if (_dirty && !(_path != null ? Save() : SaveAs())) return;

        UpdatePill.IsEnabled = false;
        var progress = new Progress<int>(p => UpdatePillText.Text = $"Загрузка {p}%");
        try
        {
            await UpdateService.DownloadAndLaunchUpdaterAsync(info, progress);
            UpdatePillText.Text = "Перезапуск…";
            _closingForUpdate = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Settings.Log("Update failed: " + ex);
            UpdatePill.IsEnabled = true;
            UpdatePillText.Text = $"Версия {info.Version.ToString(3)}";
            Dialog.Error(this, "Обновление не удалось", ex.Message);
        }
    }

    // ═══════════════════════════ Скриншоты для CI ═══════════════════════════

    /// <summary>Снимает несколько состояний окна в PNG (используется GitHub Actions для проверки дизайна).</summary>
    public async Task CaptureScreenshotsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await Settle();

        foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
        {
            ThemeService.Apply(theme);
            var suffix = theme == AppTheme.Dark ? "dark" : "light";

            // 1. Сцена + карточка
            var scene = _world.AllScenes().Skip(1).Select(x => x.Scene).FirstOrDefault() ?? _world.AllScenes().First().Scene;
            SelectNode(scene);
            await Settle();
            if (_sceneMentions.FirstOrDefault() is { } first) SelectEntity(first.Entity);
            await Settle();
            Save(Path.Combine(dir, $"main-{suffix}.png"));

            // 2. Кодекс
            TabCodex.IsChecked = true;
            await Settle();
            Save(Path.Combine(dir, $"codex-{suffix}.png"));
            TabScene.IsChecked = true;

            // 3. Поиск
            OpenSearch();
            SearchBox.Text = _world.Entities.FirstOrDefault()?.Name ?? "a";
            await Settle();
            Save(Path.Combine(dir, $"search-{suffix}.png"));
            CloseSearch();

            // 4. Обзор книги
            if (_world.Books.FirstOrDefault() is { } book) SelectNode(book);
            await Settle();
            Save(Path.Combine(dir, $"book-{suffix}.png"));

            // 5. Диалог
            if (theme == AppTheme.Dark)
            {
                var dlg = Dispatcher.BeginInvoke(() => Dialog.Show(this, "Удалить сцену «Il fumo della Kalsa»?",
                    "Всё содержимое будет удалено. Если файл мира сохранён, предыдущая версия останется в резервной копии .bak.",
                    DialogKind.Danger, "Удалить", "Отмена"));
                await Settle(600);
                var w = Application.Current.Windows.OfType<Dialog>().FirstOrDefault();
                if (w != null) { SaveElement(w, Path.Combine(dir, "dialog-dark.png")); w.Close(); }
                await dlg.Task;
            }
        }
    }

    private async Task Settle(int ms = 400)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(ms);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private void Save(string file)
    {
        _highlighter?.InvalidateVisual();
        UpdateLayout();
        SaveElement(this, file);
    }

    /// <summary>В режиме скриншотов разрешаем окну быть больше экрана сервера CI (1024×768).</summary>
    private void AllowOversizeWindow()
    {
        var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
        src.AddHook((nint hwnd, int msg, nint wParam, nint lParam, ref bool handled) =>
        {
            if (msg == 0x0024) // WM_GETMINMAXINFO
            {
                System.Runtime.InteropServices.Marshal.WriteInt32(lParam, 32, 4000); // ptMaxTrackSize.x
                System.Runtime.InteropServices.Marshal.WriteInt32(lParam, 36, 4000); // ptMaxTrackSize.y
                handled = true;
            }
            return 0;
        });
    }

    private static void SaveElement(Window w, string file, Size? forced = null)
    {
        // Корень шаблона окна: в нём есть AdornerDecorator, значит попадёт и подсветка имён
        var root = (FrameworkElement)VisualTreeHelper.GetChild(w, 0);
        var size = forced ?? new Size(root.ActualWidth, root.ActualHeight);
        if (size.Width < 1 || size.Height < 1) return;
        var dpi = VisualTreeHelper.GetDpi(root);
        var width = (int)Math.Ceiling(size.Width * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(size.Height * dpi.DpiScaleY);
        var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen())
            dc.DrawRectangle(w.Background, null, new Rect(size));
        rtb.Render(bg);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(file);
        enc.Save(fs);
    }
}
