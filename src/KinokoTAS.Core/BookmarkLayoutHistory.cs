using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace KinokoTAS.Core;

public sealed class BookmarkLayoutHistory
{
    // Deleted marks live with the project. Marks on undone insertions only live until redo is discarded.
    private readonly ConditionalWeakTable<object, Dictionary<long, List<FrameBookmark>>> _removed = new();

    public void Clear() => _removed.Clear();

    public FrameBookmark[] Apply(TasProject project, IEnumerable<FrameBookmark> bookmarks, FrameLayoutChange change)
    {
        var removed = change.Forward ? change.Removed : change.Inserted;
        var inserted = change.Forward ? change.Inserted : change.Removed;
        var end = change.First + removed;
        var retained = new List<FrameBookmark>();
        var lost = new List<FrameBookmark>();
        foreach (var mark in bookmarks)
            if (mark.Frame < change.First)
                retained.Add(mark);
            else if (mark.Frame < end)
                lost.Add(mark);
            else
                retained.Add(mark with { Frame = mark.Frame + inserted - removed });

        // Undo and redo alternate for each change. Restore what the last pass removed.
        var restoreFrom = change.Forward ? project.RedoBranch : project;
        if (_removed.TryGetValue(restoreFrom, out var history) && history.Remove(change.Id, out var restored))
            retained.AddRange(restored);

        if (lost.Count > 0)
        {
            var owner = change.Forward ? project : project.RedoBranch;
            _removed.GetValue(owner, static _ => []).Add(change.Id, lost);
        }

        return [.. retained.OrderBy(mark => mark.Frame)];
    }
}
