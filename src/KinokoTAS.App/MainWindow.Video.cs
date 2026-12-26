using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private string? _ffmpegExe;
    private CancellationTokenSource? _videoExport;

    public bool IsVideoExporting => _videoExport is not null;

    public int CurrentGameProcessId => _game?.GameProcessId ?? 0;

    private sealed class VideoProgress(Action<VideoExportProgress> report) : IProgress<VideoExportProgress>
    {
        public void Report(VideoExportProgress value) => report(value);
    }

    public void CancelVideoExport()
    {
        if (_videoExport is not { } cancel)
            return;

        VideoProgressLabel.Text = "正在取消视频导出…";
        cancel.Cancel();
    }

    private void CancelVideoExportClick(object? sender, RoutedEventArgs args) => CancelVideoExport();

    private async void ExportVideoClick(object? sender, RoutedEventArgs args)
    {
        if (_videoExport is not null || _dialogs.IsOpen || _busy || _gameCommand)
            return;

        var saved = RecordingSavePath;
        try
        {
            if (saved is null || !File.Exists(saved) || !RecordingPackage.IsPackage(saved))
                throw new InvalidOperationException("请先用 Ctrl+S 保存为 .krec，再导出视频。导出使用已保存的录制。");

            var package = RecordingPackage.Load(saved);
            if (package.Replay.Count == 0)
                throw new InvalidOperationException("空录制无法导出视频。");

            _ffmpegExe = File.Exists(_ffmpegExe) ? _ffmpegExe : VideoExporter.FindEncoder();
            if (_ffmpegExe is null)
            {
                _ffmpegExe = await PickLocalPathAsync(new FilePickerOpenOptions
                {
                    Title = "选择 FFmpeg 程序（也可将 ffmpeg 放在 TAS 程序旁）",
                    AllowMultiple = false
                });
                if (_ffmpegExe is null)
                    return;
            }

            if (await PickGame() is null)
                return;

            SaveSettings();
            var range = await _dialogs.ChooseVideoRangeAsync(saved, package.Replay.Count);
            if (range is null)
                return;

            var output = await PickLocalPathAsync(new FilePickerSaveOptions
            {
                Title = "导出无声 MP4",
                SuggestedFileName = Path.GetFileNameWithoutExtension(saved) + ".mp4",
                DefaultExtension = "mp4",
                FileTypeChoices = [new("MP4 视频") { Patterns = ["*.mp4"] }]
            });
            if (output is null)
                return;

            await ExportVideoToAsync(output, range.Value.First, range.Value.Last, _ffmpegExe, null, package);
        }
        catch (Exception ex)
        {
            VideoExportBar.IsVisible = true;
            var source = saved is null ? "" : Path.GetFileName(saved) + " · ";
            VideoProgressLabel.Text = source + (ex is OperationCanceledException
                ? "视频导出已取消，原录制和已有视频保留。"
                : "视频导出失败：" + ex.Message);
        }
    }

    public Task<VideoExportResult> ExportVideoToAsync(string output, int first, int last, string encoder,
        string? engine = null) => ExportVideoToAsync(output, first, last, encoder, engine, null);

    private async Task<VideoExportResult> ExportVideoToAsync(string output, int first, int last, string encoder,
        string? engine, RecordingPackage? snapshot)
    {
        if (_videoExport is not null)
            throw new InvalidOperationException("已有视频正在导出。");

        var saved = RecordingSavePath ?? throw new InvalidOperationException("请先保存 .krec。");
        var source = Path.GetFileName(saved);
        var executable = engine ?? _gameExe ?? throw new InvalidOperationException("请先选择游戏程序。");
        output = RecordingOutputPath(output);
        using var cancel = new CancellationTokenSource();
        _videoExport = cancel;
        ExportVideoButton.IsEnabled = false;
        VideoProgressLabel.Text = $"{source} · 正在准备视频导出…";
        VideoExportBar.IsVisible = true;
        CancelVideoExportButton.IsVisible = true;
        try
        {
            var progress = new VideoProgress(p => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_videoExport, cancel) || cancel.IsCancellationRequested)
                    return;

                VideoProgressLabel.Text =
                    $"{source} · {p.Stage} · {p.Completed:N0} / {p.Total:N0} 帧 · {100.0 * p.Completed / p.Total:F0}%";
            }));
            var result = await _workspace.ExportVideoAsync(saved, executable, output, first, last, encoder, progress,
                cancel.Token, snapshot);
            VideoProgressLabel.Text = $"{source} · 已导出 {result.Frames:N0} 帧 · 无声 60 FPS · {result.Path}";
            return result;
        }
        catch
        {
            VideoExportBar.IsVisible = false;
            throw;
        }
        finally
        {
            _videoExport = null;
            ExportVideoButton.IsEnabled = true;
            CancelVideoExportButton.IsVisible = false;
        }
    }
}
