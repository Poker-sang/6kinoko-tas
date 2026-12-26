using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private async Task<string?> PickLocalPathAsync(PickerOptions options)
    {
        // Native pickers do not open the in-window dialog host. Keep queued F8 requests
        // from switching the document while the user chooses a path.
        Timeline.FinishPainting();
        var wasBusy = _busy;
        _busy = true;
        try
        {
            using IStorageItem? selected = options switch
            {
                FilePickerOpenOptions open => (await StorageProvider.OpenFilePickerAsync(open)).FirstOrDefault(),
                FolderPickerOpenOptions folder => (await StorageProvider.OpenFolderPickerAsync(folder)).FirstOrDefault(),
                FilePickerSaveOptions save => await StorageProvider.SaveFilePickerAsync(save),
                _ => throw new ArgumentOutOfRangeException(nameof(options))
            };
            return selected?.TryGetLocalPath();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "无法选择路径：" + ex.Message;
            return null;
        }
        finally
        {
            _busy = wasBusy;
        }
    }

    private async Task OpenPicker()
    {
        if (_busy || _gameCommand)
            return;

        var path = await PickLocalPathAsync(new FilePickerOpenOptions
        {
            Title = "打开录制或 TAS 项目",
            AllowMultiple = false,
            FileTypeFilter = [new("6kinoko TAS") { Patterns = ["*.krec", "*.ktas"] }]
        });
        if (path is null)
            return;

        var previous = Project;
        await OpenPathAsync(path);
        if (!ReferenceEquals(previous, Project) && _openedPath == Path.GetFullPath(path) && Project?.Source.Count > 0)
            await Operate(() => LaunchGame(false));
    }

    public async Task OpenPathAsync(string path)
    {
        Timeline.FinishPainting();
        if (_busy || _gameCommand)
            return;

        _busy = true;
        try
        {
            var decision = await ConfirmSaveChangesAsync();
            if (decision is LeaveDecision.Cancel)
                return;

            StatusLabel.Text = "正在校验并读取录制…";
            path = Path.GetFullPath(path);
            var (loaded, cache, bookmarks) = await Task.Run(() => LoadDocument(path));
            await StopGameSessionAsync(decision);

            _bookmarkLayouts.Clear();
            _recoveries.Clear();
            _preview.Reset();
            _timelineSource = null;
            _liveTimeline = new();
            Timeline.Playhead = -1;
            RecordToggle.IsChecked = false;
            EngineLabel.Text = "播放控制 · 尚未开始";
            GameStatus.Text = "当前录制尚未连接游戏。";
            Project = loaded;
            _openedPath = path;
            _documentUnsaved = loaded.InvalidFrom is not null;
            RecordingSavePath = Path.GetExtension(path).Equals(".krec", StringComparison.OrdinalIgnoreCase) ? path : null;
            _bookmarkFile = cache;
            _bookmarks.Clear();
            foreach (var mark in bookmarks)
                _bookmarks.Add(mark);

            Timeline.LiveMasks = null;
            Timeline.FirstFrame = 0;
            Timeline.SelectedFrame = 0;
            FrameScroll.Value = 0;
            FrameScroll.Maximum = Math.Max(0, Project.FrameCount - 1);
            FrameScroll.ViewportSize = 20;
            JumpFrame.Maximum = RangeStart.Maximum = RangeEnd.Maximum = Math.Max(0, Project.FrameCount - 1);
            RangeStart.Value = RangeEnd.Value = JumpFrame.Value = 0;
            StatusLabel.Text = $"已打开 {Project.FrameCount:N0} 帧 · 黄色标记表示待应用编辑 · Ctrl+S 保存 .krec";
            Refresh();
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "打开失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SaveProject()
    {
        if (Project is null || _busy || _gameCommand)
            return;

        var path = await PickLocalPathAsync(new FilePickerSaveOptions
        {
            Title = "导出编辑草稿（不是可回放录制）",
            SuggestedFileName = Path.GetFileNameWithoutExtension(Project.SourceName) + ".ktas",
            DefaultExtension = "ktas",
            FileTypeChoices = [new("编辑草稿（待应用）") { Patterns = ["*.ktas"] }]
        });
        if (path is null)
            return;

        try
        {
            await SaveDraftToAsync(path);
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "草稿导出失败：" + ex.Message;
        }
    }

    public async Task SaveDraftToAsync(string path)
    {
        if (Project is null)
            throw new InvalidOperationException("先打开录制。");

        if (!Path.GetExtension(path).Equals(".ktas", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("草稿必须使用 .ktas 扩展名。");

        path = RecordingOutputPath(path);
        string? initial = null;
        if (_game is not null || Project.EmbeddedRecording is null)
        {
            initial = await InitialDirectory();
            if (initial is null)
                return;
        }

        Project.Save(path, initial, _bookmarks, _game?.InitialSnapshot);
        StatusLabel.Text = "编辑草稿已导出（含初始存档和重点）：" + path + "；录制仍需用 Ctrl+S 保存为 .krec。";
        Refresh();
    }

    private async void ExportClick(object? s, RoutedEventArgs e)
    {
        if (Project is null || _busy || _gameCommand)
            return;

        var path = await PickLocalPathAsync(new FilePickerSaveOptions
        {
            Title = "导出未修改的原始录制",
            SuggestedFileName = "original.krec",
            DefaultExtension = "krec"
        });
        if (path is null)
            return;

        try
        {
            Project.ExportSource(RecordingOutputPath(path, exportingSource: true));
            StatusLabel.Text = "已导出原始录制（不包含项目中的输入编辑）。";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "导出失败：" + ex.Message;
        }
    }

    private static string ResolveLinks(FileSystemInfo entry)
    {
        // The destination may not exist yet, and a junction can be several directories above it.
        for (FileSystemInfo? current = entry; current is not null; current = Directory.GetParent(current.FullName))
        {
            if (current.LinkTarget is null || current.ResolveLinkTarget(true) is not { } target)
                continue;

            return current == entry ? target.FullName
                : Path.Combine(target.FullName, Path.GetRelativePath(current.FullName, entry.FullName));
        }

        return entry.FullName;
    }

    private string RecordingOutputPath(string path, bool exportingSource = false)
    {
        var output = Path.GetFullPath(path);
        var target = ResolveLinks(new FileInfo(output));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Matches(string? other) => other is not null &&
            (output.Equals(other, comparison) || target.Equals(ResolveLinks(new FileInfo(other)), comparison));

        if (exportingSource && (Matches(_openedPath) || Matches(_timelineSource) || Matches(RecordingSavePath)))
            throw new IOException("请使用不同路径，原始文件保持只读。");

        if (_game?.SessionDirectory is { } session &&
            (output.StartsWith(session + Path.DirectorySeparatorChar, comparison) ||
             target.StartsWith(ResolveLinks(new DirectoryInfo(session)) + Path.DirectorySeparatorChar, comparison)))
            throw new IOException("请选择会话目录外的保存位置。");

        if (_recoveries.Any(recovery => Matches(recovery.Path)))
            throw new IOException("该文件仍用于恢复之前的录制，请选择其他位置。");

        return output;
    }

    private async void OpenClick(object? s, RoutedEventArgs e) => await OpenPicker();

    private async void SaveClick(object? s, RoutedEventArgs e) => await SaveProject();

    private async void SaveRecordingClick(object? s, RoutedEventArgs e) => await Operate(() => SaveRecordingAsync());

    private async void SaveRecordingAsClick(object? s, RoutedEventArgs e) =>
        await Operate(() => SaveRecordingAsync(true));

    public async Task SaveRecordingAsync(bool saveAs = false)
    {
        if (HasEmptySourceEdits)
            throw new InvalidOperationException(EmptySourceMessage);

        if (_game?.IsRunning == true)
            await _game.PauseAsync(CancellationToken.None);

        if (_game is null && Project is null)
            throw new InvalidOperationException("先新建或打开录制。");

        var output = saveAs ? null : RecordingSavePath;
        if (output is null)
        {
            output = await PickLocalPathAsync(new FilePickerSaveOptions
            {
                Title = saveAs ? "另存为录制" : "保存录制",
                SuggestedFileName =
                    RecordingSavePath is null
                        ? "录制-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".krec"
                        : Path.GetFileName(RecordingSavePath),
                DefaultExtension = "krec",
                FileTypeChoices = [new("完整录制") { Patterns = ["*.krec"] }]
            });
            if (output is null)
                return;
        }

        await SaveRecordingToAsync(output);
    }

    public async Task SaveRecordingToAsync(string output)
    {
        if (_game is null && Project is null)
            throw new InvalidOperationException("先新建或打开录制。");

        if (!Path.GetExtension(output).Equals(".krec", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请使用 .krec 扩展名。");

        output = RecordingOutputPath(output);

        // Saving always means a playable .krec, never an implicit .ktas fallback.
        // Simulation/verification must succeed before the destination is touched.
        if (Project?.InvalidFrom is not null)
            await ApplyEditsAsync();

        var replay = _game is not null ? await _game.CaptureRecordingAsync() : Project!.Source;
        var bookmarks = _bookmarks.Where(m => m.Frame < replay.Count);
        if (_game is null && Project?.EmbeddedRecording is { } embedded)
        {
            var package = embedded with { Bookmarks = [.. bookmarks] };
            AtomicFile.Write(output, package.WriteTo);
        }
        else
        {
            var initial = await InitialDirectory();
            if (initial is null)
                return;

            RecordingPackage.Save(output, replay, initial, bookmarks, _game?.InitialSnapshot);
        }

        RecordingSavePath = output;
        _documentUnsaved = false;
        _saveRevision++;
        _savedLive = _game?.IsLive == true ? new(_game.BranchPath, replay) : null;
        Refresh();
        StatusLabel.Text = "已保存 .krec：录制、初始存档及重点。";
    }

    private void OpenSavedClick(object? s, RoutedEventArgs e)
    {
        try
        {
            if (RecordingSavePath is { } path)
                _ = Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path)!) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "打开目录失败：" + ex.Message;
        }
    }
}
