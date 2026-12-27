using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private readonly ObservableCollection<FrameBookmark> _bookmarks = [];
    private FrameBookmark[] _savedBookmarks = [];
    private bool? _bookmarksChanged;
    private string? _bookmarkFile;

    public string? RecordingSavePath
    {
        get;
        private set
        {
            field = value;
            OpenSavedButton.IsEnabled = value is not null;
            if (!IsVideoExporting)
                VideoExportBar.IsVisible = false;
        }
    }

    private void InitializeLibrary()
    {
        BookmarkList.ItemsSource = _bookmarks;
        Timeline.Bookmarks = _bookmarks;
        _bookmarks.CollectionChanged += (_, _) =>
        {
            _bookmarksChanged = null;
            Timeline.InvalidateVisual();
        };
        FrameScroll.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (_, _) =>
        {
            if (!_followScroll)
                FollowLatest.IsChecked = false;
        }, RoutingStrategies.Tunnel, true);
        UpdateGamePath();
        BookmarkList.AddHandler(InputElement.PointerPressedEvent, BookmarkPointerPressed, RoutingStrategies.Tunnel,
            true);
        BookmarkList.AddHandler(InputElement.ContextRequestedEvent, BookmarkContextRequested, RoutingStrategies.Tunnel);
    }

    private void BookmarkPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || _gameCommand || e.ClickCount != 2 ||
            !e.GetCurrentPoint(BookmarkList).Properties.IsLeftButtonPressed)
            return;

        var item = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(true);
        if (item?.Content is not FrameBookmark mark)
            return;

        BookmarkList.SelectedIndex = BookmarkList.IndexFromContainer(item);
        FollowLatest.IsChecked = false;
        SelectFrame(mark.Frame);
        e.Handled = true;
    }

    private void BookmarkContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        BookmarkList.ContextMenu?.Close();
        if (_busy || _gameCommand)
            return;

        if (e.TryGetPosition(BookmarkList, out _))
        {
            var item = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(true);
            if (item is null)
                return;

            BookmarkList.SelectedIndex = BookmarkList.IndexFromContainer(item);
        }

        if (BookmarkList.SelectedItem is not FrameBookmark mark)
            return;

        var remove = new MenuItem { Header = "删除重点" };
        remove.Click += (_, _) => RemoveBookmark(mark);
        var rename = new MenuItem { Header = "重命名重点" };
        rename.Click += async (_, _) => await Operate(() => RenameBookmarkAsync(mark));
        BookmarkList.ContextMenu = new ContextMenu { ItemsSource = new[] { rename, remove } };
        BookmarkList.ContextMenu.Open(BookmarkList);
    }

    private void UpdateGamePath()
    {
        GamePathLabel.Text = _gameExe is null ? "当前游戏：尚未选择（首次开始时选择一次）" : "当前游戏：" + _gameExe;
        ToolTip.SetTip(GamePathLabel, _gameExe);
    }

    private string BookmarkCache(Replay replay) => Path.Combine(_settings.DirectoryPath, "bookmarks",
        replay.Sha256.ToUpperInvariant() + ".json");

    private (TasProject Project, string? Cache, FrameBookmark[] Bookmarks) LoadDocument(string path)
    {
        TasProject project;
        if (Path.GetExtension(path).Equals(".ktas", StringComparison.OrdinalIgnoreCase))
            project = TasProject.Load(path);
        else if (RecordingPackage.IsPackage(path))
            project = new(RecordingPackage.Load(path), Path.GetFileName(path));
        else
            project = new(Replay.Load(path), Path.GetFileName(path));

        var cache = BookmarkCache(project.Source);
        var marks = project.EmbeddedBookmarks ?? RecordingLibrary.LoadBookmarks(
            File.Exists(cache) ? cache : path + ".bookmarks.json", project.FrameCount);
        return (project, _settings.IsReadOnly ? null : cache, marks);
    }

    private void RememberSavedBookmarks(FrameBookmark[] bookmarks)
    {
        _savedBookmarks = bookmarks;
        _bookmarksChanged = null;
    }

    // The game timer reads the dirty state too. Compare only when the collection has changed.
    private bool HasBookmarkChanges => _bookmarksChanged ??= !_bookmarks.SequenceEqual(_savedBookmarks);

    private void PersistBookmarks(string status)
    {
        RefreshEditWorkflow();
        StatusLabel.Text = status;
        if (_bookmarkFile is not null && Project?.HasLayoutChanges != true)
            TrySaveBookmarkCache(_bookmarkFile, _bookmarks, "改动仍在当前文档中，请用 Ctrl+S 保存录制。");
    }

    private void TrySaveBookmarkCache(string path, IEnumerable<FrameBookmark> bookmarks, string fallback)
    {
        try
        {
            RecordingLibrary.SaveBookmarks(path, bookmarks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusLabel.Text = "书签缓存写入失败，" + fallback + ex.Message;
        }
    }

    public async Task AddBookmarkAsync(string name)
    {
        if (_game?.IsRunning == true && Project?.HasLayoutChanges != true)
        {
            var paused = await _game.PauseAsync(CancellationToken.None);
            if (paused.Frame < 1)
                throw new InvalidOperationException("请等待首帧完成。");

            // The live timeline can lag behind the frame acknowledged by pause.
            AddBookmark(checked((int) (paused.Frame - 1)), name);
            return;
        }

        if (Project is null || Project.FrameCount == 0)
            throw new InvalidOperationException("先新建或打开录制。");

        AddBookmarkAt(Timeline.SelectedFrame, name);
    }

    public void AddBookmarkAt(int frame, string name)
    {
        if ((uint) frame >= (uint) Timeline.FrameCount)
            throw new ArgumentOutOfRangeException(nameof(frame));

        AddBookmark(frame, name);
    }

    private void AddBookmark(int frame, string name)
    {
        var mark = new FrameBookmark(frame,
            string.IsNullOrWhiteSpace(name) ? $"重点 {_bookmarks.Count + 1}" : name.Trim());
        _bookmarks.Add(mark);
        PersistBookmarks($"已添加书签：{mark}");
        BookmarkList.SelectedIndex = _bookmarks.Count - 1;
    }

    private async void AddBookmarkClick(object? s, RoutedEventArgs e) =>
        await Operate(() => AddBookmarkAsync(BookmarkName.Text ?? ""));

    private async void ReturnBookmarkClick(object? s, RoutedEventArgs e) => await Operate(ReturnSelectedBookmarkAsync);

    public async Task ReturnSelectedBookmarkAsync()
    {
        RequireAppliedLayout();
        if (BookmarkList.SelectedItem is not FrameBookmark mark)
            return;

        if (_game is null)
        {
            await LaunchGame(false);
            if (_game is null)
                return;
        }

        using var cancel = new CancellationTokenSource();
        _seeking = cancel;
        _seekTarget = mark.Frame + 1;
        try
        {
            GameStatus.Text = $"正在重播返回：{mark.Name}";
            await _game.SeekAsync(mark.Frame, cancel.Token);
            UpdatePlaybackProject();
            RefreshGameView();
            SelectFrame(mark.Frame);
        }
        finally
        {
            _seeking = null;
        }
    }

    private int BookmarkIndex(FrameBookmark mark)
    {
        // Different rows can have the same frame and name.
        for (var i = 0; i < _bookmarks.Count; i++)
            if (ReferenceEquals(_bookmarks[i], mark))
                return i;

        return -1;
    }

    private void RemoveBookmark(FrameBookmark mark)
    {
        if (_busy || _gameCommand)
            return;

        var index = BookmarkIndex(mark);
        if (index < 0)
            return;

        _bookmarks.RemoveAt(index);
        PersistBookmarks($"已删除书签：{mark}");
    }

    public async Task RenameBookmarkAsync(FrameBookmark mark)
    {
        if (BookmarkIndex(mark) < 0)
            return;

        var name = await PromptNameAsync("重命名重点", mark.Name);
        var index = BookmarkIndex(mark);
        if (name is null || name == mark.Name || index < 0)
            return;

        _bookmarks[index] = mark with { Name = name };
        PersistBookmarks($"已重命名书签：{_bookmarks[index]}");
        BookmarkList.SelectedIndex = index;
    }

    private void RemoveBookmarkClick(object? s, RoutedEventArgs e)
    {
        if (BookmarkList.SelectedItem is FrameBookmark mark)
            RemoveBookmark(mark);
    }
}
