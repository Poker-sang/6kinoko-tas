using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Interactivity;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private const string EmptySourceMessage = "空录制无法应用修改，请导出 .ktas 草稿。";

    private bool HasEmptySourceEdits => Project is { Source.Count: 0, InvalidFrom: not null };

    private sealed record Recovery(string Path, int Frame, FrameBookmark[] Marks, TasProject? Draft)
    {
        public void VerifySource(string hash)
        {
            if (Draft is not null && Draft.Source.Sha256 != hash)
                throw new InvalidDataException("恢复副本已更改，与保留的草稿来源不一致。");
        }
    }

    private readonly Stack<Recovery> _recoveries = [];
    private string? _operationProgress;
    private long _seekTarget;

    private sealed class CallbackProgress(Action<SimulationProgress> callback) : IProgress<SimulationProgress>
    {
        public void Report(SimulationProgress value) => callback(value);
    }

    private Recovery CaptureRecovery(FileGameSession session, long completed) =>
        new(session.PlaybackSource ?? throw new InvalidOperationException("先完成当前录制。"),
            Math.Max(0, checked((int) completed) - 1), [.. _bookmarks], Project);

    private void AdoptSession(FileGameSession session, TasProject project)
    {
        _game = session;
        _liveTimeline = new();
        _preview.Reset();
        _orderedGameWindow = 0;
        GameImage.IsVisible = !session.ExternalWindow;
        ExternalHint.IsVisible = session.ExternalWindow;
        EmbeddedOption.IsEnabled = false;
        SetPlaybackProject(session.PlaybackSource!, project);
        RefreshGameView();
    }

    public async Task ApplyEditsAsync()
    {
        if (Project?.InvalidFrom is null)
        {
            StatusLabel.Text = "时间轴没有待应用的编辑。Ctrl+S 保存录制。";
            return;
        }

        if (HasEmptySourceEdits)
            throw new InvalidOperationException(EmptySourceMessage);

        if (_game is null)
        {
            await LaunchGame(false);
            if (_game is null)
                throw new OperationCanceledException("已取消连接游戏，编辑尚未应用。");
        }

        if (_game.IsLive)
            throw new InvalidOperationException("先关闭“录制”开关，再编辑已录制的输入。");

        var selectedFrame = Math.Clamp(Timeline.SelectedFrame, 0, Project.FrameCount - 1);
        var draft = Project;
        var old = _game;
        // A stopped engine may leave a failed mailbox. Recovery only needs the last displayed playhead.
        var completed = old.IsRunning
            ? (await old.PauseAsync(CancellationToken.None)).Frame
            : Math.Clamp(Timeline.Playhead + 1, 1, draft.Source.Count);
        var recovery = CaptureRecovery(old, completed);
        using var cancel = new CancellationTokenSource();
        _seeking = cancel;
        var wasBusy = _busy;
        _busy = true;
        try
        {
            var next = await old.ResimulateAsync(draft, recovery.Marks, new CallbackProgress(p =>
            {
                _operationProgress =
                    $"{p.Stage}：{p.Completed:N0} / {p.Total:N0} 帧（{100.0 * p.Completed / Math.Max(1, p.Total):F0}%）";
                GameStatus.Text = _operationProgress;
                EditWorkflowLabel.Text = _operationProgress;
            }), cancel.Token);
            TasProject applied;
            try
            {
                await next.SeekAsync(selectedFrame, cancel.Token);
                applied = new TasProject(next.ReadPlaybackSource(), "当前录制.krec");
                // The old source can change during simulation or verification.
                recovery.VerifySource(FileGameSession.HashFile(recovery.Path));
            }
            catch
            {
                await next.DisposeAsync();
                throw;
            }

            // Only adopt the result after a second complete, checkpoint-verified playback.
            await old.DisposeAsync();
            _recoveries.Push(recovery);
            AdoptSession(next, applied);
            PersistBookmarks();
            SelectFrame(selectedFrame);
            StatusLabel.Text = "编辑已应用并验证，已返回所选帧；尚未保存到文件，按 Ctrl+S 保存 .krec。";
        }
        finally
        {
            _busy = wasBusy;
            _seeking = null;
            _operationProgress = null;
            RefreshGameView();
        }
    }

    public async Task RestoreOverwriteAsync()
    {
        if (_game is null || !_recoveries.TryPeek(out var saved))
            throw new InvalidOperationException("没有可恢复的覆盖。");

        var old = _game;
        if (old.IsRunning)
            await old.PauseAsync(CancellationToken.None);

        var restored = old.CreatePlaybackSession(saved.Path);
        using var cancel = new CancellationTokenSource();
        _seeking = cancel;
        _busy = true;
        _seekTarget = saved.Frame + 1;
        try
        {
            var replay = restored.ReadPlaybackSource();
            saved.VerifySource(replay.Sha256);
            var project = saved.Draft ?? new TasProject(replay, "当前录制.krec");
            restored.Progress += Report;
            await restored.StartAsync(cancel.Token);
            await restored.SeekAsync(saved.Frame, cancel.Token);
            await old.DisposeAsync();
            AdoptSession(restored, project);
            _recoveries.Pop();
            _bookmarks.Clear();
            foreach (var mark in saved.Marks)
                _bookmarks.Add(mark);

            PersistBookmarks();
            Refresh();
            StatusLabel.Text = "已恢复上次覆盖前的录制、位置、书签及输入草稿；被替换的录制仍保留在会话目录。";
        }
        catch when (!ReferenceEquals(_game, restored))
        {
            await restored.DisposeAsync();
            throw;
        }
        finally
        {
            restored.Progress -= Report;
            _busy = false;
            _seeking = null;
            _operationProgress = null;
            RefreshGameView();
        }

        return;

        void Report(SessionState s)
        {
            _operationProgress = $"恢复旧版本：{s.Completed:N0} / {_seekTarget:N0} 帧";
            GameStatus.Text = _operationProgress;
        }
    }

    private async void ApplyEditsClick(object? sender, RoutedEventArgs e) => await Operate(ApplyEditsAsync);

    private async void RestoreOverwriteClick(object? sender, RoutedEventArgs e) => await Operate(RestoreOverwriteAsync);

    private void CancelOperationClick(object? sender, RoutedEventArgs e) => _seeking?.Cancel();

    public void CancelCurrentOperation() => _seeking?.Cancel();

    private void RefreshEditWorkflow()
    {
        var pending = Project?.InvalidFrom is not null;
        var available = !_gameCommand && !_busy && _seeking is null;
        ApplyEditsButton.IsEnabled = pending && available && !HasEmptySourceEdits && _game?.IsLive != true;
        SaveRecordingButton.Label = pending ? "应用并保存录制" : "保存录制";
        SaveRecordingButton.IsEnabled = available && !HasEmptySourceEdits && (Project is not null || _game is not null);
        UndoButton.IsEnabled = available && Project?.CanUndo == true;
        RedoButton.IsEnabled = available && Project?.CanRedo == true;
        HoldButton.IsEnabled = ReleaseButton.IsEnabled = Project?.FrameCount > 0;
        var unsaved = HasUnsavedChanges;
        var filename = RecordingSavePath is not null ? System.IO.Path.GetFileName(RecordingSavePath)
            : Project is not null || _game is not null ? "未命名录制.krec" : null;
        Title = filename is null ? "6kinoko TAS" : $"{filename}{(unsaved ? " *" : "")} — 6kinoko TAS";
        SavedPathLabel.Text = RecordingSavePath switch
        {
            null when HasEmptySourceEdits => "仅可导出 .ktas 草稿",
            null => "录制尚未保存 · Ctrl+S 选择 .krec 路径",
            _ => $"{(unsaved ? "有未保存更改" : "当前录制")}：{RecordingSavePath}"
        };
        EditWorkflowLabel.Text = _operationProgress ?? Project switch
        {
            null when _game is null => "点击输入格编辑按键，F5 应用到录制，Ctrl+S 保存 .krec",
            _ when HasEmptySourceEdits => EmptySourceMessage,
            { InvalidFrom: not null } draft =>
                $"待应用 · {draft.EditCount:N0} 处编辑 · F5 应用到录制，Ctrl+S 应用并保存 .krec",
            _ when unsaved || RecordingSavePath is null => "录制未保存 · Ctrl+S 保存 .krec（包含重点和初始存档）",
            _ => "录制已保存 · 时间轴没有待应用的编辑"
        };
    }

    private async void EditorShortcut(object? sender, KeyEventArgs e)
    {
        if (_dialogs.IsOpen)
            return;

        switch (e.Key)
        {
            // Function keys work even when preview owns focus; text-editing keys stay local.
            case Key.Escape when _seeking is not null:
                e.Handled = true;
                _seeking.Cancel();
                return;
            case Key.F9:
                e.Handled = true;
                await Operate(async () =>
                {
                    if (_game is null)
                        return;

                    if (_game.ReadState()?.Paused == true)
                    {
                        RequireAppliedLayout();
                        await _game.ResumeAsync(_selectedSpeed, CancellationToken.None);
                    }
                    else
                        await _game.PauseAsync(CancellationToken.None);
                });
                break;
            case Key.F10:
                e.Handled = true;
                StepGameClick(sender, e);
                break;
            case Key.F8:
                e.Handled = true;
                await Operate(ToggleRecordingAsync);
                break;
            case Key.F6:
                e.Handled = true;
                await Operate(() => AddBookmarkAsync(BookmarkName.Text ?? ""));
                break;
            case Key.F5:
                e.Handled = true;
                await Operate(ApplyEditsAsync);
                break;
        }
    }
}
