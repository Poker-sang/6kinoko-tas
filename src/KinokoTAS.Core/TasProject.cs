using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KinokoTAS.Core;

public readonly record struct Cell(int Frame, int Action);

public sealed record Edit(int Frame, int Action, bool Down);

public readonly record struct FrameIntent([property: JsonRequired] int SourceFrame, [property: JsonRequired] uint Mask)
{
    internal bool Down(int action) => (Mask & (1u << action)) != 0;
}

public sealed record ProjectManifest(
    int Version,
    string SourceName,
    Edit[] Edits,
    FrameIntent[]? Frames = null,
    FrameBookmark[]? Bookmarks = null);

public sealed record FrameLayoutChange(long Id, int First, int Removed, int Inserted, bool Forward);

internal sealed record EditPlan(int SourceCount, int? InvalidFrom, IReadOnlyList<FrameIntent> Frames)
{
    public bool ChangesLength => Frames.Count != SourceCount;

    public void Write(string path)
    {
        if (SourceCount == 0)
            throw new InvalidOperationException("空录制无法应用输入修改。");

        if (InvalidFrom is not { } first || first < 0)
            throw new InvalidOperationException("没有待执行的输入修改。");

        AtomicFile.Write(path, stream =>
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            writer.Write(ChangesLength ? "KTASED02"u8 : "KTASED01"u8);
            writer.Write(Frames.Count);
            writer.Write(first);
            if (ChangesLength)
                writer.Write(SourceCount);

            foreach (var frame in Frames)
                writer.Write(frame.Mask);
        });
    }
}

public sealed class TasProject
{
    private const int ManifestLimit = 128 * 1024 * 1024;

    public Replay Source { get; }

    public string SourceName { get; }

    public RecordingPackage? EmbeddedRecording { get; private set; }

    public FrameBookmark[]? EmbeddedBookmarks { get; private set; }

    private readonly List<FrameIntent> _frames;
    // Before the first layout change, source and draft frame numbers coincide. Later edits cannot move
    // the invalidation boundary earlier, so shifts never require renumbering this set.
    private readonly SortedSet<int> _editedSources = [];
    private readonly Stack<Action<bool>> _undo = [], _redo = [];
    private int _inputEditCount;
    private int? _layoutFrom;
    private long _nextLayoutId;
    private Dictionary<int, uint>? _paintingBefore;

    public int FrameCount => _frames.Count;

    public int EditCount => _inputEditCount + (_layoutFrom.HasValue ? 1 : 0);

    public bool HasLayoutChanges => _layoutFrom.HasValue;

    public bool IsPainting => _paintingBefore is not null;

    public bool CanUndo => _undo.Count > 0 && !IsPainting;

    public bool CanRedo => _redo.Count > 0 && !IsPainting;

    internal object RedoBranch { get; private set; } = new();

    public int? InvalidFrom
    {
        get
        {
            int? first = _editedSources.Count > 0 ? _editedSources.Min : null;
            if (_layoutFrom is { } layout)
                first = first is { } input ? Math.Min(layout, input) : layout;

            return first is { } index ? Math.Min(index, FrameCount - 1) : null;
        }
    }

    public event Action? Changed;

    public event Action<FrameLayoutChange>? LayoutChanged;

    private TasProject(Replay source, string sourceName, List<FrameIntent> frames)
    {
        Source = source;
        SourceName = sourceName;
        _frames = frames;
    }

    public TasProject(Replay source, string sourceName) : this(source, sourceName, new(source.Count))
    {
        for (var frame = 0; frame < source.Count; frame++)
            _frames.Add(new(frame, SourceMask(frame)));
    }

    public TasProject(RecordingPackage package, string sourceName) : this(package.Replay, sourceName)
    {
        EmbeddedRecording = package;
        EmbeddedBookmarks = package.Bookmarks;
    }

    private uint SourceMask(int frame)
    {
        if (frame < 0)
            return 0;

        uint mask = 0;
        for (var action = 0; action < Replay.ActionCount; action++)
            if (Source.Held(frame, action) > 0)
                mask |= 1u << action;

        return mask;
    }

    public int SourceFrame(int frame) => _frames[frame].SourceFrame;

    public bool IsEdited(int frame, int action) =>
        SourceFrame(frame) != frame || Down(frame, action) != (Source.Held(frame, action) > 0);

    public bool Down(int frame, int action) => _frames[frame].Down(action);

    public uint Mask(int frame) => _frames[frame].Mask;

    public void WriteEditPlan(string path) => new EditPlan(Source.Count, InvalidFrom, _frames).Write(path);

    private void SetMask(int frame, uint mask)
    {
        var previous = _frames[frame];
        var baseline = SourceMask(previous.SourceFrame);
        UpdateEdits(previous.SourceFrame, BitOperations.PopCount(previous.Mask ^ baseline),
            BitOperations.PopCount(mask ^ baseline));
        _frames[frame] = previous with { Mask = mask };
    }

    private void UpdateEdits(int sourceFrame, int before, int after)
    {
        _inputEditCount += after - before;
        if (sourceFrame < 0)
            return;

        if (after == 0)
            _editedSources.Remove(sourceFrame);
        else if (before == 0)
            _editedSources.Add(sourceFrame);
    }

    public void SetRange(int first, int last, int action, bool down)
    {
        if (first < 0 || last < first || last >= FrameCount || (uint) action >= Replay.ActionCount)
            throw new ArgumentOutOfRangeException(nameof(first));

        List<MaskChange>? changes = null;
        var changed = false;
        var bit = 1u << action;
        for (var frame = first; frame <= last; frame++)
        {
            uint before = Mask(frame), after = down ? before | bit : before & ~bit;
            if (before == after)
                continue;

            if (_paintingBefore is not null)
                _ = _paintingBefore.TryAdd(frame, before);
            else
                AddMaskChange(changes ??= [], frame, bit);

            SetMask(frame, after);
            changed = true;
        }

        if (changes is not null)
            RememberMasks(changes);

        if (changed)
            Changed?.Invoke();
    }

    private readonly record struct MaskChange(int First, int Last, uint Bits);

    private static void AddMaskChange(List<MaskChange> changes, int frame, uint bits)
    {
        if (changes.Count > 0)
        {
            var last = changes[^1];
            if (last.Bits == bits && (frame == last.Last + 1 || frame == last.First - 1))
            {
                changes[^1] = new(Math.Min(frame, last.First), Math.Max(frame, last.Last), bits);
                return;
            }
        }

        changes.Add(new(frame, frame, bits));
    }

    // Each frame occurs once per operation. Toggling just the changed bits works in both directions.
    private void RememberMasks(List<MaskChange> changes) =>
        Remember(_ =>
        {
            foreach (var change in changes)
                for (var frame = change.First; frame <= change.Last; frame++)
                    SetMask(frame, Mask(frame) ^ change.Bits);
        });

    private void Remember(Action<bool> change)
    {
        _undo.Push(change);
        if (_redo.Count > 0)
        {
            _redo.Clear();
            RedoBranch = new();
        }
    }

    public void BeginPaint()
    {
        if (IsPainting)
            throw new InvalidOperationException("绘制尚未结束。");

        _paintingBefore = [];
    }

    public void EndPaint()
    {
        if (_paintingBefore is not { } original)
            return;

        _paintingBefore = null;
        List<MaskChange>? changes = null;
        foreach (var (frame, before) in original)
        {
            var bits = before ^ Mask(frame);
            if (bits != 0)
                AddMaskChange(changes ??= [], frame, bits);
        }

        if (changes is not null)
            RememberMasks(changes);

        Changed?.Invoke();
    }

    private void IndexLayout(int first, IReadOnlyList<FrameIntent> changed, bool inserting)
    {
        foreach (var intent in changed)
        {
            var edits = BitOperations.PopCount(intent.Mask ^ SourceMask(intent.SourceFrame));
            if (edits > 0)
                UpdateEdits(intent.SourceFrame, inserting ? 0 : edits, inserting ? edits : 0);
        }

        if (_layoutFrom is { } earlier && earlier < first)
            return;

        while (first < FrameCount && _frames[first].SourceFrame == first)
            first++;

        _layoutFrom = first == FrameCount && FrameCount == Source.Count ? null : first;
    }

    private void ChangeLayout(int first, IReadOnlyList<FrameIntent> frames, bool insert)
    {
        var id = ++_nextLayoutId;
        void Apply(bool forward)
        {
            var inserting = forward == insert;
            if (inserting)
                _frames.InsertRange(first, frames);
            else
                _frames.RemoveRange(first, frames.Count);

            IndexLayout(first, frames, inserting);
            LayoutChanged?.Invoke(new(id, first, insert ? 0 : frames.Count, insert ? frames.Count : 0, forward));
        }

        Remember(Apply);
        Apply(true);
        Changed?.Invoke();
    }

    public void InsertFrames(int before, int count)
    {
        if (IsPainting || before < 0 || before > FrameCount || count < 1 || count > Replay.MaxFrames - FrameCount)
            throw new ArgumentOutOfRangeException(nameof(count));

        ChangeLayout(before, Enumerable.Repeat(new FrameIntent(-1, 0), count).ToArray(), insert: true);
    }

    public void DeleteFrames(int first, int count)
    {
        if (IsPainting || first < 0 || count < 1 || first > FrameCount - count || count >= FrameCount)
            throw new ArgumentOutOfRangeException(nameof(count), "至少保留一帧。");

        ChangeLayout(first, _frames.GetRange(first, count), insert: false);
    }

    public void Undo()
    {
        if (!IsPainting && _undo.TryPop(out var change))
        {
            change(false);
            _redo.Push(change);
            Changed?.Invoke();
        }
    }

    public void Redo()
    {
        if (!IsPainting && _redo.TryPop(out var change))
        {
            change(true);
            _undo.Push(change);
            Changed?.Invoke();
        }
    }

    public void ExportSource(string path) => AtomicFile.Write(path, stream => stream.Write(Source.Bytes.Span));

    public void Save(string path) => Save(path, null, null);

    public void Save(string path, string? initial, IEnumerable<FrameBookmark>? bookmarks,
        IReadOnlyList<InitialFile>? expectedInitial = null) => SaveSnapshot(path, initial, bookmarks, expectedInitial);

    internal EditPlan SaveSnapshot(string path, string? initial, IEnumerable<FrameBookmark>? bookmarks,
        IReadOnlyList<InitialFile>? expectedInitial)
    {
        var marks = (bookmarks ?? EmbeddedBookmarks ?? []).ToArray();
        if (string.IsNullOrWhiteSpace(SourceName))
            throw new InvalidDataException("草稿来源名称无效。");

        if (marks.Any(m => m is null || m.Frame < 0 || m.Frame >= FrameCount || string.IsNullOrWhiteSpace(m.Name)))
            throw new InvalidDataException("草稿重点无效。");

        var package = initial is not null
            ? RecordingPackage.Capture(Source, initial, [], expectedInitial)
            : new RecordingPackage(Source, [], EmbeddedRecording?.Initial ?? new());
        // The recovery draft and simulation must use the same frame snapshot, even if editing resumes.
        var frames = _frames.ToArray();
        var plan = new EditPlan(Source.Count, InvalidFrom, frames);
        AtomicFile.Write(path, stream =>
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
            using (var raw = zip.CreateEntry("source.krec", CompressionLevel.Optimal).Open())
                package.WriteTo(raw);

            var manifest = new ProjectManifest(3, SourceName, [], frames, marks);
            using var json = zip.CreateEntry("project.json", CompressionLevel.Optimal).Open();
            JsonSerializer.Serialize(json, manifest, RecordingJsonContext.Default.ProjectManifest);
            // In create mode the entry stream counts uncompressed bytes, while ZipArchiveEntry.Length is unavailable.
            if (json.Position > ManifestLimit)
                throw new InvalidDataException("项目清单超过大小限制。");
        });
        return plan;
    }

    public static TasProject Load(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count != 2)
            throw new InvalidDataException("项目内容无效。");

        var raw = zip.GetEntry("source.krec") ?? throw new InvalidDataException("缺少原始录制。");
        var json = zip.GetEntry("project.json") ?? throw new InvalidDataException("缺少项目清单。");
        if (json.Length > ManifestLimit)
            throw new InvalidDataException("项目超过大小限制。");

        using var metadata = json.Open();
        var manifest = JsonSerializer.Deserialize(metadata, RecordingJsonContext.Default.ProjectManifest) ??
                       throw new InvalidDataException("项目清单为空。");
        if (manifest.Version != 3 || manifest.Edits is null || string.IsNullOrWhiteSpace(manifest.SourceName))
            throw new InvalidDataException("请使用包含初始存档的新版 .ktas 草稿。");

        using var memory = new MemoryStream(RecordingPackage.ReadEntry(raw, RecordingPackage.EmbeddedLimit), false);
        var package = RecordingPackage.Load(memory);
        var replay = package.Replay;
        if (manifest.Frames is not { } frames || frames.Length is 0 && replay.Count > 0 ||
            frames.Length > Replay.MaxFrames || manifest.Edits.Length > 0)
            throw new InvalidDataException("项目帧布局无效。");

        var previousSource = -1;
        foreach (var frame in frames)
        {
            if (frame.SourceFrame < -1 || frame.SourceFrame >= replay.Count ||
                frame.Mask >> Replay.ActionCount != 0 ||
                (frame.SourceFrame >= 0 && frame.SourceFrame <= previousSource))
                throw new InvalidDataException("项目含无效或重复来源帧。");

            if (frame.SourceFrame >= 0)
                previousSource = frame.SourceFrame;
        }

        if (manifest.Bookmarks is null || manifest.Bookmarks.Any(m =>
                m is null || m.Frame < 0 || m.Frame >= frames.Length || string.IsNullOrWhiteSpace(m.Name)))
            throw new InvalidDataException("草稿重点无效。");

        var project = new TasProject(replay, manifest.SourceName, [.. frames])
        {
            EmbeddedRecording = package,
            EmbeddedBookmarks = manifest.Bookmarks
        };
        project.IndexLayout(0, project._frames, inserting: true);
        return project;
    }
}

public static class AtomicFile
{
    public static void Write(string path, Action<Stream> write) => Write(path, write, overwrite: true);

    public static void Write(string path, Action<Stream> write, bool overwrite)
    {
        path = Path.GetFullPath(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(true);
            }

            File.Move(temp, path, overwrite);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
