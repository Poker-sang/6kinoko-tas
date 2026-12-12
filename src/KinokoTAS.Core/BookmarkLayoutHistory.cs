using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace KinokoTAS.Core;

public sealed class BookmarkLayoutHistory
{
    // A discarded recovery must not keep its entire replay alive through the bookmark history.
    private readonly ConditionalWeakTable<TasProject, Dictionary<long, List<FrameBookmark>>> _projects = new();

    public void Clear() => _projects.Clear();

    public FrameBookmark[] Apply(TasProject project, IEnumerable<FrameBookmark> bookmarks, FrameLayoutChange change)
    {
        var history = _projects.GetValue(project, static _ => []);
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
        if (history.Remove(change.Id, out var restored))
            retained.AddRange(restored);

        if (lost.Count > 0)
            history.Add(change.Id, lost);

        return [.. retained.OrderBy(mark => mark.Frame)];
    }
}
