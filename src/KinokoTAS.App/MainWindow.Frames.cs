using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private static readonly double[] _Speeds = [0.25, 0.5, 0.75, 1, 2, 4];
    private TasProject? _paintingProject;
    private bool _paintingDown;
    private bool _changingSpeed;
    private bool _frameToolsReady;
    private double _selectedSpeed = 1;

    private readonly BookmarkLayoutHistory _bookmarkLayouts = new();

    private void InitializeFrameTools()
    {
        _frameToolsReady = true;
        Timeline.BeginPainting = (frame, action) =>
        {
            if (_busy || _gameCommand || Project is null || Timeline.LiveMasks is not null)
                return false;

            _paintingProject = Project;
            _paintingDown = !Project.Down(frame, action);
            Project.BeginPaint();
            return true;
        };
        Timeline.PaintRange += (first, last, action) => _paintingProject?.SetRange(first, last, action, _paintingDown);
        Timeline.PaintCompleted += () =>
        {
            _paintingProject?.EndPaint();
            _paintingProject = null;
        };
    }

    private void OnFrameLayoutChanged(FrameLayoutChange change)
    {
        if (Project is null)
            return;

        var marks = _bookmarkLayouts.Apply(Project, _bookmarks, change);
        // Layout history sorts by frame. Restore the saved row order when undo brings back the same marks.
        if (!Project.HasLayoutChanges && !_documentUnsaved && marks.Length == _savedBookmarks.Length &&
            marks.SequenceEqual(_savedBookmarks.OrderBy(mark => mark.Frame)))
            marks = _savedBookmarks;

        _bookmarks.Clear();
        foreach (var mark in marks)
            _bookmarks.Add(mark);

        UpdateFrameBounds();
    }

    private void UpdateFrameBounds()
    {
        var maximum = Math.Max(0, Timeline.FrameCount - 1);
        FrameScroll.Maximum = maximum;
        Timeline.SelectedFrame = Math.Clamp(Timeline.SelectedFrame, 0, maximum);
        SetMaximum(JumpFrame);
        SetMaximum(RangeStart);
        SetMaximum(RangeEnd);

        void SetMaximum(NumericUpDown input)
        {
            // Clip existing positions on shrink without changing how invalid typed values are handled.
            if (input.Maximum > maximum && input.Value > maximum)
                input.Value = maximum;

            input.Maximum = maximum;
        }
    }

    private TasProject? PrepareFrameEdit()
    {
        if (Project is null || _busy || _gameCommand)
            return null;

        if (_game?.IsLive == true)
        {
            StatusLabel.Text = "先关闭录制开关，再编辑帧。";
            return null;
        }

        // A keyboard command can arrive while the pointer still owns an unfinished stroke.
        Timeline.FinishPainting();
        return Project;
    }

    private void RequireAppliedLayout()
    {
        if (Project?.InvalidFrom is not null)
            throw new InvalidOperationException("时间轴编辑尚未应用。请点“应用到录制”（F5），或 Ctrl+S 应用并保存，再查看修改后的画面。");
    }

    public void InsertEmptyFrames(int before, int count)
    {
        if (PrepareFrameEdit() is not { } project)
            return;

        project.InsertFrames(before, count);
        FollowLatest.IsChecked = false;
        SelectFrame(before);
        StatusLabel.Text = $"已插入 {count} 帧空白输入；应用修改后生效。";
    }

    public void DeleteFrameRange(int first, int last)
    {
        if (PrepareFrameEdit() is not { } project)
            return;

        project.DeleteFrames(first, checked(last - first + 1));
        FollowLatest.IsChecked = false;
        SelectFrame(first);
        StatusLabel.Text = "已删除选定帧；应用修改后生效，Ctrl+Z 可撤销。";
    }

    private void InsertFramesClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            InsertEmptyFrames(Timeline.SelectedFrame, (int) (InsertCount.Value ?? 1));
        }
        catch (Exception error)
        {
            StatusLabel.Text = error.Message;
        }
    }

    private void AppendFramesClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            if (Project is not null)
                InsertEmptyFrames(Project.FrameCount, (int) (InsertCount.Value ?? 1));
        }
        catch (Exception error)
        {
            StatusLabel.Text = error.Message;
        }
    }

    private void DeleteFramesClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            DeleteFrameRange((int) (RangeStart.Value ?? 0), (int) (RangeEnd.Value ?? 0));
        }
        catch (Exception error)
        {
            StatusLabel.Text = error.Message;
        }
    }

    private async void SpeedChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!_frameToolsReady || _changingSpeed || sender is not ComboBox picker || picker.SelectedIndex < 0)
            return;

        double previous = _selectedSpeed, next = _Speeds[picker.SelectedIndex];
        if (_gameCommand || _busy)
        {
            _changingSpeed = true;
            picker.SelectedIndex = Array.IndexOf(_Speeds, previous);
            _changingSpeed = false;
            return;
        }

        await Operate(async () =>
        {
            try
            {
                if (_game is not null)
                    await _game.SetSpeedAsync(next);

                _selectedSpeed = next;
                StatusLabel.Text = $"播放/录制速度 {next:0.##}×；模拟时间保持每秒 60 帧。";
            }
            catch
            {
                _changingSpeed = true;
                picker.SelectedIndex = Array.IndexOf(_Speeds, previous);
                _changingSpeed = false;
                throw;
            }
        });
    }
}
