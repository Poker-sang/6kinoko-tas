using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinokoTAS.App;
using KinokoTAS.App.Controls;
using KinokoTAS.Core;

internal static class Program
{
    private static void Check(bool condition, string name)
    {
        if (!condition)
            throw new Exception(name);

        Console.WriteLine("PASS " + name);
    }

    private static bool WaitUntil(Func<bool> ready, int timeoutMs = 5_000, Action? refresh = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline)
                return false;

            Dispatcher.UIThread.RunJobs();
            refresh?.Invoke();
            Thread.Sleep(5);
        }

        return true;
    }

    private static void WaitForUi(Task task, int timeoutMs = 30_000,
        [CallerArgumentExpression(nameof(task))] string? operation = null)
    {
        if (!WaitUntil(() => task.IsCompleted, timeoutMs))
            throw new TimeoutException($"UI operation timed out: {operation}");

        task.GetAwaiter().GetResult();
    }

    private static void WaitForPreview(MainWindow window)
    {
        var image = window.FindControl<Image>("GameImage")!;
        if (!WaitUntil(() => image.Source is not null, 10_000, window.RefreshGameView))
            throw new TimeoutException("Embedded preview did not arrive");
    }

    private static void Reject(byte[] b, string name)
    {
        try
        {
            Replay.Parse(b);
        }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS " + name);
            return;
        }

        throw new Exception(name);
    }

    private static byte[] Fixture(int count = 180, uint[]? masks = null)
    {
        using var recording = new FakeRecording();
        for (var frame = 0; frame < count; frame++)
            recording.Append(masks?[frame]);

        return recording.Snapshot();
    }

    private sealed class FakeRecording : IDisposable
    {
        private readonly MemoryStream _prefix = new();
        private readonly BinaryWriter _writer;
        private readonly int[] _held = new int[19];
        private ulong _chain = 14695981039346656037;

        public long Count { get; private set; }

        public FakeRecording()
        {
            _writer = new(_prefix);
            _writer.Write("KINORPL1"u8);
            _writer.Write(1u);
            _writer.Write(19u);
            _writer.Write(System.Text.Encoding.ASCII.GetBytes(new string('a', 64)));
        }

        public void Append(uint? mask)
        {
            _writer.Write((byte) 1);
            var start = (int) _prefix.Position;
            _writer.Write((ulong) Count);
            Span<byte> released = stackalloc byte[19];
            for (var a = 0; a < _held.Length; a++)
            {
                var down = mask is { } input ? (input & (1u << a)) != 0 : a == 4 && Count < 60 || a == 1;
                released[a] = (byte) (_held[a] > 0 && !down ? 1 : 0);
                _held[a] = down ? _held[a] + 1 : 0;
                _writer.Write(_held[a]);
            }

            _writer.Write(released);
            for (var a = 0; a < 8; a++)
                _writer.Write(0);

            _writer.Write(0u);
            for (var a = 0; a < 10; a++)
                _writer.Write(a == 0 ? 258 : 0);

            _writer.Write((uint) (1000 + Count * 1000 / 60));
            _writer.Write(42u);
            _writer.Write(42u);
            _writer.Write((ulong) Count * 17 + mask.GetValueOrDefault());
            var record = _prefix.GetBuffer().AsSpan(start, (int) _prefix.Position - start);
            if (record.Length != 199)
                throw new Exception("fixture size");

            _chain = Replay.Hash(record, _chain);
            _writer.Write(Replay.Hash(record));
            Count++;
        }

        public void WritePrefix(Stream output) => _prefix.WriteTo(output);

        public byte[] Snapshot()
        {
            // A snapshot has its own trailer. The live prefix must remain appendable.
            var bytes = new byte[_prefix.Length + 17];
            using var stream = new MemoryStream(bytes);
            WritePrefix(stream);
            using var writer = new BinaryWriter(stream);
            writer.Write((byte) 0);
            writer.Write((ulong) Count);
            writer.Write(_chain);
            return bytes;
        }

        public void Dispose() => _writer.Dispose();
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("-pixel_format"))
        {
            if (Environment.GetEnvironmentVariable("FFREPORT") is not null)
                throw new InvalidOperationException("FFmpeg inherited a report path.");

            using var input = Console.OpenStandardInput();
            using var output = File.Create(args[^1]);
            input.CopyTo(output);
            if (args[^1].Contains("encoder-fail"))
            {
                Console.Error.WriteLine("injected encoder failure");
                return 9;
            }

            return 0;
        }

        if (args.Contains("--tas-dir"))
            return FakeEngine(args);

        try
        {
            var output = Path.GetFullPath(args.Length > 0
                ? args[0]
                : "artifacts/checks-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            if (Directory.Exists(output))
                throw new Exception("Use a fresh output directory");

            Directory.CreateDirectory(output);
            var data = Fixture();
            var replayPath = Path.Combine(output, "synthetic.krec");
            File.WriteAllBytes(replayPath, data);
            var corrupt = (byte[]) data.Clone();
            var replay = Replay.Parse(corrupt);
            FrameEditingChecks.Run(replay, output);
            Check(replay.Count == 180 && replay.Held(59, 4) == 60 && replay.Released(60, 4),
                "wire values and releases");
            Check(replay.Clock(60) == 2000 && replay.RandomBefore(60) == 42 && replay.Checkpoint(60) == 1020,
                "wire diagnostic offsets");
            corrupt[100] ^= 1;
            Reject(corrupt, "corrupt frame rejected");
            Check(replay.Bytes.Span.SequenceEqual(data), "caller buffer changes cannot alter a parsed replay");
            Reject(data[..^1], "truncation rejected");
            Reject([.. data, 0], "trailing bytes rejected");
            corrupt = (byte[]) data.Clone();
            corrupt[12] = 18;
            Reject(corrupt, "schema mismatch rejected");
            var project = new TasProject(replay, "synthetic.krec");
            project.SetRange(5, 9, 4, false);
            Check(project.EditCount == 5 && !project.Down(5, 4) && project.InvalidFrom == 5, "range edit");
            project.Undo();
            Check(project.EditCount == 0 && project.Down(5, 4), "undo batch");
            project.Redo();
            Check(project.EditCount == 5, "redo batch");
            var path = Path.Combine(output, "edited.ktas");
            project.Save(path);
            var loaded = TasProject.Load(path);
            Check(loaded.EditCount == 5 && !loaded.Down(9, 4) && loaded.Source.Bytes.Span.SequenceEqual(data),
                "project preserves exact source");
            loaded.ExportSource(Path.Combine(output, "export.krec"));
            Check(File.ReadAllBytes(Path.Combine(output, "export.krec")).SequenceEqual(data), "export exact original");
            var emptyPath = Path.Combine(output, "empty.ktas");
            new TasProject(Replay.Parse(Fixture(0)), "empty.krec").Save(emptyPath);
            var empty = TasProject.Load(emptyPath);
            empty.InsertFrames(0, 1);
            var emptyPlan = Path.Combine(output, "empty.bin");
            try
            {
                empty.WriteEditPlan(emptyPlan);
                throw new Exception("empty source generated an invalid engine plan");
            }
            catch (InvalidOperationException)
            {
                Check(empty.Source.Count == 0 && !File.Exists(emptyPlan),
                    "empty drafts roundtrip without emitting an unsupported zero-source edit plan");
            }

            var atomic = Path.Combine(output, "atomic.txt");
            File.WriteAllText(atomic, "keep");
            try
            {
                AtomicFile.Write(atomic, s => throw new IOException("injected"));
            }
            catch (IOException)
            {
            }

            Check(File.ReadAllText(atomic) == "keep", "failed save preserves old file");
            var recoveryOutput = Path.Combine(output, "recovered.krec");
            try
            {
                AtomicFile.Write(recoveryOutput, stream =>
                {
                    stream.Write(data);
                    File.WriteAllText(recoveryOutput, "other");
                }, overwrite: false);
                throw new Exception("recovery replaced an existing recording");
            }
            catch (IOException)
            {
                Check(File.ReadAllText(recoveryOutput) == "other", "recovery preserves a file created during the write");
            }

            if (args.Length > 1)
            {
                var real = Replay.Load(args[1]);
                Check(real.Count > 0, "user recording read-only: " + real.Count + " frames");
            }

            var liveFile = Path.Combine(output, "partial.krec");
            File.WriteAllBytes(liveFile, data[..(Replay.HeaderSize + Replay.RecordSize + 17)]);
            var liveReader = new LiveTimeline();
            liveReader.Read(liveFile, 2);
            Check(liveReader.Masks.Count == 1, "live reader ignores incomplete record");
            var prefix = data[..(Replay.HeaderSize + 3 * Replay.RecordSize)];
            prefix[^1] ^= 1;
            File.WriteAllBytes(liveFile, prefix);
            liveReader.Read(liveFile, 2);
            Check(liveReader.Masks.Count == 2 && (liveReader.Masks[1] & (1u << 4)) != 0,
                "live reader incrementally appends only acknowledged input");
            try
            {
                liveReader.Read(liveFile, 3);
                throw new Exception("corrupt live frame accepted");
            }
            catch (InvalidDataException)
            {
                var retained = liveReader.Masks.Count;
                File.WriteAllBytes(liveFile, data);
                liveReader.Read(liveFile, 3);
                Check(retained == 2 && liveReader.Masks.Count == 3 && liveReader.Masks[2] == liveReader.Masks[1],
                    "live reader retries a damaged tail after the writer finishes it");
            }

            var fakeExe = ProtocolCheck(output, replayPath).GetAwaiter().GetResult();
            WorkspaceChecks.RunAsync(replay, fakeExe, output, Check).GetAwaiter().GetResult();
            VideoChecks(fakeExe, output, replayPath).GetAwaiter().GetResult();
            var marks = new[] { new FrameBookmark(2, "Boss 前"), new FrameBookmark(10, "重点") };
            var bundle = RecordingLibrary.SaveBundle(output, replay, Path.Combine(output, "initial"), marks);
            Check(Replay.Load(bundle).Bytes.Span.SequenceEqual(data), "saved bundle preserves exact replay");
            Check(
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(bundle)!, "initial", "marisaA.dat")) == "original",
                "saved bundle includes initial saves");
            Check(RecordingLibrary.LoadBookmarks(bundle + ".bookmarks.json", replay.Count).SequenceEqual(marks),
                "named bookmarks survive bundle save and reload");
            var missingMarks = Path.Combine(output, "missing-bookmarks.json");
            try
            {
                RecordingLibrary.LoadRequiredBookmarks(missingMarks, replay.Count);
                throw new Exception("missing recovery bookmarks accepted");
            }
            catch (FileNotFoundException)
            {
                Check(RecordingLibrary.LoadBookmarks(missingMarks, replay.Count).Length == 0,
                    "only optional legacy bookmarks can be absent");
            }

            var packed = Path.Combine(output, "single.krec");
            RecordingPackage.Save(packed, replay, Path.Combine(output, "initial"), marks);
            var package = RecordingPackage.Load(packed);
            Check(Replay.Load(packed).Bytes.Span.SequenceEqual(data) && package.Bookmarks.SequenceEqual(marks),
                "single-file replay and bookmarks roundtrip");
            var unpack = Path.Combine(output, "unpacked-initial");
            package.ExtractInitial(unpack);
            Check(File.ReadAllText(Path.Combine(unpack, "marisaA.dat")) == "original",
                "single-file initial saves roundtrip");
            Check(new FileInfo(packed).Length < data.Length, "replay package compression reduces fixture size");
            var beforeOversizedSave = File.ReadAllBytes(packed);
            try
            {
                RecordingPackage.Save(packed, replay, Path.Combine(output, "initial"),
                    [new FrameBookmark(0, new string('x', 1024 * 1024))]);
                throw new Exception("unreadable oversized manifest was saved");
            }
            catch (InvalidDataException)
            {
                Check(File.ReadAllBytes(packed).SequenceEqual(beforeOversizedSave),
                    "oversized bookmark metadata cannot replace a readable package");
            }

            var duplicate = package with { Initial = new() { ["Slot.dat"] = [1], ["slot.dat"] = [2] } };
            using var duplicateOutput = new MemoryStream();
            try
            {
                duplicate.WriteTo(duplicateOutput);
                throw new Exception("case-insensitive duplicate was written to a recording");
            }
            catch (InvalidDataException)
            {
                Check(duplicateOutput.Length == 0, "duplicate initial names are rejected before writing the package");
            }

            var badPack = Path.Combine(output, "invalid.krec");
            File.Copy(packed, badPack);
            using (var zip = System.IO.Compression.ZipFile.Open(badPack, System.IO.Compression.ZipArchiveMode.Update))
                zip.CreateEntry("../escape.dat");

            var rejected = false;
            try
            {
                RecordingPackage.Load(badPack);
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }

            Check(rejected, "unexpected package entry rejected before extraction");
            var broken = Path.Combine(output, "damaged.krec");
            File.Copy(packed, broken);
            using (var zip = System.IO.Compression.ZipFile.Open(broken, System.IO.Compression.ZipArchiveMode.Update))
            {
                zip.GetEntry("initial/marisaA.dat")!.Delete();
                using var changed = zip.CreateEntry("initial/marisaA.dat").Open();
                changed.WriteByte(1);
            }

            rejected = false;
            try
            {
                RecordingPackage.Load(broken);
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }

            Check(rejected, "changed packaged save rejected by hash");
            var packedSession = new FileGameSession(fakeExe, Path.Combine(output, "packed-session"), packed, unpack,
                replay.Identity);
            packedSession.StartAsync().GetAwaiter().GetResult();
            Check(File.ReadAllBytes(Path.Combine(packedSession.SessionDirectory, "source.krec")).SequenceEqual(data),
                "game receives unpacked legacy wire format");
            packedSession.StopAsync().GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseSkia().UseHeadless(new() { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            if (OperatingSystem.IsWindows())
            {
                var profile = Path.Combine(output, "migration");
                var legacy = Path.Combine(profile, "KinokoTAS");
                var current = Path.Combine(profile, "6kinokoTAS");
                var cache = Path.Combine(legacy, "bookmarks", replay.Sha256.ToUpperInvariant() + ".json");
                RecordingLibrary.SaveBookmarks(cache, marks);
                var settings = $$"""{"GameExe":"{{System.Text.Json.JsonEncodedText.Encode(fakeExe)}}","Embedded":true}""";
                File.WriteAllText(Path.Combine(legacy, "settings.json"), settings);
                var other = Path.Combine(legacy, "other.txt");
                File.WriteAllText(other, "preserve");
                File.SetAttributes(other, FileAttributes.ReadOnly);
                using (File.Open(cache, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var interrupted = new MainWindow(profile, output);
                    interrupted.Show();
                    Check(Directory.GetDirectories(profile).SequenceEqual([legacy]) && new FileInfo(other).IsReadOnly,
                        "interrupted migration leaves only the unchanged legacy profile");
                    interrupted.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                var retry = new MainWindow(profile, output);
                retry.Show();
                WaitForUi(retry.OpenPathAsync(replayPath));
                Check(retry.FindControl<ListBox>("BookmarkList")!.Items.Cast<FrameBookmark>().SequenceEqual(marks) &&
                      File.Exists(cache) && File.ReadAllText(Path.Combine(current, "other.txt")) == "preserve",
                    "next window migrates the original bookmark cache and other files after a failed copy");

                void CancelPlayback()
                {
                    var restart = retry.RestartGameAsync();
                    ClickDialogButton(retry, "PART_CloseButton");
                    WaitForUi(restart);
                }

                var preferences = Path.Combine(current, "settings.json");
                retry.FindControl<CommandBarToggleButton>("EmbeddedOption")!.IsChecked = false;
                using (File.Open(preferences, FileMode.Open, FileAccess.Read, FileShare.None))
                    CancelPlayback();

                Check(File.ReadAllText(preferences) == settings && retry.CurrentGameProcessId == 0 &&
                      retry.FindControl<TextBlock>("StatusLabel")!.Text!.Contains("无法保存设置"),
                    "locked preferences preserve settings and still allow cancelling playback confirmation");
                CancelPlayback();
                using (var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(preferences)))
                    Check(!saved.RootElement.GetProperty("Embedded").GetBoolean(),
                        "changed preferences are retried once the file is unlocked");

                File.WriteAllText(preferences, settings);
                CancelPlayback();
                Check(File.ReadAllText(preferences) == settings,
                    "playback without local changes preserves preferences saved by another window");
                retry.Close();
                Dispatcher.UIThread.RunJobs();
            }

            var localApplicationData = Path.Combine(output, "profile");
            MainWindow CreateWindow() => new(localApplicationData, output);

            string BookmarkCache(Replay source) => Path.Combine(localApplicationData, "6kinokoTAS", "bookmarks",
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source.Bytes.Span)) + ".json");

            var window = CreateWindow();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var confirmation = window.ConfirmContentAsync("未保存的修改", "放弃未保存的输入草稿？原始录制不会被修改。", "放弃修改", "返回编辑");
            if (!WaitUntil(() => window.GetVisualDescendants().OfType<ContentDialog>()
                    .Any(d => d is { IsEffectivelyVisible: true, Bounds.Width: > 0, Bounds.Height: > 0 }),
                    refresh: window.UpdateLayout))
                throw new TimeoutException("Confirmation dialog was not laid out");

            using (var dialogImage = window.CaptureRenderedFrame() ?? throw new Exception("No dialog image"))
                dialogImage.Save(Path.Combine(output, "dialog.png"),
                    new Avalonia.Media.Imaging.PngBitmapEncoderOptions());

            Check(!(window.Content as Control)!.IsEnabled, "dialog blocks background controls");
            ClickDialogButton(window, "PART_PrimaryButton");
            WaitForUi(confirmation, 5_000);
            Check(confirmation.Result && window.Content is Control { IsEnabled: true },
                "dialog primary result restores background controls");
            var cancellation = window.ConfirmContentAsync("验证录制", "出现不同步时停止。", "开始回放", "取消");
            ClickDialogButton(window, "PART_CloseButton");
            WaitForUi(cancellation, 5_000);
            Check(!cancellation.Result, "dialog cancel returns false");
            WaitForUi(window.OpenPathAsync(replayPath));
            Dispatcher.UIThread.RunJobs();
            Check(window.Project?.Source.Count == 180, "UI loads source");
            var timeline = window.FindControl<TimelineControl>("Timeline")!;

            Point CellPoint(int frame, int action) => timeline.TranslatePoint(
                new Point(TimelineControl.FrameWidth + frame * TimelineControl.CellWidth + 5,
                    TimelineControl.HeaderHeight + action * TimelineControl.RowHeight + 5), window)!.Value;

            static void PressCtrl(MainWindow target, Key key, PhysicalKey physical)
            {
                target.KeyPress(key, RawInputModifiers.Control, physical, null);
                target.KeyRelease(key, RawInputModifiers.Control, physical, null);
            }

            var point = CellPoint(0, 4);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(window.Project!.IsEdited(0, 4) && !window.Project.Down(0, 4), "timeline click edits selected action");
            var paintStart = CellPoint(2, 5);
            var paintEnd = CellPoint(6, 5);

            void StartStroke()
            {
                window.MouseDown(paintStart, MouseButton.Left);
                window.MouseMove(paintEnd, RawInputModifiers.LeftMouseButton);
            }

            _ = window.FindControl<TextBox>("BookmarkName")!.Focus();
            StartStroke();
            window.MouseUp(paintEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(window.Project.Down(2, 5) && window.Project.Down(6, 5), "pointer drag paints every crossed frame");
            PressCtrl(window, Key.Z, PhysicalKey.Z);
            Check(!window.Project.Down(2, 5) && !window.Project.Down(6, 5) && window.Project.EditCount == 1,
                "timeline drag takes focus from the text field and Ctrl+Z reverses the whole stroke");
            StartStroke();
            PressCtrl(window, Key.Z, PhysicalKey.Z);
            window.MouseMove(point, RawInputModifiers.LeftMouseButton);
            window.MouseUp(point, MouseButton.Left);
            Check(window.Project.CanRedo && window.Project.EditCount == 1,
                "Ctrl+Z during a drag ends the stroke and ignores further movement before release");
            PressCtrl(window, Key.Y, PhysicalKey.Y);
            Check(window.Project.EditCount == 6 && window.Project.Down(2, 5) && window.Project.Down(6, 5),
                "Ctrl+Y restores only the stroke before the shortcut");
            window.Project.Undo();
            StartStroke();
            WaitForUi(window.PauseOnDeactivateAsync());
            window.MouseMove(point, RawInputModifiers.None);
            Check(window.Project.CanUndo && !window.Project.Down(1, 5) && window.Project.Down(6, 5),
                "losing activation finishes the stroke before a buttonless move");
            window.MouseUp(point, MouseButton.Left);
            window.Project.Undo();
            var uiSession = new FileGameSession(fakeExe, Path.Combine(output, "ui-session"), replayPath,
                Path.Combine(output, "initial"), new string('a', 64));
            var connect = window.AttachGameSessionAsync(uiSession);
            window.PauseOnDeactivateAsync().GetAwaiter().GetResult();
            Check(!Directory.GetFiles(uiSession.SessionDirectory, "command.txt", SearchOption.AllDirectories).Any(),
                "startup focus loss does not pause before first frame");
            WaitForUi(connect);
            var statePath = Directory.GetFiles(uiSession.SessionDirectory, "state.txt", SearchOption.AllDirectories)
                .Single();
            var inputPath = Path.Combine(Path.GetDirectoryName(statePath)!, "input.txt");
            string InputMask() => File.ReadAllText(inputPath).TrimEnd().Split(' ')[1];

            var previewPanel = window.FindControl<Border>("GamePanel")!;
            previewPanel.Focus();
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            window.RefreshGameView();
            var heldDirection = InputMask() != "0";
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Check(heldDirection && !previewPanel.IsFocused && InputMask() == "0",
                "Tab leaves the preview and releases held input before key-up");
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            if (OperatingSystem.IsWindows())
            {
                var heldState = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.None);
                var releaseState = Task.Run(() =>
                {
                    Thread.Sleep(10);
                    heldState.Dispose();
                });
                Check(uiSession.ReadState() is not null, "transient mailbox sharing conflict retries successfully");
                releaseState.GetAwaiter().GetResult();
                using (var blockedState = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var reported = false;
                    try
                    {
                        uiSession.ReadState();
                    }
                    catch (IOException)
                    {
                        reported = true;
                    }

                    Check(reported, "persistent mailbox access conflict remains visible after bounded retries");
                }

                previewPanel.Focus();
                window.RefreshGameView();
                var sequence = uiSession.ReadState()!.Sequence;
                Task<bool> blockedConfirmation;
                using (var heldInput = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    window.FindControl<TextBox>("BookmarkName")!.Focus();
                    WaitForUi(window.PauseOnDeactivateAsync());
                    window.RefreshGameView();
                    Check(uiSession.ReadState()!.Sequence > sequence &&
                          window.FindControl<TextBlock>("EngineLabel")!.Text!.Contains("已暂停") &&
                          window.FindControl<TextBlock>("GameStatus")!.Text!.Contains("发送输入失败"),
                        "blocked input release on focus loss still displays the acknowledged pause and input error");
                    sequence = uiSession.ReadState()!.Sequence;
                    blockedConfirmation = window.ConfirmContentAsync("验证录制", "确认回放", "开始", "取消");
                }

                ClickDialogButton(window, "PART_CloseButton");
                WaitForUi(blockedConfirmation);
                Check(!blockedConfirmation.Result && uiSession.ReadState()!.Sequence > sequence,
                    "blocked input release still pauses the session before a cancellable dialog");
            }

            WaitForPreview(window);
            Check(
                window.FindControl<Control>("PlayGameButton")!.IsVisible &&
                !window.FindControl<Control>("PauseGameButton")!.IsVisible,
                "paused session shows only playback command");
            WaitForUi(window.AddBookmarkAsync("测试重点"));
            Check(window.FindControl<ListBox>("BookmarkList")!.SelectedItem is FrameBookmark { Frame: 0 },
                "bookmark captures completed game frame");
            string pointerName = "pointer-" + Path.GetFileName(output),
                renamedName = "renamed-" + Path.GetFileName(output);
            var bookmarkList = window.FindControl<ListBox>("BookmarkList")!;
            window.AddBookmarkAt(12, renamedName);
            window.AddBookmarkAt(12, pointerName);
            var priorMarks = bookmarkList.Items.Cast<FrameBookmark>().ToArray();
            window.AddBookmarkAt(12, pointerName);
            Dispatcher.UIThread.RunJobs();
            Point BookmarkPoint() => bookmarkList.ContainerFromIndex(priorMarks.Length)!
                .TranslatePoint(new Point(8, 8), window)!.Value;
            var bookmarkPoint = BookmarkPoint();
            window.MouseDown(bookmarkPoint, MouseButton.Left);
            window.MouseUp(bookmarkPoint, MouseButton.Left);
            window.MouseDown(bookmarkPoint, MouseButton.Left);
            window.MouseUp(bookmarkPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(timeline.SelectedFrame == 12 && uiSession.ReadState()!.Completed == 1,
                "bookmark double click selects timeline without seeking engine");
            Dispatcher.UIThread.RunJobs();
            bookmarkPoint = BookmarkPoint();
            window.MouseDown(bookmarkPoint, MouseButton.Right);
            window.MouseUp(bookmarkPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Console.WriteLine(
                $"Bookmark context: selected={bookmarkList.SelectedItem}, open={bookmarkList.ContextMenu?.IsOpen}, point={bookmarkPoint}");
            Check(
                bookmarkList.SelectedIndex == priorMarks.Length &&
                bookmarkList.SelectedItem is FrameBookmark clicked && clicked.Name == pointerName &&
                bookmarkList.ContextMenu?.IsOpen == true, "bookmark right click targets clicked item");
            var renameMark = (FrameBookmark) bookmarkList.SelectedItem!;
            bookmarkList.ContextMenu!.Close();
            var renameTask = window.RenameBookmarkAsync(renameMark);
            if (!WaitUntil(() => renameTask.IsCompleted || window.GetVisualDescendants().OfType<ContentDialog>().Any()))
                throw new TimeoutException("Bookmark rename dialog did not open");

            var renameInput = (TextBox) window.GetVisualDescendants().OfType<ContentDialog>().Single().Content!;
            renameInput.Text = renamedName;
            ClickDialogButton(window, "PART_PrimaryButton");
            WaitForUi(renameTask);
            Check(
                bookmarkList.SelectedIndex == priorMarks.Length &&
                bookmarkList.SelectedItem is FrameBookmark { Frame: 12 } renamed &&
                renamed.Name == renamedName, "bookmark rename preserves frame and targets the clicked duplicate");
            _ = bookmarkList.ContainerFromIndex(priorMarks.Length)!.Focus();
            window.KeyPress(Key.Apps, RawInputModifiers.None, PhysicalKey.ContextMenu, null);
            window.KeyRelease(Key.Apps, RawInputModifiers.None, PhysicalKey.ContextMenu, null);
            Dispatcher.UIThread.RunJobs();
            if (bookmarkList.ContextMenu?.IsOpen != true)
                throw new Exception("keyboard bookmark menu did not open");

            var deleteMark = bookmarkList.ContextMenu!.ItemsSource!.Cast<MenuItem>()
                .Single(item => Equals(item.Header, "删除重点"));
            deleteMark.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            bookmarkList.ContextMenu.Close();
            Dispatcher.UIThread.RunJobs();
            Check(bookmarkList.Items.Cast<FrameBookmark>().SequenceEqual(priorMarks),
                "keyboard context deletion targets the renamed row and preserves earlier duplicates");
            using (var screenshot = window.CaptureRenderedFrame() ?? throw new Exception("No rendered UI"))
                screenshot.Save(Path.Combine(output, "editor.png"),
                    new Avalonia.Media.Imaging.PngBitmapEncoderOptions());

            var sourceCache = BookmarkCache(replay);
            var beforeLayout = File.ReadAllBytes(sourceCache);
            window.InsertEmptyFrames(0, 1);
            if (OperatingSystem.IsWindows())
            {
                var command = Directory.GetFiles(uiSession.SessionDirectory, "command.txt", SearchOption.AllDirectories)
                    .Single();
                using var locked = File.Open(command, FileMode.Open, FileAccess.Read, FileShare.Read);
                var processId = window.CurrentGameProcessId;
                try
                {
                    WaitForUi(window.StopGameSessionAsync());
                    throw new Exception("stop succeeded with a locked command mailbox");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Check(uiSession.IsRunning && window.CurrentGameProcessId == processId,
                        "failed stop keeps the running session attached for retry");
                }
            }

            WaitForUi(window.StopGameSessionAsync());
            Check(!uiSession.IsRunning && File.ReadAllBytes(sourceCache).SequenceEqual(beforeLayout) &&
                  !File.Exists(uiSession.PlaybackSource + ".bookmarks.json"),
                "stopping with a structural draft leaves source bookmarks untouched");
            window.Project.Undo();
            window.Project.Undo();
            Check(window.Project.EditCount == 0, "UI undo");
            string layoutMark = "layout-" + Path.GetFileName(output),
                insertedMark = "inserted-" + Path.GetFileName(output);
            window.AddBookmarkAt(5, layoutMark);
            window.AddBookmarkAt(5, layoutMark);
            window.InsertEmptyFrames(3, 2);
            var markList = window.FindControl<ListBox>("BookmarkList")!;
            int LayoutMarksAt(int frame) =>
                markList.Items.OfType<FrameBookmark>().Count(mark => mark.Name == layoutMark && mark.Frame == frame);

            Check(
                window.Project.FrameCount == 182 && LayoutMarksAt(7) == 2,
                "duplicate bookmarks follow insertion and timeline uses draft length");
            window.AddBookmarkAt(3, insertedMark);
            window.Project.Undo();
            Check(
                markList.Items.OfType<FrameBookmark>().All(mark => mark.Name != insertedMark) &&
                LayoutMarksAt(5) == 2,
                "undo insertion removes inserted-frame bookmarks and remaps survivors");
            window.Project.Redo();
            Check(markList.Items.OfType<FrameBookmark>().Any(mark => mark.Name == insertedMark && mark.Frame == 3),
                "redo insertion recovers newly added bookmark");
            window.Project.Undo();
            window.DeleteFrameRange(5, 5);
            Check(!window.Project.CanRedo &&
                  markList.Items.OfType<FrameBookmark>().All(mark => mark.Name != layoutMark && mark.Name != insertedMark),
                "deleting a frame drops the undone insertion and removes the deleted bookmarks");
            window.Project.Undo();
            Check(LayoutMarksAt(5) == 2 && window.HasUnsavedChanges,
                "undo deletion recovers both unsaved bookmarks at their original frame");
            window.GetVisualDescendants().OfType<Expander>().Single().IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using (var frameTools = window.CaptureRenderedFrame() ?? throw new Exception("No frame tools image"))
                frameTools.Save(Path.Combine(output, "frame-tools.png"),
                    new Avalonia.Media.Imaging.PngBitmapEncoderOptions());

            var editingSession = new FileGameSession(fakeExe, Path.Combine(output, "ui-edit-session"), replayPath,
                Path.Combine(output, "initial"), new string('a', 64));
            var openedProject = window.Project;
            void ReplaceOnStartup(SessionState state) =>
                File.WriteAllBytes(editingSession.PlaybackSource!, Fixture(180, new uint[180]));

            editingSession.Progress += ReplaceOnStartup;
            try
            {
                WaitForUi(window.AttachGameSessionAsync(editingSession));
                throw new Exception("replacement attached after its playback source changed");
            }
            catch (InvalidDataException)
            {
                window.RefreshGameView();
                Check(!editingSession.IsRunning && ReferenceEquals(window.Project, openedProject) &&
                      window.Project!.CanRedo, "changed playback cannot replace the project or its redo history");
            }

            editingSession.Progress -= ReplaceOnStartup;
            File.Copy(replayPath, editingSession.PlaybackSource!, true);
            WaitForUi(window.AttachGameSessionAsync(editingSession));
            window.RefreshGameView();
            window.InsertEmptyFrames(3, 1);
            var blocked = false;
            try
            {
                window.ReplayAllAsync().GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                blocked = true;
            }

            Check(blocked && editingSession.ReadState()!.Completed == 1,
                "unapplied layout cannot play the old source under shifted frame numbers");
            window.Project!.Undo();
            window.FindControl<ComboBox>("SpeedPicker")!.SelectedIndex = 2;
            Check(WaitUntil(() => editingSession.PlaybackSpeed == 0.75),
                "0.75x picker forwards correct speed to engine");
            window.FindControl<ComboBox>("SpeedPicker")!.SelectedIndex = 5;
            Check(WaitUntil(() => editingSession.PlaybackSpeed == 4), "speed picker controls connected engine");
            window.Project.SetRange(0, 0, 4, false);
            timeline.SelectedFrame = 7;
            window.RefreshGameView();
            Check(window.FindControl<Control>("ApplyEditsButton")!.IsEnabled,
                "apply command enabled for pending inputs");
            Check(
                window.FindControl<CommandBar>("TimelineCommands")!.PrimaryCommands.Contains(
                    window.FindControl<CommandBarButton>("ApplyEditsButton")!),
                "apply command is directly on timeline toolbar");
            Check(
                window.Title!.Contains(" *") &&
                window.FindControl<TextBlock>("EditWorkflowLabel")!.Text!.Contains("待应用"),
                "pending timeline edits show unsaved star and explicit workflow state");
            Check(window.FindControl<CommandBarButton>("SaveRecordingButton")!.Label == "应用并保存录制",
                "save clearly includes applying pending edits");
            var portableDraftPath = Path.Combine(output, "ui-portable.ktas");
            window.AddBookmarkAt(window.Project.FrameCount - 1, "草稿尾帧");
            try
            {
                window.AddBookmarkAt(window.Project.FrameCount, "越界重点");
                throw new Exception("connected editor accepted a bookmark past the last frame");
            }
            catch (ArgumentOutOfRangeException)
            {
                Check(markList.SelectedItem is FrameBookmark { Name: "草稿尾帧" },
                    "an out-of-range bookmark leaves the last valid bookmark selected");
            }

            WaitForUi(window.SaveDraftToAsync(portableDraftPath));
            Check(
                window.HasUnsavedChanges && window.Title!.Contains(" *") &&
                !File.Exists(portableDraftPath + ".bookmarks.json"),
                "self-contained draft export does not clear krec unsaved state or create sidecar");
            var isolatedFolder = Path.Combine(output, "ui-isolated");
            Directory.CreateDirectory(isolatedFolder);
            var isolatedDraft = Path.Combine(isolatedFolder, "portable.ktas");
            File.Copy(portableDraftPath, isolatedDraft);
            var portableWindow = CreateWindow();
            portableWindow.Show();
            WaitForUi(portableWindow.OpenPathAsync(isolatedDraft));
            var movedDraft = Path.Combine(isolatedFolder, "moved.ktas");
            File.Move(isolatedDraft, movedDraft);
            File.Copy(path, isolatedDraft);
            var resavePortable = portableWindow.SaveDraftToAsync(Path.Combine(isolatedFolder, "exported.ktas"));
            Check(resavePortable.IsCompletedSuccessfully,
                "opening and resaving moved draft needs no initial-folder picker");
            Check(
                TasProject.Load(Path.Combine(isolatedFolder, "exported.ktas")).EmbeddedRecording!.Initial.ContainsKey(
                    "marisaA.dat"), "draft keeps its original initial save when the path is replaced");
            portableWindow.Hide();
            WaitForUi(editingSession.SeekAsync(12));
            window.RefreshGameView();
            WaitForUi(editingSession.StopAsync());
            var stoppedBridge = Path.Combine(Path.GetDirectoryName(editingSession.BranchPath)!, "bridge");
            File.WriteAllText(Path.Combine(stoppedBridge, "error.txt"), "previous playback failed");
            WaitForUi(window.AddBookmarkAsync("退出后重点"));
            Check(markList.SelectedItem is FrameBookmark { Frame: 7, Name: "退出后重点" },
                "a stopped playback marks the selected frame without pausing the exited process");
            var pendingApply = window.Project;
            window.FindControl<Control>("ApplyEditsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "下一帧")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(timeline.SelectedFrame == 7, "a blocked seek cannot move the selection during apply");
            Check(WaitUntil(() => !ReferenceEquals(window.Project, pendingApply), 20_000) &&
                  window.Project.EditCount == 0 && window.Project.Source.Held(0, 4) == 0,
                "UI adopts verified edited recording");
            Check(window.Project.InvalidFrom is null && !window.Project.IsEdited(0, 4),
                "successful apply clears yellow pending cell marker");
            Check(timeline is { Playhead: 7, SelectedFrame: 7 },
                "apply returns verified game to selected frame");
            Check(window.HasUnsavedChanges, "applied recording still requires saving to disk");
            var recoveryPath = editingSession.PlaybackSource!;
            var retainedPath = recoveryPath + ".original";
            var appliedProcess = window.CurrentGameProcessId;
            try
            {
                WaitForUi(window.SaveRecordingToAsync(recoveryPath));
                throw new Exception("save overwrote a pending recovery");
            }
            catch (IOException)
            {
                Check(window.HasUnsavedChanges && File.ReadAllBytes(recoveryPath).SequenceEqual(data),
                    "save refuses to overwrite an earlier session's recovery recording");
            }

            File.Move(recoveryPath, retainedPath);
            try
            {
                WaitForUi(window.RestoreOverwriteAsync());
                throw new Exception("missing recovery source was accepted");
            }
            catch (FileNotFoundException)
            {
                window.RefreshGameView();
                Check(window.FindControl<Control>("RestoreOverwriteButton")!.IsEnabled &&
                      !window.FindControl<Control>("CancelOperationButton")!.IsEnabled,
                    "missing recovery source leaves retry available without a stale cancellation");
            }

            File.WriteAllBytes(recoveryPath, Fixture(20));
            try
            {
                WaitForUi(window.RestoreOverwriteAsync());
                throw new Exception("unrelated recovery source was accepted");
            }
            catch (InvalidDataException)
            {
                Check(window.CurrentGameProcessId == appliedProcess && window.Project.Source.Held(0, 4) == 0,
                    "replaced recovery source cannot displace the active verified recording");
            }

            File.Move(retainedPath, recoveryPath, true);
            WaitForUi(window.RestoreOverwriteAsync());
            Check(window.Project.Source.Held(0, 4) == 1 && window.Project.EditCount == 1 && timeline.Playhead == 12,
                "restore recovers the original, draft and last playhead despite a stale playback error");
            window.Project.Undo();
            window.Project.SetRange(1, 1, 4, false);
            timeline.SelectedFrame = 1;
            window.RefreshGameView();
            Check(!window.FindControl<Control>("RestartGameButton")!.IsEnabled,
                "game restart no longer doubles as timeline apply");
            var autoSavePath = Path.Combine(output, "auto-applied-save.krec");
            WaitForUi(window.SaveRecordingToAsync(autoSavePath));
            Check(
                window.Project.Source.Held(1, 4) == 0 && window.Project.InvalidFrom is null &&
                !window.Project.IsEdited(1, 4), "saving automatically applies and clears pending timeline edits");
            Check(
                RecordingPackage.Load(autoSavePath).Replay.Held(1, 4) == 0 && !window.HasUnsavedChanges &&
                !window.Title!.Contains(" *"), "save writes applied krec and clears unsaved title star");
            Check(File.ReadAllBytes(replayPath).SequenceEqual(data), "save-as retains original recording bytes");
            using (var editWorkflowImage =
                   window.CaptureRenderedFrame() ?? throw new Exception("No edit workflow image"))
                editWorkflowImage.Save(Path.Combine(output, "timeline-edit-workflow.png"),
                    new Avalonia.Media.Imaging.PngBitmapEncoderOptions());

            var beforeCover = window.Project.Source.Bytes.ToArray();
            var beforeCoverCache = BookmarkCache(window.Project.Source);
            var beforeCoverBookmarks = File.ReadAllBytes(beforeCoverCache);
            window.Project.SetRange(0, 0, 4, false);
            window.FindControl<TextBox>("BookmarkName")!.Focus();
            PressCtrl(window, Key.Z, PhysicalKey.Z);
            Check(window.Project.CanUndo, "text field undo stays local to the text field");
            previewPanel.Focus();
            PressCtrl(window, Key.Z, PhysicalKey.Z);
            Check(!window.HasUnsavedChanges && !window.Title!.Contains(" *") && window.Project.CanRedo,
                "Ctrl+Z in preview clears the title star when undo returns to the saved input");
            var coveredFrame = timeline.Playhead;
            var coveredMarks = markList.Items.OfType<FrameBookmark>().ToArray();
            WaitForUi(window.ToggleRecordingAsync());
            Check(markList.Items.OfType<FrameBookmark>().SequenceEqual(coveredMarks.Where(m => m.Frame <= coveredFrame)),
                "takeover removes only the bookmarks in the overwritten tail");
            Check(window.Project is null && !window.FindControl<Control>("RedoButton")!.IsEnabled &&
                  !window.FindControl<Control>("SaveButton")!.IsEnabled,
                "takeover keeps the old draft and redo history out of live commands");
            Check(previewPanel.IsFocused, "record takeover focuses embedded game preview");
            Check(
                !window.FindControl<Control>("PlayGameButton")!.IsVisible &&
                window.FindControl<Control>("PauseGameButton")!.IsVisible,
                "recording session shows only pause command");
            var savePath = Path.Combine(output, "ui-current-save.krec");
            WaitForUi(window.SaveRecordingToAsync(savePath));
            Check(window.RecordingSavePath == Path.GetFullPath(savePath) &&
                  window.FindControl<Control>("OpenSavedButton")!.IsEnabled, "save destination retained");
            Check(RecordingPackage.Load(savePath).Replay.Count > 0, "live save produces complete package");
            WaitForUi(window.SaveRecordingAsync());
            Check(window.RecordingSavePath == Path.GetFullPath(savePath),
                "subsequent save reuses destination without picker");
            var beforeVideoProcess = window.CurrentGameProcessId;
            var beforeVideoBytes = File.ReadAllBytes(savePath);
            var videoBar = window.FindControl<Control>("VideoExportBar")!;
            var videoStatus = window.FindControl<TextBlock>("VideoProgressLabel")!;
            var video = window.ExportVideoToAsync(Path.Combine(output, "ui-video.mp4"), 0, 0, fakeExe, fakeExe);
            Check(videoBar.IsVisible && videoStatus.Text!.Contains(Path.GetFileName(savePath)),
                "background video export identifies the saved recording before the first frame");
            WaitForUi(video);
            Dispatcher.UIThread.RunJobs();
            Check(
                beforeVideoProcess > 0 && window.CurrentGameProcessId == beforeVideoProcess &&
                File.ReadAllBytes(savePath).SequenceEqual(beforeVideoBytes) && !window.IsVideoExporting &&
                videoStatus.Text!.Contains("ui-video.mp4"),
                "UI video export preserves current game and saved recording");
            Check(!window.HasUnsavedChanges, "successful save marks current live prefix clean");
            window.AddBookmarkAt(0, "未保存重点");
            Check(window.HasUnsavedChanges && File.ReadAllBytes(beforeCoverCache).SequenceEqual(beforeCoverBookmarks),
                "live bookmark changes require saving and leave the previous source cache intact");
            Check(window.Title!.Contains(" *"), "bookmark edits immediately show unsaved star in current krec title");
            var newCancelled = window.NewRecordingAsync();
            Check(WaitUntil(() => window.GetVisualDescendants().OfType<Button>()
                    .Any(b => b is { Name: "PART_SecondaryButton", IsVisible: true })),
                "new recording uses three-choice save dialog");
            ClickDialogButton(window, "PART_CloseButton");
            WaitForUi(newCancelled, 5_000);
            Check(window.HasUnsavedChanges && videoBar.IsVisible,
                "cancel new recording preserves the unsaved document and its export result");
            window.Close();
            ClickDialogButton(window, "PART_CloseButton");
            Check(WaitUntil(() => window.Content is Control { IsEnabled: true }) &&
                  window is { IsVisible: true, HasUnsavedChanges: true },
                "cancel exit keeps window and unsaved contents");
            var replacement = new FileGameSession(fakeExe, Path.Combine(output, "ui-bad-replacement"), null,
                Path.Combine(output, "initial"), new string('a', 64));
            void ExitOnFirstFrame(SessionState state)
            {
                if (state.Phase != "live-paused")
                    return;

                var bridge = Path.Combine(Path.GetDirectoryName(replacement.BranchPath)!, "bridge");
                File.WriteAllText(Path.Combine(bridge, "command.txt"), "999 stop 0\n");
                if (!SpinWait.SpinUntil(() => !replacement.IsRunning, 5_000))
                    throw new TimeoutException("replacement did not exit");
            }

            replacement.Progress += ExitOnFirstFrame;
            try
            {
                WaitForUi(window.AttachGameSessionAsync(replacement));
                throw new Exception("replacement attached after exiting during startup");
            }
            catch (IOException)
            {
                Check(replacement.ReadState()?.Phase == "live-paused" && window.RecordingSavePath == savePath,
                    "stale startup acknowledgement cannot replace the previous recording");
            }

            replacement.Progress -= ExitOnFirstFrame;
            File.WriteAllText(Path.Combine(replacement.SessionDirectory, "initial", "marisaA.dat"), "changed");
            try
            {
                WaitForUi(window.AttachGameSessionAsync(replacement));
                throw new Exception("replacement accepted a changed initial save");
            }
            catch (InvalidDataException)
            {
                window.RefreshGameView();
                Check(window.FindControl<Control>("RestartGameButton")!.IsEnabled &&
                      window.FindControl<Control>("RestoreOverwriteButton")!.IsEnabled &&
                      window.RecordingSavePath == savePath &&
                      window.FindControl<TextBlock>("SavedPathLabel")!.Text!.Contains(savePath),
                    "failed replacement leaves the stopped session and its recovery history available");
            }

            WaitForUi(window.RestoreOverwriteAsync());
            Check(window.Project is { CanRedo: true } recovered &&
                  recovered.Source.Bytes.Span.SequenceEqual(beforeCover) && timeline.Playhead == coveredFrame &&
                  markList.Items.OfType<FrameBookmark>().SequenceEqual(coveredMarks),
                "takeover undo restores the source, redo history, original playhead and all bookmarks");
            // Shortcuts are routed through the preview, while text undo remains local.
            previewPanel.Focus();
            var nextFrame = timeline.Playhead + 1;
            window.KeyPress(Key.F10, RawInputModifiers.None, PhysicalKey.F10, null);
            var playButton = window.FindControl<Control>("PlayGameButton")!;
            Check(WaitUntil(() => timeline.Playhead >= nextFrame && playButton.IsEnabled,
                      refresh: window.RefreshGameView) && timeline.Playhead == nextFrame,
                "F10 steps once with preview focus");
            window.KeyRelease(Key.F10, RawInputModifiers.None, PhysicalKey.F10, null);
            WaitForUi(window.StopGameSessionAsync());
            var lastFrame = window.Project!.FrameCount - 1;
            window.InsertEmptyFrames(lastFrame + 1, 2);
            var jumpFrame = window.FindControl<NumericUpDown>("JumpFrame")!;
            var rangeStart = window.FindControl<NumericUpDown>("RangeStart")!;
            var rangeEnd = window.FindControl<NumericUpDown>("RangeEnd")!;
            rangeStart.Value = lastFrame - 1;
            window.Project.Undo();
            Check(timeline.SelectedFrame == lastFrame && jumpFrame.Value == lastFrame &&
                  rangeStart.Value == lastFrame - 1 && rangeEnd.Value == lastFrame,
                "undoing an append clips only the positions past the last frame");
            window.Project.SetRange(0, 0, 4, false);
            var fresh = new FileGameSession(fakeExe, Path.Combine(output, "fresh-after-edits"), null,
                Path.Combine(output, "initial"), new string('a', 64), true);
            WaitForUi(window.AttachGameSessionAsync(fresh));
            window.RefreshGameView();
            Check(window.Project is null && !videoBar.IsVisible && timeline.SelectedFrame == 0 &&
                  jumpFrame.Value == 0 && rangeStart.Value == 0 && rangeEnd.Value == 0 &&
                  window.FindControl<TextBlock>("ValidationLabel")!.Text!.Contains("只读"),
                "new recording clears the previous draft, edit range, prompt and video result");
            WaitForUi(window.SaveRecordingToAsync(Path.Combine(output, "fresh.krec")));
            var engineError = Path.Combine(Path.GetDirectoryName(fresh.BranchPath)!, "bridge", "error.txt");
            File.WriteAllText(engineError, "synthetic recording error");
            window.RefreshGameView();
            Check(window.HasUnsavedChanges && window.Title!.Contains(" *") &&
                  window.FindControl<TextBlock>("GameStatus")!.Text == "synthetic recording error",
                "live engine failure keeps the unsaved warning and reports the error without breaking refresh");
            File.Move(engineError, engineError + ".retained");
            var staleState = Path.Combine(Path.GetDirectoryName(engineError)!, "state.txt");
            var savedState = File.ReadAllText(staleState);
            var stepActions = new bool[Replay.ActionCount];
            stepActions[4] = true;
            void ReleaseOnPause(SessionState state)
            {
                if (state.Completed != 1)
                    return;

                fresh.Input(0);
                fresh.RefreshInput(1u << 4);
            }

            fresh.Progress += ReleaseOnPause;
            WaitForUi(fresh.StepAsync(stepActions, CancellationToken.None));
            fresh.Progress -= ReleaseOnPause;
            WaitForUi(fresh.StopAsync());
            Check(Replay.Load(fresh.BranchPath).Held(1, 4) == 0,
                "explicit input release overrides the pending step and survives the next refresh");
            File.WriteAllText(staleState, savedState);
            Check(window.HasUnsavedChanges, "finished branch can contain more frames than the last progress report");
            var freshManifest = Path.Combine(fresh.SessionDirectory, "session.json");
            File.Move(freshManifest, freshManifest + ".retained");
            var freshInitial = Path.Combine(fresh.SessionDirectory, "initial", "marisaA.dat");
            var previousPackage = File.ReadAllBytes(window.RecordingSavePath!);
            File.WriteAllText(freshInitial, "changed");
            try
            {
                WaitForUi(window.SaveRecordingAsync());
                throw new Exception("save accepted a changed initial file after the manifest moved");
            }
            catch (InvalidDataException)
            {
                Check(window.HasUnsavedChanges && File.ReadAllBytes(window.RecordingSavePath!).SequenceEqual(previousPackage),
                    "the session snapshot protects the saved package even without its disk manifest");
            }

            File.WriteAllText(freshInitial, "original");
            WaitForUi(window.SaveRecordingAsync());
            Check(!window.HasUnsavedChanges && Replay.Load(window.RecordingSavePath!).Count == 2,
                "saving after exit uses the finished branch even with stale progress");
            var savedTime = File.GetLastWriteTimeUtc(fresh.BranchPath);
            var finishedBytes = File.ReadAllBytes(fresh.BranchPath);
            File.WriteAllBytes(fresh.BranchPath, Fixture(2, [1, 0]));
            File.SetLastWriteTimeUtc(fresh.BranchPath, savedTime);
            window.Close();
            ClickDialogButton(window, "PART_CloseButton");
            Check(WaitUntil(() => window.Content is Control { IsEnabled: true }) && window.IsVisible &&
                  window.HasUnsavedChanges && Replay.Load(window.RecordingSavePath!).Bytes.Span.SequenceEqual(finishedBytes),
                "close detects a same-size branch replacement with its original timestamp");
            WaitForUi(window.StopGameSessionAsync());
            WaitForUi(window.AttachGameSessionAsync(fresh));
            var lateSave = Path.Combine(output, "before-final-step.krec");
            WaitForUi(window.SaveRecordingToAsync(lateSave));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(fresh.BranchPath)!, "bridge", "final-step.txt"), "1");
            WaitForUi(window.OpenPathAsync(emptyPath));
            Check(!fresh.IsRunning && window.HasUnsavedChanges && window.RecordingSavePath == lateSave &&
                  Replay.Load(lateSave).Count == 1 && Replay.Load(fresh.BranchPath).Count == 2,
                "a final external step after confirmation blocks switching away from the saved prefix");
            window.Close();
            ClickDialogButton(window, "PART_PrimaryButton");
            Check(WaitUntil(() => !window.IsVisible) && Replay.Load(lateSave).Count == 2,
                "saving again on close includes the late frame from the finished recording");
            window = CreateWindow();
            window.Show();
            var externalSession = new FileGameSession(fakeExe, Path.Combine(output, "external-session"), null,
                Path.Combine(output, "initial"), new string('a', 64), true);
            WaitForUi(window.AttachGameSessionAsync(externalSession));
            WaitForUi(externalSession.ResumeAsync(1, CancellationToken.None));
            var before = externalSession.ReadState()!.Sequence;
            window.PauseOnDeactivateAsync().GetAwaiter().GetResult();
            Check(externalSession.ReadState()!.Sequence == before,
                "external window focus transfer does not pause recording");
            Check(File.Exists(Path.Combine(externalSession.SessionDirectory, "external-window.txt")),
                "external mode launch argument reaches child");
            ClickPlaybackThroughRefresh(window, "PauseGameButton");
            Check(WaitUntil(() => externalSession.ReadState()?.Phase == "live-paused"),
                "pause click survives refresh while live recording runs");
            window.RefreshGameView();
            ClickPlaybackThroughRefresh(window, "PlayGameButton");
            Check(WaitUntil(() => externalSession.ReadState()?.Phase == "live"),
                "play click survives refresh and resumes live recording");
            WaitForUi(window.AddBookmarkAsync("重新挑战"));
            window.RefreshGameView();
            // Resume now also awaits the focus bridge; live phase alone does not mean
            // the asynchronous click handler has released its command guard.
            var resume = window.FindControl<Control>("PlayGameButton")!;
            Check(WaitUntil(() => resume.IsEnabled, refresh: window.RefreshGameView),
                "bookmark pause enables live resume");
            ClickPlaybackThroughRefresh(window, "PlayGameButton");
            Check(WaitUntil(() => externalSession.ReadState()?.Phase == "live"),
                "recording resumes after bookmark without changing recording mode");
            WaitForUi(externalSession.PauseAsync(CancellationToken.None));
            var marked = (FrameBookmark) window.FindControl<ListBox>("BookmarkList")!.SelectedItem!;
            WaitForUi(externalSession.StepAsync(new bool[Replay.ActionCount], CancellationToken.None));
            WaitForUi(window.ReturnSelectedBookmarkAsync());
            Check(window.FindControl<NumericUpDown>("JumpFrame")!.Value == marked.Frame,
                "live bookmark return saves then reopens at selected frame");
            Check(Replay.Load(externalSession.LastRecoveryPath!).Count > marked.Frame + 1,
                "return preserves input after bookmarked frame in original branch");
            window.RefreshGameView();
            Check(window.FindControl<TimelineControl>("Timeline")!.Playhead == marked.Frame,
                "playhead follows seek independently of selection");
            WaitForUi(externalSession.TakeoverAsync());
            WaitForUi(externalSession.StepAsync(new bool[Replay.ActionCount], CancellationToken.None));
            window.RefreshGameView();
            Check(window.FindControl<TimelineControl>("Timeline")!.FrameCount == marked.Frame + 2,
                "live timeline replaces old tail with new completed frames");
            WaitForUi(window.ReplayAllAsync());
            Check(!externalSession.IsLive, "replay all seals recording and starts playback without manual reopen");
            WaitForUi(window.StopGameSessionAsync());
            var closingWindow = CreateWindow();
            closingWindow.Show();
            var savedPackage = RecordingPackage.Load(savePath);
            var staleCache = BookmarkCache(savedPackage.Replay);
            Directory.CreateDirectory(Path.GetDirectoryName(staleCache)!);
            File.WriteAllText(staleCache, "[]");
            WaitForUi(closingWindow.OpenPathAsync(savePath));
            Check(
                closingWindow.FindControl<ListBox>("BookmarkList")!.Items.Cast<FrameBookmark>()
                    .SequenceEqual(savedPackage.Bookmarks), "packaged bookmarks override stale empty local cache");
            Check(!closingWindow.HasUnsavedChanges, "opening saved package starts clean");
            File.Move(savePath, Path.Combine(output, "before-close-save.krec"));
            File.Move(staleCache, staleCache + ".previous");
            Directory.CreateDirectory(staleCache);
            closingWindow.AddBookmarkAt(0, "退出前保存");
            Check(closingWindow.HasUnsavedChanges && closingWindow.Title!.Contains(" *") &&
                  closingWindow.FindControl<TextBlock>("StatusLabel")!.Text!.Contains("缓存"),
                "a blocked bookmark cache leaves the edit visible and available for saving");
            closingWindow.Close();
            ClickDialogButton(closingWindow, "PART_PrimaryButton");
            if (!WaitUntil(() => !closingWindow.IsVisible))
                throw new TimeoutException("Save on exit did not close the editor");

            Directory.Move(staleCache, staleCache + ".blocked");
            File.Move(staleCache + ".previous", staleCache);
            var closedPackage = RecordingPackage.Load(savePath);
            Check(closedPackage.Bookmarks.Any(m => m.Name == "退出前保存") &&
                  closedPackage.Initial["marisaA.dat"].SequenceEqual(savedPackage.Initial["marisaA.dat"]),
                "save on exit retains the opened initial state and new bookmarks after the file moves");
            var cleanWindow = CreateWindow();
            cleanWindow.Show();
            WaitForUi(cleanWindow.OpenPathAsync(savePath));
            var existingMark = cleanWindow.FindControl<ListBox>("BookmarkList")!.Items.OfType<FrameBookmark>().First();
            var unchanged = cleanWindow.RenameBookmarkAsync(existingMark);
            ClickDialogButton(cleanWindow, "PART_PrimaryButton");
            WaitForUi(unchanged);
            Check(!cleanWindow.HasUnsavedChanges && File.ReadAllText(staleCache) == "[]",
                "confirming the same bookmark name leaves the document clean and cache untouched");
            cleanWindow.AddBookmarkAt(0, "预览焦点保存");
            cleanWindow.FindControl<Border>("GamePanel")!.Focus();
            PressCtrl(cleanWindow, Key.S, PhysicalKey.S);
            Check(!cleanWindow.HasUnsavedChanges &&
                  RecordingPackage.Load(savePath).Bookmarks.Any(mark => mark.Name == "预览焦点保存"),
                "Ctrl+S from the preview saves the current recording");
            var switching = new FileGameSession(fakeExe, Path.Combine(output, "ui-switch"), savePath,
                Path.Combine(output, "initial"), savedPackage.Replay.Identity);
            WaitForUi(cleanWindow.AttachGameSessionAsync(switching));
            WaitForPreview(cleanWindow);
            WaitForUi(switching.StopAsync());
            var oldBridge = Path.Combine(Path.GetDirectoryName(switching.BranchPath)!, "bridge");
            File.WriteAllText(Path.Combine(oldBridge, "error.txt"), "old process error");
            WaitForUi(cleanWindow.RestartGameAsync());
            cleanWindow.CancelCurrentOperation();
            WaitForPreview(cleanWindow);
            Check(switching.IsRunning && !cleanWindow.FindControl<Control>("CancelOperationButton")!.IsEnabled,
                "restart leaves errors in the old run and clears its cancellation state");
            var previousProject = cleanWindow.Project;
            var badSidecar = Path.Combine(output, "bad-sidecar.krec");
            File.WriteAllBytes(badSidecar, Fixture(1));
            string[] invalidMarks = ["null", """{"Name":"missing"}""", """{"Frame":1,"Frame":0,"Name":"duplicate"}"""];
            foreach (var invalidMark in invalidMarks)
            {
                File.WriteAllText(badSidecar + ".bookmarks.json", $"[{invalidMark}]");
                WaitForUi(cleanWindow.OpenPathAsync(badSidecar));
                Check(previousProject is not null && ReferenceEquals(cleanWindow.Project, previousProject) &&
                      cleanWindow.RecordingSavePath == savePath && switching.IsRunning &&
                      cleanWindow.FindControl<Image>("GameImage")!.Source is not null,
                    $"invalid bookmark {invalidMark} leaves playback, project and save destination intact");
            }

            var switchingTimeline = cleanWindow.FindControl<TimelineControl>("Timeline")!;
            var header = switchingTimeline.TranslatePoint(
                new Point(TimelineControl.FrameWidth + 5, 5), cleanWindow)!.Value;
            cleanWindow.MouseDown(header, MouseButton.Right);
            cleanWindow.MouseUp(header, MouseButton.Right);
            if (switchingTimeline.ContextMenu is not { IsOpen: true } frameMenu)
                throw new Exception("timeline bookmark menu did not open");

            File.Move(staleCache, staleCache + ".before-switch");
            Directory.CreateDirectory(staleCache);
            WaitForUi(cleanWindow.OpenPathAsync(packed));
            Directory.Move(staleCache, staleCache + ".switch-blocked");
            File.Move(staleCache + ".before-switch", staleCache);
            Check(!switching.IsRunning && cleanWindow.RecordingSavePath == packed &&
                  cleanWindow.FindControl<Image>("GameImage")!.Source is null &&
                  switchingTimeline.Playhead == -1 && !frameMenu.IsOpen && switchingTimeline.ContextMenu is null,
                "opening another document clears the previous preview, playhead and frame menu");
            Check(cleanWindow.FindControl<TextBlock>("StatusLabel")!.Text!.Contains("缓存") &&
                  RecordingLibrary.LoadRequiredBookmarks(switching.CurrentRecordingPath + ".bookmarks.json",
                      savedPackage.Replay.Count).SequenceEqual(RecordingPackage.Load(savePath).Bookmarks),
                "a blocked cache reports the warning and preserves the completed session's bookmark sidecar");
            WaitForUi(cleanWindow.OpenPathAsync(emptyPath));
            Check(!cleanWindow.HasUnsavedChanges && cleanWindow.RecordingSavePath is null &&
                  !cleanWindow.FindControl<Control>("OpenSavedButton")!.IsEnabled &&
                  string.IsNullOrEmpty(cleanWindow.FindControl<TextBlock>("FrameDetails")!.Text) &&
                  cleanWindow.FindControl<TextBlock>("EditWorkflowLabel")!.Text!.Contains("录制未保存"),
                "clean empty draft clears stale frame details without claiming a saved krec");
            var hold = cleanWindow.FindControl<Control>("HoldButton")!;
            var release = cleanWindow.FindControl<Control>("ReleaseButton")!;
            cleanWindow.InsertEmptyFrames(0, 1);
            Check(!cleanWindow.FindControl<Control>("ApplyEditsButton")!.IsEnabled &&
                  !cleanWindow.FindControl<Control>("SaveRecordingButton")!.IsEnabled &&
                  cleanWindow.FindControl<Control>("SaveButton")!.IsEnabled && hold.IsEnabled && release.IsEnabled,
                "frames added to an empty source can be edited and exported as a draft only");
            cleanWindow.AddBookmarkAt(0, "临时帧");
            cleanWindow.Project!.Undo();
            Check(!hold.IsEnabled && !release.IsEnabled, "undoing the first insertion disables range editing");
            Check(!cleanWindow.HasUnsavedChanges && cleanWindow.Project.CanRedo &&
                  cleanWindow.FindControl<ListBox>("BookmarkList")!.ItemCount == 0,
                "undoing an insertion with a temporary bookmark returns the draft to its clean state");
            cleanWindow.Close();
            cleanWindow.InsertEmptyFrames(0, 1);
            Dispatcher.UIThread.RunJobs();
            Check(!cleanWindow.IsVisible && !cleanWindow.HasUnsavedChanges,
                "deferred clean close blocks late edits after the save decision");
            var discardWindow = CreateWindow();
            discardWindow.Show();
            WaitForUi(discardWindow.OpenPathAsync(savePath));
            var packageBeforeDiscard = File.ReadAllBytes(savePath);
            discardWindow.AddBookmarkAt(0, "放弃退出");
            discardWindow.Close();
            ClickDialogButton(discardWindow, "PART_SecondaryButton");
            Check(WaitUntil(() => !discardWindow.IsVisible) &&
                  File.ReadAllBytes(savePath).SequenceEqual(packageBeforeDiscard),
                "discard on exit leaves saved package untouched");
            var shortcutWindow = CreateWindow();
            shortcutWindow.Show();
            var shortcutSession = new FileGameSession(fakeExe, Path.Combine(output, "shortcut-session"), replayPath,
                Path.Combine(output, "initial"), new string('a', 64), true);
            WaitForUi(shortcutWindow.AttachGameSessionAsync(shortcutSession));
            var shortcutBridge = Directory
                .GetFiles(shortcutSession.SessionDirectory, "state.txt", SearchOption.AllDirectories).Single();
            shortcutBridge = Path.GetDirectoryName(shortcutBridge)!;
            File.WriteAllText(Path.Combine(shortcutBridge, "shortcut-1.txt"), "KTASKEY1 1 toggle-recording\n");
            var secondRequest = Path.Combine(shortcutBridge, "shortcut-2.txt");
            File.WriteAllText(secondRequest, "KTASKEY1 20 toggle-recording\n");
            WaitForUi(shortcutWindow.ProcessGameRequestsAsync());
            Check(shortcutSession.IsLive && shortcutSession.ReadState()?.Phase == "live",
                "game F8 takes over and resumes recording even when a later request is invalid");
            Check(!File.Exists(Path.Combine(shortcutBridge, "shortcut-1.txt")), "game shortcut is consumed once");
            var noRepeat = shortcutWindow.ProcessGameRequestsAsync();
            noRepeat.GetAwaiter().GetResult();
            Check(shortcutSession.IsLive && File.Exists(secondRequest),
                "polling again neither repeats takeover nor discards the invalid request");
            File.WriteAllText(secondRequest, "KTASKEY1 2 toggle-recording\n");
            WaitForUi(shortcutWindow.ProcessGameRequestsAsync());
            Check(
                !shortcutSession.IsLive && shortcutSession.ReadState()?.Phase == "paused" &&
                shortcutSession.LastRecoveryPath is not null,
                "game F8 seals recording and returns to playback with recovery retained");
            Check(File.ReadAllBytes(replayPath).SequenceEqual(data),
                "game shortcut takeover leaves original recording unchanged");
            shortcutWindow.AddBookmarkAt(0, "retry");
            WaitForUi(shortcutWindow.SaveRecordingToAsync(Path.Combine(output, "shortcut.krec")));
            var shortcutSidecar = shortcutSession.CurrentRecordingPath + ".bookmarks.json";
            Directory.CreateDirectory(shortcutSidecar);
            shortcutWindow.Close();
            Check(WaitUntil(() => shortcutWindow.FindControl<TextBlock>("StatusLabel")!.Text!.Contains("退出失败")) &&
                  shortcutWindow.IsVisible && !shortcutSession.IsRunning,
                "a failed session sidecar write keeps the stopped recording available");
            shortcutWindow.Close();
            ClickDialogButton(shortcutWindow, "PART_CloseButton");
            Check(WaitUntil(() => shortcutWindow.Content is Control { IsEnabled: true }) && shortcutWindow.IsVisible,
                "declining to skip a persistently blocked sidecar leaves the window available for retry");
            Directory.Move(shortcutSidecar, shortcutSidecar + ".blocked");
            shortcutWindow.Close();
            Check(WaitUntil(() => !shortcutWindow.IsVisible) &&
                  RecordingLibrary.LoadRequiredBookmarks(shortcutSidecar, shortcutWindow.Project!.FrameCount)
                      .Any(mark => mark is { Frame: 0, Name: "retry" }),
                "closing again retries the sidecar after the engine has already stopped");
            var saveFailureWindow = CreateWindow();
            saveFailureWindow.Show();
            WaitForUi(saveFailureWindow.OpenPathAsync(movedDraft));
            var saveFailureSession = new FileGameSession(fakeExe, Path.Combine(output, "save-failure-session"),
                replayPath, Path.Combine(output, "initial"), new string('a', 64));
            WaitForUi(saveFailureWindow.AttachGameSessionAsync(saveFailureSession));
            var failFlag = Path.Combine(Path.GetDirectoryName(fakeExe)!, "fault.txt");
            File.WriteAllText(failFlag, "fail-verification");
            saveFailureWindow.DeleteFrameRange(179, 179);
            saveFailureWindow.Project!.SetRange(1, 1, 4, false);
            var retainedDraft = saveFailureWindow.Project;
            var protectedSave = Path.Combine(output, "protected-existing-save.krec");
            File.Copy(savePath, protectedSave);
            var protectedBytes = File.ReadAllBytes(protectedSave);
            var saveRejected = false;
            try
            {
                WaitForUi(saveFailureWindow.SaveRecordingToAsync(protectedSave));
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("Injected checkpoint divergence"))
            {
                saveRejected = true;
            }

            Check(saveRejected && File.ReadAllBytes(protectedSave).SequenceEqual(protectedBytes),
                "failed apply-and-save preserves existing krec exactly");
            var snapshot = TasProject.Load(
                Directory.GetFiles(saveFailureSession.SessionDirectory, "edit-*.ktas").Single());
            Check(snapshot.FrameCount == 179 && snapshot.EmbeddedBookmarks!.Count(mark => mark.Name == layoutMark) == 2,
                "resimulation snapshot keeps current bookmarks after deleting the draft's bookmarked last frame");
            Check(
                ReferenceEquals(retainedDraft, saveFailureWindow.Project) && saveFailureWindow.HasUnsavedChanges &&
                saveFailureWindow.Title!.Contains(" *") && saveFailureSession.IsRunning,
                "failed save retains draft, live session and unsaved star");
            File.Delete(failFlag);
            WaitForUi(saveFailureWindow.SaveRecordingToAsync(protectedSave));
            Check(RecordingPackage.Load(protectedSave).Replay.Held(1, 4) == 0 && !saveFailureWindow.HasUnsavedChanges,
                "retry applies pending edits and saves playable krec");
            var verified = saveFailureWindow.Project!.Source;
            saveFailureWindow.DeleteFrameRange(1, 1);
            saveFailureWindow.InsertEmptyFrames(1, 1);
            saveFailureWindow.Project.SetRange(1, 1, 1, true);
            WaitForUi(saveFailureWindow.ApplyEditsAsync());
            Check(saveFailureWindow.Project.InvalidFrom is null &&
                  saveFailureWindow.Project.Source.Bytes.Span.SequenceEqual(verified.Bytes.Span),
                "verified layout replacement clears pending edits even when replay bytes match");
            saveFailureWindow.Project!.SetRange(2, 2, 4, false);
            saveFailureWindow.Close();
            ClickDialogButton(saveFailureWindow, "PART_PrimaryButton");
            Check(WaitUntil(() => !saveFailureWindow.IsVisible, 20_000) &&
                  RecordingPackage.Load(protectedSave).Replay.Held(2, 4) == 0,
                "close-save applies pending edits to krec and exits instead of exporting ktas");
            Check(File.ReadAllBytes(replayPath).SequenceEqual(data),
                "all apply-and-save checks leave original fixture unchanged");
            Console.WriteLine("All checks passed. Artifacts: " + output);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void ClickDialogButton(MainWindow window, string name)
    {
        if (!WaitUntil(() => window.GetVisualDescendants().OfType<Button>().Any(b => b.Name == name)))
            throw new TimeoutException($"Dialog button {name} did not appear");

        window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void ClickPlaybackThroughRefresh(MainWindow window, string name)
    {
        window.RefreshGameView();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var button = window.FindControl<Control>(name)!;
        Check(button is { IsVisible: true, IsEnabled: true }, name + " available before pointer press");
        var resets = 0;

        void Changed(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Visual.IsVisibleProperty || args.Property == InputElement.IsEnabledProperty)
                resets++;
        }

        button.PropertyChanged += Changed;
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        for (var refresh = 0; refresh < 5; refresh++)
        {
            window.RefreshGameView();
            Dispatcher.UIThread.RunJobs();
        }

        button.PropertyChanged -= Changed;
        Check(resets == 0, name + " stays visible and enabled across held-click refreshes");
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static int FakeEngine(string[] args)
    {
        string Arg(string name) => args[Array.IndexOf(args, name) + 1];
        string bridge = Arg("--tas-dir"), output = Arg("--tas-output");
        if (Environment.GetEnvironmentVariable("KINOKO_MOD_CATALOG") is not null ||
            Environment.GetEnvironmentVariable("KINOKO_MOD_STAGE") is not null)
            throw new InvalidOperationException("Mod launch settings leaked into a TAS session.");

        if (Environment.GetEnvironmentVariable("KINOKO_REPLAY_DETAILS") is { } details)
            File.WriteAllText(Path.Combine(bridge, "details-path.txt"), details);

        long seq = 0, target = 1;
        bool live = args.Contains("--record"), run = false;
        if (args.Contains("--tas-window"))
            File.WriteAllText(
                Path.Combine(Directory.GetParent(Directory.GetParent(bridge)!.FullName)!.FullName,
                    "external-window.txt"), "yes");

        var source = live ? null : Replay.Load(Arg("--replay"));
        long total = source?.Count ?? 0;
        uint[]? plan = null;
        var first = -1;
        var planPath = Path.Combine(bridge, "edit.bin");
        if (File.Exists(planPath))
        {
            using var reader = new BinaryReader(File.OpenRead(planPath));
            var version = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(8));
            var length = reader.ReadInt32();
            first = reader.ReadInt32();
            if (version == "KTASED02")
                reader.ReadInt32();

            plan = new uint[length];
            for (var i = 0; i < length; i++)
                plan[i] = reader.ReadUInt32();

            total = length;
        }

        var faultPath = Path.Combine(AppContext.BaseDirectory, "fault.txt");
        var fault = File.Exists(faultPath) ? File.ReadAllText(faultPath) : null;
        if (fault != "no-edits")
            File.WriteAllText(Path.Combine(bridge, "capabilities.txt"),
                "KTAS1 edits-v1 edits-v2 pacing-v1 pacing-075-v1 snapshot-v1 focus-v1" +
                (File.Exists(Path.Combine(Arg("--save-dir"), "legacy-pacing.dat")) ? "" : " seek-fast-v1"));

        using var recording = new FakeRecording();
        var published = (Sequence: -1L, Count: -1L, Phase: "");
        for (var tick = 0; tick < 15000; tick++)
        {
            if (tick > 0)
                Thread.Sleep(2);

            try
            {
                var parts = File.ReadAllText(Path.Combine(bridge, "command.txt"))
                    .Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3 && long.Parse(parts[0]) > seq)
                {
                    seq = long.Parse(parts[0]);
                    switch (parts[1])
                    {
                        case "stop":
                            if (File.Exists(Path.Combine(bridge, "final-step.txt")))
                                recording.Append(0);

                            File.WriteAllBytes(output, recording.Snapshot());
                            return 0;
                        case "pause":
                            run = false;
                            target = recording.Count;
                            break;
                        case "snapshot":
                            run = false;
                            target = recording.Count;
                            File.WriteAllBytes(Path.Combine(bridge, "recording.krec"), recording.Snapshot());
                            break;
                        case "focus":
                            File.WriteAllText(Path.Combine(bridge, "focus-observed.txt"), "yes");
                            break;
                        case "target":
                            target = long.Parse(parts[2]);
                            run = false;
                            break;
                        case "seek":
                            target = long.Parse(parts[2]);
                            run = false;
                            File.WriteAllText(Path.Combine(bridge, "seek-observed.txt"), parts[2]);
                            break;
                        case "run":
                            run = true;
                            break;
                        case "speed":
                            File.WriteAllText(Path.Combine(bridge, "speed-observed.txt"), parts[2]);
                            File.AppendAllText(Path.Combine(bridge, "speed-history.txt"), parts[2] + "\n");
                            break;
                        case "takeover":
                            live = true;
                            run = false;
                            target = recording.Count;
                            break;
                    }
                }
            }
            catch (IOException)
            {
            }

            if ((run || recording.Count < target) && (live || recording.Count < total))
            {
                if (plan is not null && recording.Count >= first)
                    live = true;

                uint value = 0;
                if (plan is not null)
                    value = plan[recording.Count];
                else if (!live && source is not null)
                {
                    for (var a = 0; a < Replay.ActionCount; a++)
                        if (source.Held((int) recording.Count, a) > 0)
                            value |= 1u << a;
                }
                else
                {
                    try
                    {
                        var input = File.ReadAllText(Path.Combine(bridge, "input.txt")).Split(' ');
                        value = uint.Parse(input[1]);
                    }
                    catch (IOException)
                    {
                    }
                }

                recording.Append(value);
            }

            if (fault == "fail-verification" && plan is null && recording.Count >= 2 && source?.Checkpoint(0) > 0)
            {
                AtomicFile.Write(Path.Combine(bridge, "error.txt"), s => s.Write("Injected checkpoint divergence"u8));
                return 3;
            }

            if (!live && recording.Count >= total)
            {
                run = false;
                target = recording.Count;
            }

            var phase = run || recording.Count < target
                ? (live ? "live" : "playing")
                : (live ? "live-paused" : "paused");
            // Like the bridge, acknowledge new commands even at the same frame, but leave idle files alone.
            if (published == (seq, recording.Count, phase))
                continue;

            try
            {
                AtomicFile.Write(output, recording.WritePrefix);
                AtomicFile.Write(Path.Combine(bridge, "state.txt"), s =>
                {
                    using var w = new StreamWriter(s, leaveOpen: true);
                    w.Write($"KTAS1 {seq} {recording.Count} {total} {phase}\n");
                });
                AtomicFile.Write(Path.Combine(bridge, "image.rgba"), s =>
                {
                    using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, true);
                    w.Write("KTASIMG1"u8);
                    w.Write(recording.Count);
                    w.Write(1);
                    w.Write(1);
                    w.Write(new byte[] { (byte) recording.Count, 20, 30, 255 });
                });
                published = (seq, recording.Count, phase);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return 2;
    }

    private sealed class ExportProgress(Action<VideoExportProgress> report) : IProgress<VideoExportProgress>
    {
        public void Report(VideoExportProgress value) => report(value);
    }

    private static async Task VideoChecks(string exe, string output, string replay)
    {
        FileGameSession Session(string name) => new(exe, Path.Combine(output, name), replay,
            Path.Combine(output, "initial"), new string('a', 64), false, true);

        var frames = new List<int>();
        var video = Path.Combine(output, "fake-video.mp4");
        var result = await VideoExporter.ExportAsync(Session("video-session"), exe, video, 2, 4, new ExportProgress(p =>
        {
            if (p.Completed > 0)
                frames.Add(p.Frame);
        }));
        byte[] expectedPixels = [3, 20, 30, 255, 4, 20, 30, 255, 5, 20, 30, 255];
        Check(result.Frames == 3 && frames.SequenceEqual([2, 3, 4]) &&
              File.ReadAllBytes(video).AsSpan().SequenceEqual(expectedPixels),
            "video export inclusive range and exact frame delivery (fake encoder)");
        var cancelled = Path.Combine(output, "cancel-video.mp4");
        File.WriteAllText(cancelled, "keep");
        using var cancel = new CancellationTokenSource();
        var stopped = false;
        try
        {
            await VideoExporter.ExportAsync(Session("cancel-video-session"), exe, cancelled, 0, 20,
                new ExportProgress(p =>
                {
                    if (p.Completed == 1)
                        cancel.Cancel();
                }), cancel.Token);
        }
        catch (OperationCanceledException)
        {
            stopped = true;
        }

        Check(stopped && File.ReadAllText(cancelled) == "keep", "cancelled export preserves existing video");
        var failed = Path.Combine(output, "encoder-fail.mp4");
        File.WriteAllText(failed, "keep");
        var rejected = false;
        var report = Environment.GetEnvironmentVariable("FFREPORT");
        try
        {
            Environment.SetEnvironmentVariable("FFREPORT", "file=encoder-fail.mp4");
            await VideoExporter.ExportAsync(Session("failed-video-session"), exe, failed, 0, 1);
        }
        catch (IOException ex)
        {
            rejected = ex.Message.Contains('9') && ex.Message.Contains("injected");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FFREPORT", report);
        }

        var log = File.ReadAllText(Path.Combine(output, "failed-video-session", "ffmpeg.log"));
        Check(rejected && log.Contains("injected") && File.ReadAllText(failed) == "keep" &&
              Directory.EnumerateFiles(output, ".encoder-fail-*.partial.mp4").Any(),
            "encoder failure ignores FFREPORT, shows the exit code and preserves the video, partial and log");

        await using var blocked = Session("blocked-video-log");
        Directory.CreateDirectory(Path.Combine(blocked.SessionDirectory, "ffmpeg.log"));
        try
        {
            await VideoExporter.ExportAsync(blocked, exe, video, 0, 1);
            throw new Exception("unwritable encoder log was ignored");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Check(!blocked.IsRunning && File.ReadAllBytes(video).AsSpan().SequenceEqual(expectedPixels) &&
                  Directory.EnumerateFiles(output, ".fake-video-*.partial.mp4").Any(),
                "failed video log preserves the old video and partial output and stops the session");
        }

        var encoder = VideoExporter.FindEncoder();
        if (encoder is not null)
        {
            var real = await VideoExporter.ExportAsync(Session("real-video-session"), encoder,
                Path.Combine(output, "real-video.mp4"), 0, 4);
            Check(real.Frames == 5 && new FileInfo(real.Path).Length > 100,
                "real FFmpeg MP4 encoding with synthetic game frames");
        }
    }

    private static async Task<string> ProtocolCheck(string output, string replay)
    {
        var fake = Path.Combine(output, "fake-engine");
        Directory.CreateDirectory(fake);
        foreach (var f in Directory.GetFiles(AppContext.BaseDirectory))
            File.Copy(f, Path.Combine(fake, Path.GetFileName(f)));

        foreach (var n in new[] { "6kinoko_a.dat", "6kinoko_b.dat", "6kinoko_c.dat" })
            File.WriteAllText(Path.Combine(fake, n), "fixture");

        var initial = Path.Combine(output, "initial");
        Directory.CreateDirectory(initial);
        File.WriteAllText(Path.Combine(initial, "marisaA.dat"), "original");
        var exe = Path.Combine(fake, Path.GetFileName(Environment.ProcessPath!));
        await using var session = new FileGameSession(exe, Path.Combine(output, "protocol-session"), replay, initial,
            new string('a', 64));
        try
        {
            await session.StartAsync(new CancellationToken(true));
            throw new Exception("startup ignored cancellation");
        }
        catch (OperationCanceledException)
        {
            Check(!Directory.EnumerateDirectories(session.SessionDirectory, "run-*").Any(),
                "pre-cancelled startup leaves the original session ready to start");
        }

        string[] variables = ["KINOKO_REPLAY_DETAILS", "KINOKO_MOD_CATALOG", "KINOKO_MOD_STAGE"];
        var original = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("KINOKO_REPLAY_DETAILS", replay);
            Environment.SetEnvironmentVariable("KINOKO_MOD_CATALOG", Path.Combine(output, "catalog.tsv"));
            Environment.SetEnvironmentVariable("KINOKO_MOD_STAGE", "fixture");
            await session.StartAsync();
        }
        finally
        {
            foreach (var (name, value) in original)
                Environment.SetEnvironmentVariable(name, value);
        }

        var details = File.ReadAllText(Directory.GetFiles(session.SessionDirectory, "details-path.txt",
            SearchOption.AllDirectories).Single());
        Check(Path.GetDirectoryName(details) == Path.GetDirectoryName(session.BranchPath) &&
              details != session.BranchPath && Path.GetFileName(details) != "replay-status.txt",
            "inherited replay diagnostics are isolated from the original, branch and status files");
        Check(session.ReadState()?.Completed == 1, "engine handshake and initial pause ignore inherited Mod settings");
        await session.SetSpeedAsync(0.5);
        Check(session.PlaybackSpeed == 0.5, "slow playback speed acknowledged");
        await session.SeekAsync(10);
        Check(session.ReadState()?.Completed == 11, "forward seek acknowledged");
        var speedFile = Directory
            .GetFiles(session.SessionDirectory, "speed-observed.txt", SearchOption.AllDirectories)
            .OrderBy(File.GetLastWriteTimeUtc).Last();
        Check(File.ReadAllText(speedFile) == "50", "accelerated seek restores chosen playback speed");
        Check(File.ReadAllText(Path.Combine(Path.GetDirectoryName(speedFile)!, "seek-observed.txt")) == "11",
            "capable engine receives unlimited seek command");
        Check(!File.ReadAllLines(Path.Combine(Path.GetDirectoryName(speedFile)!, "speed-history.txt")).Contains("400"),
            "unlimited seek never changes selected playback speed");
        await session.SeekAsync(2);
        Check(session.ReadState()?.Completed == 3, "backward seek restarts and restores");
        var legacyInitial = Path.Combine(output, "legacy-initial");
        Directory.CreateDirectory(legacyInitial);
        File.WriteAllText(Path.Combine(legacyInitial, "legacy-pacing.dat"), "fixture");
        await using (var legacy = new FileGameSession(exe, Path.Combine(output, "legacy-session"), replay,
                         legacyInitial, new string('a', 64)))
        {
            await legacy.StartAsync();
            await legacy.SetSpeedAsync(0.5);
            await legacy.SeekAsync(10);
            var history = Directory
                .GetFiles(legacy.SessionDirectory, "speed-history.txt", SearchOption.AllDirectories).Single();
            Check(
                File.ReadAllLines(history).TakeLast(2).SequenceEqual(["400", "50"]) &&
                legacy.ReadState()!.Completed == 11, "older engine uses 4x fallback and restores speed");
            var pendingPause = legacy.PauseAsync(CancellationToken.None);
            var finished = legacy.FinishRecordingAsync();
            await Task.WhenAll(pendingPause, finished);
            Check(pendingPause.Result.Frame == 11 && !legacy.IsRunning &&
                  finished.Result.Bytes.Span.SequenceEqual(File.ReadAllBytes(replay)),
                "stop waits for pause and retains the complete replay beyond the played prefix");
        }

        var bridge = Path.Combine(Path.GetDirectoryName(session.BranchPath)!, "bridge");
        using var cancelTakeover = new CancellationTokenSource();
        void CancelAfterPublish(SessionState state)
        {
            if (File.ReadAllText(Path.Combine(bridge, "command.txt")).Contains(" takeover "))
                cancelTakeover.Cancel();
        }

        session.Progress += CancelAfterPublish;
        var boundary = await session.TakeoverAsync(cancelTakeover.Token);
        session.Progress -= CancelAfterPublish;
        Check(cancelTakeover.IsCancellationRequested && boundary == 3 && session.IsLive &&
              session.ReadState()?.Phase == "live-paused",
            "cancellation after takeover is sent still acknowledges the exact live prefix");
        var liveProcess = session.GameProcessId;
        var captured = await session.CaptureRecordingAsync();
        Check(
            captured.Count == 3 && session is { IsRunning: true, IsLive: true } && session.GameProcessId == liveProcess,
            "live snapshot leaves process and mode intact");
        using var cancelSwitch = new CancellationTokenSource();
        var snapshotSequence = session.ReadState()!.Sequence;
        void CancelAtPause(SessionState state)
        {
            if (state.Sequence > snapshotSequence && state.Phase == "live-paused")
                cancelSwitch.Cancel();
        }

        session.Progress += CancelAtPause;
        try
        {
            await session.SwitchToPlaybackAsync(cancelSwitch.Token);
            throw new Exception("switch ignored cancellation at pause");
        }
        catch (OperationCanceledException) when (cancelSwitch.IsCancellationRequested)
        {
            Check(session is { IsRunning: true, IsLive: true, LastRecoveryPath: null } &&
                  session.GameProcessId == liveProcess, "cancel at pause keeps the live recording open");
        }

        session.Progress -= CancelAtPause;
        try
        {
            await session.SeekAsync(captured.Count);
            throw new Exception("live seek past the last frame was accepted");
        }
        catch (ArgumentOutOfRangeException)
        {
            Check(session.IsLive && session.GameProcessId == liveProcess,
                "out-of-range seek does not seal a live recording");
        }

        var actions = new bool[Replay.ActionCount];
        actions[5] = true;
        var inputPath = Path.Combine(bridge, "input.txt");
        var previousInput = File.ReadAllText(inputPath);
        try
        {
            await session.StepAsync(actions, new CancellationToken(true));
            throw new Exception("cancelled step changed live input");
        }
        catch (OperationCanceledException)
        {
            Check(File.ReadAllText(inputPath) == previousInput, "a cancelled step leaves the input mailbox unchanged");
        }

        // Simulate a key-up refresh between the pause acknowledgement and the target frame.
        var refreshedStep = false;
        void RefreshDuringStep(SessionState state)
        {
            if (state.Paused && state.Completed == captured.Count)
            {
                session.RefreshInput(0);
                refreshedStep = true;
            }
        }

        session.Progress += RefreshDuringStep;
        await session.StepAsync(actions, CancellationToken.None);
        session.Progress -= RefreshDuringStep;
        session.RefreshInput(0);
        Check(refreshedStep && session.ReadState()?.Completed == 4, "single frame acknowledgment during input refresh");
        var continued = await session.CaptureRecordingAsync();
        Check(continued.Count == 4 && session.GameProcessId == liveProcess && continued.Held(2, 4) == 3 &&
              continued.Released(3, 4) && continued.Held(3, 5) == 1 &&
              File.ReadAllText(inputPath).TrimEnd().EndsWith(" 0", StringComparison.Ordinal),
            "snapshot preserves the playback prefix and step input while the next refresh releases the key");
        File.WriteAllText(Path.Combine(bridge, "command.txt"), "999 stop 0\n");
        var exitDeadline = Environment.TickCount64 + 10_000;
        while (session.IsRunning && Environment.TickCount64 < exitDeadline)
            await Task.Delay(10);

        Check(!session.IsRunning, "external game close detected");
        var closedBranch = File.ReadAllBytes(session.BranchPath);
        var unrelated = (byte[]) closedBranch.Clone();
        unrelated[16] = (byte) 'b';
        File.WriteAllBytes(session.BranchPath, unrelated);
        try
        {
            await session.CaptureRecordingAsync();
            throw new Exception("capture accepted an unrelated closed branch");
        }
        catch (InvalidDataException)
        {
            File.WriteAllBytes(session.BranchPath, closedBranch);
            Check((await session.CaptureRecordingAsync()).Count == 4, "closed branch capture checks session identity");
        }

        var preview = session.ReadPreview() ?? throw new Exception("missing last preview");
        Check(session.ReadPreview(preview.Completed) is null &&
              session.ReadPreview(preview.Completed + 1)?.Completed == preview.Completed,
            "preview skips the displayed frame but accepts an earlier frame after rewinding");
        File.WriteAllText(Path.Combine(bridge, "state.txt"), "KTAS1 15 18446744073709551615 0 live-paused\n");
        Check(session.ReadState() is null, "unrepresentable engine progress is ignored");
        File.WriteAllText(Path.Combine(bridge, "state.txt"), "KTAS1 16 4 0 failed\n");
        try
        {
            _ = session.ReadState();
            throw new Exception("failed state accepted as progress without error.txt");
        }
        catch (InvalidDataException)
        {
            Check((await session.CaptureRecordingAsync()).Count == 4,
                "failed state reports the error without blocking recovery of a closed branch");
        }

        var closedPath = session.BranchPath;
        using var cancelRestart = new CancellationTokenSource();
        void CancelRestart(SessionState state) => cancelRestart.Cancel();
        session.Progress += CancelRestart;
        try
        {
            await session.RestartAsync(cancelRestart.Token);
            throw new Exception("restart ignored cancellation at the first frame");
        }
        catch (OperationCanceledException) when (cancelRestart.IsCancellationRequested)
        {
            Check(!session.IsRunning && session.IsLive && session.BranchPath == closedPath &&
                  (await session.CaptureRecordingAsync()).Count == 4,
                "cancelled restart leaves the finished live branch available for capture and retry");
        }

        session.Progress -= CancelRestart;
        await session.RestartAsync();
        Check(session.IsRunning && session.ReadState()?.Completed == 4 && !session.IsLive,
            "restart restores closed live recording at last completed frame");
        await session.SeekAsync(2);
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var terminal = await session.ResumeAsync(1, limit.Token);
            Check(terminal is { Paused: true, Frame: 4 },
                "playback finishing before the first poll acknowledges the last frame");
        }

        var branch = await session.StopAsync();
        Check(Replay.Load(branch).Count == 4, "branch finalized before load");
        var playback = session.PlaybackSource!;
        var retainedPlayback = session.ReadPlaybackSource();
        File.Move(playback, playback + ".retained");
        File.WriteAllBytes(playback, Fixture(4));
        foreach (var operation in new Func<Task>[] { () => session.CaptureRecordingAsync(), () => session.RestartAsync() })
        {
            try
            {
                await operation();
                throw new Exception("replaced playback with the same identity and length was accepted");
            }
            catch (InvalidDataException)
            {
            }
        }

        File.Move(playback + ".retained", playback, true);
        var restoredPlayback = await session.CaptureRecordingAsync();
        Check(!session.IsRunning && restoredPlayback.Held(3, 5) == 1 &&
              restoredPlayback.Bytes.Span.SequenceEqual(retainedPlayback.Bytes.Span),
            "capture and restart reject a replaced playback and accept the restored source");

        File.WriteAllText(Path.Combine(session.SessionDirectory, "initial", "marisaA.dat"), "changed");
        var previousState = session.ReadState();
        try
        {
            await session.RestartAsync();
            throw new Exception("restart accepted a changed initial save");
        }
        catch (InvalidDataException)
        {
            Check(!session.IsRunning && previousState is not null && session.ReadState() == previousState,
                "rejected restart retains the last run and checks the initial copy before launch");
        }

        Check(File.ReadAllText(Path.Combine(initial, "marisaA.dat")) == "original", "initial save untouched");
        var editDirectory = Path.Combine(output, "edit-session") + Path.DirectorySeparatorChar;
        await using var editSession = new FileGameSession(exe, editDirectory, replay, initial, new string('a', 64));
        await editSession.StartAsync();
        var edited = new TasProject(Replay.Load(replay), "edit.krec");
        edited.SetRange(0, 0, 4, false);
        edited.SetRange(5, 9, 1, false);
        void ReplaceSourceAtPause(SessionState state)
        {
            if (state.Sequence > 0)
                File.WriteAllBytes(editSession.PlaybackSource!, Fixture(180, new uint[180]));
        }

        editSession.Progress += ReplaceSourceAtPause;
        try
        {
            await editSession.TakeoverAsync();
            throw new Exception("takeover accepted a replaced recovery source");
        }
        catch (InvalidDataException)
        {
            Check(!editSession.IsLive && editSession.ReadState()?.Phase == "paused",
                "a source replaced at pause leaves playback intact before takeover");
        }

        File.Copy(replay, editSession.PlaybackSource!, true);
        try
        {
            await using var unexpected = await editSession.ResimulateAsync(edited);
            throw new Exception("resimulation used a source replaced during pause");
        }
        catch (InvalidDataException)
        {
            Check(editSession.IsRunning && !Directory.EnumerateFiles(editDirectory, "edit-*.ktas").Any(),
                "source replacement at pause is rejected before recording the edit plan");
        }

        editSession.Progress -= ReplaceSourceAtPause;
        File.Copy(replay, editSession.PlaybackSource!, true);
        await using (var result = await editSession.ResimulateAsync(edited))
        {
            var generated = Replay.Load(result.PlaybackSource!);
            Check(
                generated.Count == 180 && generated.Held(0, 4) == 0 && generated.Held(1, 4) == 1 &&
                generated.Released(5, 1) && generated.Held(10, 1) == 1,
                "edited input resimulation includes frame zero, releases and held duration");
            Check(generated.Checkpoint(0) != edited.Source.Checkpoint(0), "edited checksums are regenerated by engine");
            Check(result.ReadState() is { Completed: 180, Phase: "paused" },
                "generated recording replay verified through last frame");
            Check(Replay.Load(replay).Held(0, 4) == 1 && editSession.IsRunning && edited.EditCount == 6 &&
                  Path.GetDirectoryName(result.SessionDirectory) == Path.TrimEndingDirectorySeparator(output),
                "resimulation keeps the original session and edits intact in a separate directory");
        }

        var longer = new TasProject(Replay.Load(replay), "longer.krec");
        longer.InsertFrames(2, 3);
        var undoDuringSimulation = new TestProgress(_ => longer.Undo());
        await using (var result = await editSession.ResimulateAsync(longer, undoDuringSimulation))
        {
            var generated = Replay.Load(result.PlaybackSource!);
            Check(longer.FrameCount == 180 && generated.Count == 183 && generated.Released(2, 4) &&
                  generated.Held(5, 4) == 1,
                "inserted frames regenerate release and duration even if the draft is undone during simulation");
        }

        var appended = new TasProject(Replay.Load(replay), "appended.krec");
        appended.InsertFrames(appended.FrameCount, 2);
        await using (var result = await editSession.ResimulateAsync(appended))
            Check(Replay.Load(result.PlaybackSource!).Count == 182,
                "appending past original EOF takes over instead of stopping");

        var shorter = new TasProject(Replay.Load(replay), "shorter.krec");
        shorter.DeleteFrames(0, 3);
        await using (var result = await editSession.ResimulateAsync(shorter))
            Check(Replay.Load(result.PlaybackSource!).Count == 177,
                "deleted frames produce a verified shorter recording");

        using var cancelled = new CancellationTokenSource();
        try
        {
            await using var unexpected = await editSession.ResimulateAsync(edited, new TestProgress(p =>
            {
                if (p.Completed >= 3)
                    cancelled.Cancel();
            }), cancelled.Token);
            throw new Exception("Cancellation ignored");
        }
        catch (OperationCanceledException)
        {
        }

        Check(editSession.IsRunning && editSession.ReadState()!.Phase == "paused" && edited.EditCount == 6,
            "cancelled resimulation keeps old recording and draft");
        using var seekCancel = new CancellationTokenSource();

        void CancelSeek(SessionState state)
        {
            if (state.Completed >= 3)
                seekCancel.Cancel();
        }

        editSession.Progress += CancelSeek;
        try
        {
            await editSession.SeekAsync(170, seekCancel.Token);
            throw new Exception("Seek cancellation ignored");
        }
        catch (OperationCanceledException)
        {
        }

        editSession.Progress -= CancelSeek;
        Check(editSession.ReadState()!.Phase == "paused", "cancelled seek pauses engine at acknowledged boundary");
        foreach (var cancelAt in new[] { 3, edited.FrameCount })
        {
            using var verifyCancel = new CancellationTokenSource();
            try
            {
                await using var unexpected = await editSession.ResimulateAsync(edited, new TestProgress(p =>
                {
                    if (p.Stage == "回放验证" && p.Completed >= cancelAt)
                        verifyCancel.Cancel();
                }), verifyCancel.Token);
                throw new Exception("Verification cancellation ignored");
            }
            catch (OperationCanceledException) when (verifyCancel.IsCancellationRequested)
            {
                Check(editSession.IsRunning && edited.EditCount == 6,
                    $"cancelling verification at frame {cancelAt} preserves original and draft");
            }
        }

        var fault = Path.Combine(fake, "fault.txt");
        File.WriteAllText(fault, "fail-verification");
        try
        {
            await using var unexpected = await editSession.ResimulateAsync(edited);
            throw new Exception("Verification failure ignored");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("Injected checkpoint divergence"))
        {
        }

        Check(editSession.IsRunning && edited.EditCount == 6,
            "failed verification cannot replace original or clear edits");
        File.WriteAllText(fault, "no-edits");
        try
        {
            await using var unexpected = await editSession.ResimulateAsync(edited);
            throw new Exception("Old engine accepted");
        }
        catch (NotSupportedException)
        {
        }

        File.Delete(fault);
        Check(editSession.IsRunning, "unsupported engine fails explicitly and preserves original session");
        return exe;
    }

    private sealed class TestProgress(Action<SimulationProgress> callback) : IProgress<SimulationProgress>
    {
        public void Report(SimulationProgress value) => callback(value);
    }
}
