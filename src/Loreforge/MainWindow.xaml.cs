using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using Loreforge.Models;
using Loreforge.Services;
using Microsoft.Win32;

namespace Loreforge;

public sealed record MentionRow(Entity Entity, int Count)
{
    public string CountText => $"×{Count}";
}

public sealed record BacklinkRow(Scene Scene, string Path, int Count)
{
    public string Display => $"{Path}   ×{Count}";
}

public sealed record TypeFilterItem(string Label, EntityType? Type);

public partial class MainWindow : Window
{
    private readonly Settings _settings = Settings.Load();
    private readonly MentionIndex _index = new();
    private readonly ObservableCollection<MentionRow> _sceneMentions = [];
    private readonly ObservableCollection<BacklinkRow> _backlinks = [];
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _autosaveTimer;

    private World _world = null!;
    private string? _path;
    private bool _dirty;
    private string _lang = "it";
    private Scene? _scene;
    private Entity? _entity;
    private ICollectionView? _codexView;
    private bool _loadingText, _reindexPending, _selectingEntity, _closingForUpdate;
    private UpdateInfo? _pendingUpdate;

    public MainWindow(string? fileToOpen)
    {
        InitializeComponent();

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshDerived(); };
        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _autosaveTimer.Tick += (_, _) => { _autosaveTimer.Stop(); if (_dirty && _path != null) Save(); };

        SceneMentionsList.ItemsSource = _sceneMentions;
        BacklinksList.ItemsSource = _backlinks;
        EntityTypeBox.ItemsSource = EntityTypes.All;
        TypeFilter.ItemsSource = new[] { new TypeFilterItem("Все типы", null) }
            .Concat(EntityTypes.All.Select(t => new TypeFilterItem(t.Label, t.Value))).ToList();
        TypeFilter.SelectedIndex = 0;
        VersionText.Text = "Loreforge v" + UpdateService.CurrentVersion.ToString(3) +
                           (UpdateService.InstallRoot == null ? " (портативный запуск)" : "");

        Model.AnyChanged += OnModelChanged;
        Closing += OnClosing;
        Loaded += OnLoaded;

        var file = fileToOpen ?? _settings.LastFile;
        if (file != null && File.Exists(file)) TryOpen(file);
        else LoadWorld(World.CreateNew(), null);
    }

    // ═══════════════════════════ Загрузка и сохранение ═══════════════════════════

    private void LoadWorld(World world, string? path)
    {
        _world = world;
        _path = path;

        Tree.ItemsSource = world.Books;
        WorldName.DataContext = world;

        _codexView = CollectionViewSource.GetDefaultView(world.Entities);
        _codexView.Filter = CodexFilter;
        _codexView.SortDescriptions.Clear();
        _codexView.SortDescriptions.Add(new SortDescription(nameof(Entity.Name), ListSortDirection.Ascending));
        CodexList.ItemsSource = _codexView;

        LangBox.ItemsSource = world.Languages;
        _lang = world.Languages.Contains(_settings.Language) ? _settings.Language : world.Languages[0];
        LangBox.SelectedItem = _lang;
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
        SaveState.Text = path == null ? "Не сохранено" : "Открыт: " + Path.GetFileName(path);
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
            MessageBox.Show(this, $"Не удалось открыть файл:\n{path}\n\n{ex.Message}", "Loreforge",
                MessageBoxButton.OK, MessageBoxImage.Warning);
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
            SaveState.Text = $"Сохранено в {DateTime.Now:HH:mm:ss}";
            UpdateTitle();
            UpdateTotals();
            return true;
        }
        catch (Exception ex)
        {
            Settings.Log("Save failed: " + ex);
            SaveState.Text = "Ошибка сохранения!";
            MessageBox.Show(this, "Не удалось сохранить:\n" + ex.Message, "Loreforge",
                MessageBoxButton.OK, MessageBoxImage.Error);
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
        var r = MessageBox.Show(this, "Сохранить изменения в мире «" + _world.Name + "»?", "Loreforge",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch
        {
            MessageBoxResult.Yes => SaveAs(),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        LoadWorld(World.CreateNew(), null);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = ProjectStore.DialogFilter };
        if (dlg.ShowDialog(this) == true) TryOpen(dlg.FileName);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAs();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingForUpdate) return;
        if (!ConfirmDiscard()) e.Cancel = true;
    }

    private void OnModelChanged(object sender, string property)
    {
        _dirty = true;
        UpdateTitle();
        SaveState.Text = "Изменено";
        if (_path != null) { _autosaveTimer.Stop(); _autosaveTimer.Start(); }

        if (sender is Entity && property is nameof(Entity.Name) or nameof(Entity.Aliases))
            _reindexPending = true;
        ScheduleRefresh();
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
        NodeTitle.DataContext = node;
        NodeTitle.IsEnabled = node != null;
        _scene = node as Scene;

        _loadingText = true;
        Editor.Text = _scene?.GetText(_lang) ?? "";
        Editor.IsEnabled = _scene != null;
        _loadingText = false;

        EditorPath.Text = node switch
        {
            Scene s => _world.PathOf(s) + "   ·   " + _lang.ToUpperInvariant(),
            Chapter c => $"Глава · сцен: {c.Scenes.Count} · слов: {c.Scenes.Sum(s => TextStats.Words(s.GetText(_lang)))}",
            Book b => $"Книга · глав: {b.Chapters.Count} · слов: {b.Chapters.SelectMany(c => c.Scenes).Sum(s => TextStats.Words(s.GetText(_lang)))}",
            _ => "Создайте книгу, главу и сцену, чтобы начать писать.",
        };

        RefreshSceneMentions();
        UpdateSceneWords();
    }

    private void SelectNode(Node node)
    {
        var (book, chapter) = _world.ParentsOf(node);
        if (book != null) book.IsExpanded = true;
        if (chapter != null) chapter.IsExpanded = true;
        node.IsSelected = true;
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
        var node = SelectedNode;
        if (node == null) return;
        var what = node switch { Book => "книгу", Chapter => "главу", _ => "сцену" };
        if (MessageBox.Show(this, $"Удалить {what} «{node.Title}» со всем содержимым?", "Loreforge",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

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

    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(+1);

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

    // ═══════════════════════════ Редактор ═══════════════════════════

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingText || _scene == null) return;
        _scene.SetText(_lang, Editor.Text);
    }

    private void Lang_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LangBox.SelectedItem is not string lang || lang == _lang) return;
        _lang = lang;
        _settings.Language = lang;
        _settings.Save();
        ApplyEditorLanguage();
        ShowNode(SelectedNode);
        UpdateTotals();
    }

    private void ApplyEditorLanguage()
    {
        var tag = _lang switch { "it" => "it-IT", "ru" => "ru-RU", "en" => "en-US", _ => _lang };
        try { Editor.Language = XmlLanguage.GetLanguage(tag); } catch { /* неизвестный язык — без проверки орфографии */ }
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

    private void UpdateSceneWords() =>
        SceneWords.Text = _scene == null ? "—" : $"Сцена: {TextStats.Words(Editor.Text):N0} сл.";

    private void UpdateTotals()
    {
        var total = _world.AllScenes().Sum(x => TextStats.Words(x.Scene.GetText(_lang)));
        TotalWords.Text = $"Всего ({_lang.ToUpperInvariant()}): {total:N0} сл. · карточек: {_world.Entities.Count}";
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
            SceneMentionsHeader.Text = "Сцена не выбрана.";
            return;
        }
        foreach (var (entity, count) in _index.Count(Editor.Text).OrderByDescending(p => p.Value).ThenBy(p => p.Key.Name))
            _sceneMentions.Add(new MentionRow(entity, count));

        SceneMentionsHeader.Text = _sceneMentions.Count == 0
            ? "Здесь появятся персонажи и места, упомянутые в сцене."
            : $"Упомянуто карточек: {_sceneMentions.Count}";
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
            : $"УПОМИНАНИЯ: {total} В {_backlinks.Count} СЦЕН.";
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

        // Если в текущем языке упоминаний нет — переключаемся на язык, где они есть
        if (!_index.Find(scene.GetText(_lang)).Any(m => m.Entity == entity))
        {
            var other = _world.Languages.FirstOrDefault(l => _index.Find(scene.GetText(l)).Any(m => m.Entity == entity));
            if (other != null) LangBox.SelectedItem = other;
        }

        SelectNode(scene);
        Dispatcher.BeginInvoke(() =>
        {
            if (_scene != scene) ShowNode(scene);
            var hit = _index.Find(Editor.Text).FirstOrDefault(m => m.Entity == entity);
            Editor.Focus();
            if (hit.Entity != null)
            {
                Editor.Select(hit.Index, hit.Length);
                Editor.ScrollToLine(Math.Max(0, Editor.GetLineIndexFromCharacterIndex(hit.Index) - 3));
            }
        }, DispatcherPriority.Background);
    }

    // ═══════════════════════════ Кодекс ═══════════════════════════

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
            MessageBox.Show(this, "Выделите в тексте имя персонажа, места или предмета.", "Loreforge",
                MessageBoxButton.OK, MessageBoxImage.Information);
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
        RightTabs.SelectedIndex = 1;
        SelectEntity(entity);
        CodexList.ScrollIntoView(entity);
        RefreshDerived();

        if (focusName)
            Dispatcher.BeginInvoke(() => { EntityName.Focus(); EntityName.SelectAll(); }, DispatcherPriority.Background);
    }

    private void DeleteEntity_Click(object sender, RoutedEventArgs e)
    {
        if (_entity == null) return;
        if (MessageBox.Show(this, $"Удалить карточку «{_entity.Name}»? Текст рукописи не изменится.", "Loreforge",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _world.Entities.Remove(_entity);
        Model.Touch(_world, "Entities");
        SelectEntity(null);
        _reindexPending = true;
        RefreshDerived();
        UpdateTotals();
    }

    // ═══════════════════════════ Горячие клавиши ═══════════════════════════

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (!ctrl) return;

        switch (e.Key)
        {
            case Key.S when shift: SaveAs(); break;
            case Key.S: Save(); break;
            case Key.O: Open_Click(this, e); break;
            case Key.N: New_Click(this, e); break;
            case Key.E: EntityFromSelection(); break;
            default: return;
        }
        e.Handled = true;
    }

    // ═══════════════════════════ Обновления ═══════════════════════════

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (UpdateService.InstallRoot == null || !UpdateService.RepoConfigured) return;
        _ = UpdateService.SyncUpdaterAsync();
        await Task.Delay(TimeSpan.FromSeconds(3));
        await CheckForUpdates(silent: true);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckForUpdates(silent: false);

    private async Task CheckForUpdates(bool silent)
    {
        if (!UpdateService.RepoConfigured)
        {
            if (!silent)
                MessageBox.Show(this, "Это локальная сборка: репозиторий обновлений не задан.\n" +
                                      "Автообновление работает в версиях, собранных GitHub Actions.",
                    "Loreforge", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        UpdateInfo? info;
        try { info = await UpdateService.CheckAsync(); }
        catch (Exception ex)
        {
            Settings.Log("Update check failed: " + ex.Message);
            if (!silent)
                MessageBox.Show(this, "Не удалось проверить обновления:\n" + ex.Message, "Loreforge",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var current = UpdateService.CurrentVersion.ToString(3);
        if (info == null)
        {
            if (!silent) MessageBox.Show(this, "Опубликованных версий пока нет.", "Loreforge");
            return;
        }
        if (!info.IsNewer)
        {
            if (!silent) MessageBox.Show(this, $"У вас последняя версия ({current}).", "Loreforge");
            return;
        }
        if (silent && _settings.SkippedVersion == info.Tag) return;

        if (UpdateService.InstallRoot == null)
        {
            if (MessageBox.Show(this,
                    $"Доступна версия {info.Version.ToString(3)} (у вас {current}).\n\n" +
                    "Автообновление работает в установленной версии. Открыть страницу загрузки?",
                    "Loreforge", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                UpdateService.OpenUrl(info.PageUrl);
            return;
        }

        _pendingUpdate = info;
        UpdateText.Text = $"Доступна новая версия Loreforge {info.Version.ToString(3)} (у вас {current}).";
        UpdateText.ToolTip = string.IsNullOrWhiteSpace(info.Notes) ? null : info.Notes;
        SetBannerButtons(true);
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void SetBannerButtons(bool enabled)
    {
        UpdateNowBtn.IsEnabled = UpdateLaterBtn.IsEnabled = UpdateSkipBtn.IsEnabled = enabled;
    }

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;
        if (_dirty && !(_path != null ? Save() : SaveAs())) return;

        SetBannerButtons(false);
        var progress = new Progress<int>(p => UpdateText.Text = $"Загрузка обновления… {p}%");
        try
        {
            await UpdateService.DownloadAndLaunchUpdaterAsync(_pendingUpdate, progress);
            UpdateText.Text = "Устанавливаю обновление и перезапускаю…";
            _closingForUpdate = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Settings.Log("Update failed: " + ex);
            UpdateText.Text = "Обновление не удалось: " + ex.Message;
            SetBannerButtons(true);
        }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    private void UpdateSkip_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate != null)
        {
            _settings.SkippedVersion = _pendingUpdate.Tag;
            _settings.Save();
        }
        UpdateBanner.Visibility = Visibility.Collapsed;
    }
}
