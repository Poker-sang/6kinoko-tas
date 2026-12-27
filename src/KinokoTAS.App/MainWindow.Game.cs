using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private FileGameSession? _game;
    private FileGameSession? _playbackSession;
    private SessionState? _playbackState;
    private readonly DispatcherTimer _gameTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private bool _gameCommand;
    private CancellationTokenSource? _seeking;
    private nint _orderedGameWindow;
    private int _orderedProcess;
    private string? _gameExe;
    private string? _operationError;
    private string? _pendingBookmarkBranch;

    private void SaveSettings()
    {
        if (!_settings.TryWrite(new(_gameExe, EmbeddedOption.IsChecked == true, _ffmpegExe)))
            StatusLabel.Text = "无法保存设置，本次选择仍然有效。";
    }

    private async void ChangeGameClick(object? sender, RoutedEventArgs e) =>
        await Operate(() => PickGame(change: true));

    private void InitializeGamePanel()
    {
        if (_settings.IsReadOnly)
            StatusLabel.Text = "旧设置和书签缓存迁移失败，本次只读，下次启动将重试。";

        if (_settings.Read() is { } settings)
        {
            _gameExe = settings.GameExe;
            EmbeddedOption.IsChecked = settings.Embedded;
            _ffmpegExe = settings.FfmpegExe;
        }

        _gameTimer.Tick += async (_, _) =>
        {
            RefreshGameView();
            await ProcessGameRequestsAsync();
        };
        _gameTimer.Start();
        Deactivated += async (_, _) => await PauseOnDeactivateAsync();
        Closed += (_, _) =>
        {
            _gameTimer.Stop();
            _preview.Dispose();
        };
    }

    private void ReleaseGameInput()
    {
        _input.Clear();
        _ = TrySendGameInput(release: true);
    }

    private bool TrySendGameInput(bool release = false)
    {
        try
        {
            if (release)
                _game?.Input(0);
            else
                _game?.RefreshInput(CurrentMask());

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            GameStatus.Text = "发送输入失败：" + ex.Message;
            return false;
        }
    }

    public async Task PauseOnDeactivateAsync()
    {
        Timeline.FinishPainting();
        ReleaseGameInput();
        if (_game is not { ExternalWindow: false, IsRunning: true } active)
            return;

        try
        {
            await active.PauseAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            GameStatus.Text = ex.Message;
        }
    }

    private async Task Operate(Func<Task> action)
    {
        Timeline.FinishPainting();
        if (_gameCommand || _busy)
            return;

        _gameCommand = true;
        try
        {
            _operationError = null;
            await action();
        }
        catch (OperationCanceledException)
        {
            _operationError = "操作已取消，原录制与草稿保留。";
            GameStatus.Text = _operationError;
        }
        catch (Exception ex)
        {
            _operationError = "操作失败：" + ex.Message;
            GameStatus.Text = _operationError;
        }
        finally
        {
            _gameCommand = false;
            RefreshGameView();
        }
    }

    public async Task ProcessGameRequestsAsync()
    {
        // Leave queued requests untouched during dialogs, seeks and save/edit
        // transactions. Operate guards reentrant timer ticks while awaiting IPC.
        if (_gameCommand || _busy || _seeking is not null || _dialogs.IsOpen)
            return;

        try
        {
            if (_game?.TakeRecordingToggleRequest() == true)
                await Operate(ToggleRecordingAsync);
        }
        catch (Exception ex)
        {
            _operationError = "游戏快捷键失败：" + ex.Message;
            GameStatus.Text = _operationError;
        }
    }

    private async Task<string?> PickGame(bool change = false)
    {
        if (!change && File.Exists(_gameExe))
            return _gameExe;

        var path = await PickLocalPathAsync(new FilePickerOpenOptions
        {
            Title = "选择游戏程序 kinoko_modern_gpu.exe（不是 .ktas 录制项目）",
            AllowMultiple = false
        });
        if (path is null)
            return null;

        _gameExe = path;
        SaveSettings();
        UpdateGamePath();
        return _gameExe;
    }

    private async Task<string?> InitialDirectory()
    {
        if (_game is not null)
            return Path.Combine(_game.SessionDirectory, "initial");

        var initial = _workspace.FindInitialDirectory(_timelineSource ?? _openedPath, Project);
        if (initial is not null)
            return initial;

        return await PickLocalPathAsync(new FolderPickerOpenOptions
        {
            Title = "选择录制开始前的 initial 存档目录（没有存档时选择空目录）",
            AllowMultiple = false
        });
    }

    private async Task<bool> ConfirmReplayEngine()
    {
        return await ConfirmContentAsync("验证录制", "将逐帧验证录制，出现不同步时停止。输入草稿不会改变本次回放。", "开始回放", "取消");
    }

    private async Task LaunchGame(bool recording)
    {
        LeaveDecision? decision = recording ? await ConfirmSaveChangesAsync() : null;
        if (decision is LeaveDecision.Cancel)
            return;

        var executable = await PickGame();
        if (executable is null)
            return;

        SaveSettings();
        FileGameSession session;
        if (recording)
            session = _workspace.CreateRecordingSession(executable, EmbeddedOption.IsChecked != true);
        else
        {
            if (Project is null || Project.Source.Count == 0)
                throw new InvalidOperationException("先打开一个非空录制。");

            var initial = await InitialDirectory();
            if (initial is null)
                return;

            if (!await ConfirmReplayEngine())
                return;

            session = _workspace.CreatePlaybackSession(executable, Project, initial, EmbeddedOption.IsChecked != true);
        }

        await AttachGameSessionAsync(session, decision);
    }

    public Task AttachGameSessionAsync(FileGameSession session) => AttachGameSessionAsync(session, null);

    private async Task AttachGameSessionAsync(FileGameSession session, LeaveDecision? decision)
    {
        await FinishGameSessionAsync(decision);
        GameStatus.Text = "启动引擎，等待首帧…";
        TasProject? playback = null;
        try
        {
            await session.StartAsync();
            if (_selectedSpeed != 1)
                await session.SetSpeedAsync(_selectedSpeed);

            if (!session.IsLive)
                playback = ReadPlaybackProject(session);
        }
        catch
        {
            await session.DisposeAsync();
            EngineLabel.Text = "启动失败";
            throw;
        }

        // Keep the stopped session and its recovery stack until the replacement is ready.
        if (_game is not null)
            await _game.DisposeAsync();

        _recoveries.Clear();
        _preview.Reset();
        _game = session;
        if (playback is null)
        {
            _bookmarkLayouts.Clear();
            _openedPath = null;
            RecordingSavePath = null;
            _savedLive = null;
            RememberSavedBookmarks([]);
            _bookmarks.Clear();
            StartLiveTimeline(session);
        }
        else
            SetPlaybackProject(session.PlaybackSource!, playback);

        GameImage.IsVisible = !session.ExternalWindow;
        ExternalHint.IsVisible = session.ExternalWindow;
        EmbeddedOption.IsEnabled = false;
        EngineLabel.Text = session.IsLive ? "新录制 · 已暂停" : "回放 · 已暂停";
    }

    private async Task SeekGame(int frame)
    {
        if (_game is not null)
            await Operate(async () =>
            {
                RequireAppliedLayout();
                using var token = new CancellationTokenSource();
                _seeking = token;
                _seekTarget = frame + 1;
                try
                {
                    GameStatus.Text = "正在重播定位…";
                    await _game.SeekAsync(frame, token.Token);
                    UpdatePlaybackProject();
                }
                finally
                {
                    _seeking = null;
                    RefreshGameView();
                }
            });
    }

    public Task StopGameSessionAsync() => StopGameSessionAsync(null);

    private async Task StopGameSessionAsync(LeaveDecision? decision)
    {
        if (_game is null)
            return;

        await FinishGameSessionAsync(decision);
        await _game.DisposeAsync();
        _game = null;
        EmbeddedOption.IsEnabled = true;
    }

    private async Task FinishGameSessionAsync(LeaveDecision? decision)
    {
        _input.Clear();
        if (_game is not { } old)
            return;

        var branch = old.CurrentRecordingPath;
        // A stopped branch may be incomplete. Retry only when its recording was finished but its sidecar failed.
        var retryBookmarks = branch == _pendingBookmarkBranch;
        var skipStopped = decision is not null && !old.IsRunning && !retryBookmarks;
        var savedReplay = skipStopped ? null : await old.FinishRecordingAsync();
        // The external window can still step between the last snapshot and the stop command.
        if (decision is LeaveDecision.Saved && old.IsLive &&
            _savedLive?.Hash != (savedReplay?.Sha256 ?? FileGameSession.HashFile(branch)))
        {
            _documentUnsaved = true;
            throw new InvalidDataException("结束时录制内容已变化，请重新保存或选择放弃。");
        }

        if (savedReplay is null)
            return;

        // Structural draft positions do not belong to the unchanged source.
        if (Project?.HasLayoutChanges != true)
        {
            var retained = _bookmarks.Where(m => m.Frame < savedReplay.Count).ToArray();
            if (!_settings.IsReadOnly)
                TrySaveBookmarkCache(BookmarkCache(savedReplay), retained, "可从会话录制旁的书签文件恢复。");

            _pendingBookmarkBranch = branch;
            var sidecar = branch + ".bookmarks.json";
            try
            {
                RecordingLibrary.SaveBookmarks(sidecar, retained);
            }
            catch (Exception ex) when (retryBookmarks && decision is not null &&
                                       ex is IOException or UnauthorizedAccessException)
            {
                if (!await _dialogs.ConfirmAsync("无法更新会话书签",
                        $"录制已保留，但仍无法写入书签文件：{sidecar}\n{ex.Message}\n要跳过本次书签写入吗？",
                        "跳过并继续", "返回"))
                    throw;

                StatusLabel.Text = "已跳过会话书签文件写入，录制文件已保留。";
            }

            _pendingBookmarkBranch = null;
        }

        EngineLabel.Text = "录制已保存";
        GameStatus.Text = branch;
    }

    public Task NewRecordingAsync() => LaunchGame(true);
}
