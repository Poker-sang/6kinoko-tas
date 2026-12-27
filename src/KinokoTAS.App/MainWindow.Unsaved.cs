using System;
using System.IO;
using System.Threading.Tasks;
using KinokoTAS.App.Controls;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow
{
    private bool _closePending, _documentUnsaved;
    private long _saveRevision;
    private SavedLiveRecording? _savedLive;

    private sealed class SavedLiveRecording(string path, Replay replay)
    {
        public string Path { get; } = path;
        public int Frames { get; } = replay.Count;
        public string Hash { get; } = replay.Sha256;

        private readonly int _length = replay.Bytes.Length;
        private DateTime? _checkedWriteTime;
        private bool _matches;

        public void InvalidateClosedBranch() => _checkedWriteTime = null;

        public bool MatchesClosedBranch()
        {
            // After exit the progress file can be stale. Avoid hashing the finished branch on every UI tick.
            var file = new FileInfo(Path);
            if (file.Length != _length)
                return false;

            if (_checkedWriteTime != file.LastWriteTimeUtc)
            {
                _matches = FileGameSession.HashFile(Path) == Hash;
                _checkedWriteTime = file.LastWriteTimeUtc;
            }

            return _matches;
        }
    }

    public bool HasUnsavedChanges
    {
        get
        {
            if (Project?.InvalidFrom is not null || _documentUnsaved || HasBookmarkChanges)
                return true;

            if (_game?.IsLive != true)
                return false;

            if (_savedLive is null || _savedLive.Path != _game.BranchPath)
                return true;

            // An unreadable progress mailbox must not mark the recording clean
            // or throw out of the UI timer while updating the title.
            try
            {
                return _game.IsRunning
                    ? _savedLive.Frames != _game.ReadState()?.Completed
                    : !_savedLive.MatchesClosedBranch();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return true;
            }
        }
    }

    private enum LeaveDecision
    {
        Cancel,
        Discard,
        Saved
    }

    private async Task<LeaveDecision> ConfirmSaveChangesAsync()
    {
        if (_dialogs.IsOpen)
            return LeaveDecision.Cancel;

        await PauseForDialogAsync();
        // A same-size replacement can preserve the last write time. Recheck before leaving the document.
        _savedLive?.InvalidateClosedBranch();
        if (!HasUnsavedChanges)
            return LeaveDecision.Saved;

        var result = await _dialogs.AskSaveChangesAsync(Project?.InvalidFrom is not null);
        if (result == ContentDialogResult.Secondary)
            return LeaveDecision.Discard;

        if (result != ContentDialogResult.Primary)
            return LeaveDecision.Cancel;

        var previous = _saveRevision;
        await SaveRecordingAsync();
        return _saveRevision != previous ? LeaveDecision.Saved : LeaveDecision.Cancel;
    }
}
