using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KinokoTAS.Core;

public sealed record SimulationProgress(string Stage, long Completed, long Total);

public sealed record SessionState(long Sequence, long Completed, long Total, string Phase)
{
    public bool Paused => Phase is "paused" or "live-paused";
}

public sealed record PreviewFrame(long Completed, int Width, int Height, byte[] Pixels);

public sealed record InitialFile(string Path, string Sha256);

public sealed record SessionMetadata(
    int Version,
    string Identity,
    string EngineSha256,
    string SourceReplay,
    InitialFile[] InitialFiles);

/// <summary>Version 1 local directory transport, one owned child process. No game code in the UI.</summary>
public sealed class FileGameSession : IGameSession
{
    private readonly string _executable, _root, _identity;
    private string? _playbackHash;
    private WeakReference<Replay>? _playback;
    private EditPlan? _editPlan;

    public double PlaybackSpeed { get; private set; } = 1;

    public IReadOnlyList<InitialFile> InitialSnapshot { get; }

    private bool Supports(string feature)
    {
        if (_bridge.Length is 0)
            return false;

        var path = Path.Combine(_bridge, "capabilities.txt");
        return File.Exists(path) && ReadText(path)
            .Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries).Contains(feature);
    }

    public event Action<SessionState>? Progress;

    public string? PlaybackSource { get; private set; }

    internal int PlaybackFrames { get; private set; }

    public string CurrentRecordingPath => IsLive ? BranchPath : PlaybackSource ?? BranchPath;

    public string? LastRecoveryPath { get; private set; }

    private readonly SemaphoreSlim _commands = new(1, 1);
    private Process? _process;
    private string _bridge = "";
    private long _sequence, _inputSequence, _lastCompleted;
    private (uint Mask, long WrittenAt)? _lastInput;
    private uint? _stepInput;
    private readonly Queue<long> _recordingToggleRequests = [];

    public bool IsRunning => _process is not null && !_process.HasExited;

    public string BranchPath { get; private set; } = "";

    public string SessionDirectory => _root;

    public int GameProcessId => _process?.Id ?? 0;

    public nint GameWindowHandle
    {
        get
        {
            if (!OperatingSystem.IsWindows() || _process is null || _process.HasExited)
                return 0;

            _process.Refresh();
            return _process.MainWindowHandle;
        }
    }

    public FileGameSession ReopenBranch() => CreatePlaybackSession(BranchPath, LoadRecording(BranchPath),
        _root + "-return-" + Guid.NewGuid().ToString("N")[..8], 1);

    public bool IsLive { get; private set; }

    public bool ExternalWindow { get; }

    public bool Silent { get; }

    public string EngineHash { get; }

    public static string HashFile(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    private Replay LoadRecording(string path)
    {
        var replay = Replay.Load(path);
        if (replay.Identity != _identity)
            throw new InvalidDataException("录制身份不一致。");

        return replay;
    }

    private void SetPlaybackSource(string path, Replay replay)
    {
        PlaybackSource = path;
        _playbackHash = replay.Sha256;
        _playback = new(replay);
        PlaybackFrames = replay.Count;
    }

    private void VerifyPlaybackSource(Replay? loaded = null)
    {
        if (PlaybackSource is null)
            return;

        var hash = loaded?.Sha256 ?? HashFile(PlaybackSource);
        if (hash != _playbackHash)
            throw new InvalidDataException("会话回放文件已更改，请重新打开录制。");
    }

    public FileGameSession(string exe, string sessionRoot, string? replayPath, string initialDirectory,
        string replayIdentity, bool externalWindow = false, bool silent = false)
        : this(exe, sessionRoot, replayPath, initialDirectory, replayIdentity, externalWindow, silent, null)
    {
    }

    internal FileGameSession(string exe, string sessionRoot, Replay replay, string initialDirectory,
        bool externalWindow, bool silent = false)
        : this(exe, sessionRoot, null, initialDirectory, replay.Identity, externalWindow, silent, replay)
    {
    }

    private FileGameSession(string exe, string sessionRoot, string? replayPath, string initialDirectory,
        string replayIdentity, bool externalWindow, bool silent, Replay? replay)
    {
        ExternalWindow = externalWindow;
        Silent = silent;
        _executable = Path.GetFullPath(exe);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
        _identity = replayIdentity;
        if (Directory.Exists(_root))
            throw new IOException("会话目录已存在。");

        foreach (var name in new[] { "6kinoko_a.dat", "6kinoko_b.dat", "6kinoko_c.dat" })
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(_executable)!, name)))
                throw new IOException("游戏程序旁缺少 " + name);

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "initial"));
        EngineHash = HashFile(_executable);
        foreach (var file in Directory.EnumerateFiles(initialDirectory))
        {
            var name = Path.GetFileName(file);
            if ((name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                 !name.StartsWith("6kinoko_", StringComparison.OrdinalIgnoreCase)) ||
                name == "input-actions.cfg")
                File.Copy(file, Path.Combine(_root, "initial", name));
        }

        if (replay is null && replayPath is not null)
            replay = LoadRecording(replayPath);

        if (replay is not null)
        {
            var source = Path.Combine(_root, "source.krec");
            SetPlaybackSource(source, replay);
            AtomicFile.Write(source, s => s.Write(replay.Bytes.Span));
        }

        var files = InitialFiles(Path.Combine(_root, "initial"));
        InitialSnapshot = Array.AsReadOnly(files);
        File.WriteAllText(Path.Combine(_root, "session.json"),
            JsonSerializer.Serialize(
                new SessionMetadata(1, _identity, EngineHash, replayPath ?? PlaybackSource ?? "", files),
                RecordingJsonContext.Default.SessionMetadata));
    }

    internal static InitialFile[] InitialFiles(string directory) =>
        Directory.GetFiles(directory).Order(StringComparer.Ordinal)
            .Select(p => new InitialFile(Path.GetFileName(p), HashFile(p))).ToArray();

    private void VerifyInitialFiles(IReadOnlyList<InitialFile> files)
    {
        if (!InitialSnapshot.SequenceEqual(files))
            throw new InvalidDataException("会话初始存档或配置已更改。");
    }

    public FileGameSession CreatePlaybackSession(string replayPath) =>
        CreatePlaybackSession(replayPath, LoadRecording(replayPath));

    private FileGameSession CreatePlaybackSession(string replayPath, Replay replay, string? directory = null,
        double? speed = null)
    {
        directory ??= Path.Combine(Path.GetDirectoryName(_root)!, "session-" + Guid.NewGuid().ToString("N"));
        var session = new FileGameSession(_executable, directory, replayPath, Path.Combine(_root, "initial"),
            _identity, ExternalWindow, false, replay) { PlaybackSpeed = speed ?? PlaybackSpeed };
        if (session.EngineHash != EngineHash)
            throw new IOException("游戏程序发生变化，请重新创建会话。");

        VerifyInitialFiles(session.InitialSnapshot);
        return session;
    }

    public Task<FileGameSession> ResimulateAsync(TasProject project,
        IProgress<SimulationProgress>? progress = null, CancellationToken ct = default) =>
        ResimulateAsync(project, project.EmbeddedBookmarks ?? [], progress, ct);

    public async Task<FileGameSession> ResimulateAsync(TasProject project, IReadOnlyList<FrameBookmark> bookmarks,
        IProgress<SimulationProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (project.InvalidFrom is null)
            throw new InvalidOperationException("没有待执行的输入修改。");

        if (IsLive)
            throw new InvalidOperationException("请先暂停录制并切换回放，再修改输入。");

        if (PlaybackSource is null || project.Source.Sha256 != _playbackHash)
            throw new InvalidOperationException("输入草稿与当前会话来源不一致。");

        if (IsRunning)
            await PauseAsync(ct);

        ct.ThrowIfCancellationRequested();
        VerifyPlaybackSource();
        var draft = Path.Combine(_root, "edit-" + Guid.NewGuid().ToString("N") + ".ktas");
        var plan = project.SaveSnapshot(draft, Path.Combine(_root, "initial"), bookmarks, InitialSnapshot);
        ct.ThrowIfCancellationRequested();
        await using var generated = CreatePlaybackSession(PlaybackSource, project.Source);
        generated._editPlan = plan;
        generated.Progress += s => progress?.Report(new("重新模拟", s.Completed, plan.Frames.Count));
        await generated.StartAsync(ct);
        await generated.TargetAsync(plan.Frames.Count, ct);
        var replay = await generated.FinishRecordingAsync();
        if (replay.Count != plan.Frames.Count || replay.Identity != _identity)
            throw new InvalidDataException("重新模拟的录制长度或身份不匹配。");

        for (var f = 0; f < replay.Count; f++)
        {
            var frame = plan.Frames[f];
            for (var a = 0; a < Replay.ActionCount; a++)
                if ((replay.Held(f, a) > 0) != frame.Down(a))
                    throw new InvalidDataException($"重新模拟未执行预期输入：帧 {f}，动作 {a}。");
        }

        var verified = CreatePlaybackSession(generated.BranchPath, replay);
        try
        {
            verified.Progress += ReportVerification;
            await verified.StartAsync(ct);
            await verified.SeekAsync(replay.Count - 1, ct);
            verified.Progress -= ReportVerification;
            return verified;
        }
        catch
        {
            await verified.DisposeAsync();
            throw;
        }

        void ReportVerification(SessionState s) => progress?.Report(new("回放验证", s.Completed, replay.Count));
    }

    public async Task RestartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsRunning)
            throw new InvalidOperationException("游戏仍在运行。");

        var target = _lastCompleted;
        if (_process is not null)
        {
            _process.Dispose();
            _process = null;
        }

        if (IsLive)
        {
            var recorded = LoadRecording(BranchPath);
            SetPlaybackSource(BranchPath, recorded);
            LastRecoveryPath = BranchPath;
            target = recorded.Count;
        }

        await StartAsync(ct);
        if (PlaybackFrames > 0)
            await SeekAsync(Math.Clamp(target - 1, 0, PlaybackFrames - 1), ct);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_process is not null)
            throw new InvalidOperationException("会话已启动。");

        if (PlaybackSource is not null && PlaybackFrames == 0)
            throw new InvalidOperationException("空录制无法回放。");

        if (HashFile(_executable) != EngineHash)
            throw new IOException("游戏程序发生变化，请重新创建会话。");

        VerifyPlaybackSource();
        var run = Path.Combine(_root,
            "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..6]);
        var bridge = Path.Combine(run, "bridge");
        Directory.CreateDirectory(bridge);
        var saves = Path.Combine(run, "saves");
        Directory.CreateDirectory(saves);
        foreach (var f in Directory.GetFiles(Path.Combine(_root, "initial")))
            File.Copy(f, Path.Combine(saves, Path.GetFileName(f)));

        VerifyInitialFiles(InitialFiles(saves));
        var branch = Path.Combine(run, "branch.krec");
        _editPlan?.Write(Path.Combine(bridge, "edit.bin"));
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(_executable)!
        };
        foreach (var arg in new[]
                 {
                     "--save-dir", saves, PlaybackSource is null ? "--record" : "--replay",
                     PlaybackSource ?? branch, "--replay-status", Path.Combine(run, "replay-status.txt"),
                     "--replay-identity", _identity, "--tas-dir", bridge, "--tas-output", branch
                 })
            start.ArgumentList.Add(arg);

        if (ExternalWindow)
            start.ArgumentList.Add("--tas-window");

        if (Silent)
            start.Environment["SDL_AUDIO_DRIVER"] = "dummy";

        _ = start.Environment.Remove("KINOKO_REPLAY_MODE");
        // Modern rejects Mod launch state when recording or replaying.
        _ = start.Environment.Remove("KINOKO_MOD_CATALOG");
        _ = start.Environment.Remove("KINOKO_MOD_STAGE");

        // The engine cannot protect the editor's original package from an inherited log path.
        if (start.Environment.ContainsKey("KINOKO_REPLAY_DETAILS"))
            start.Environment["KINOKO_REPLAY_DETAILS"] = Path.Combine(run, "replay-details.log");

        start.Environment["KINOKO_TRACE"] = "0";
        ct.ThrowIfCancellationRequested();
        var previous = (_bridge, BranchPath, _lastCompleted, IsLive);
        _process = Process.Start(start) ?? throw new IOException("游戏进程启动失败。");
        _bridge = bridge;
        _lastInput = null;
        BranchPath = branch;
        _sequence = 0;
        IsLive = PlaybackSource is null;
        try
        {
            await WaitAsync(s => s.Completed >= 1 && s.Paused, TimeSpan.FromSeconds(30), ct);
            if (_editPlan is not null && !Supports(_editPlan.ChangesLength ? "edits-v2" : "edits-v1"))
                throw new NotSupportedException("游戏版本不支持输入重新模拟，请用新版游戏程序重新打开录制。");

            if (PlaybackSpeed != 1)
                await EngineSpeedAsync(PlaybackSpeed, ct);

            ct.ThrowIfCancellationRequested();
            // A paused startup acknowledgement can outlive the child that wrote it.
            RequireRunning();
        }
        catch
        {
            await DisposeAsync();
            // A failed restart must not replace the retained branch with a partial first frame.
            if (previous.BranchPath.Length > 0)
                (_bridge, BranchPath, _lastCompleted, IsLive) = previous;

            throw;
        }
    }

    private static bool MailboxBusy(Exception error) => OperatingSystem.IsWindows()
                                                        && (error.HResult & 0xffff) is 5 or 32 or 33;

    private static T ReadShared<T>(string path, Func<FileStream, T> read)
    {
        // Windows can reject opens while a shared file is delete-pending.
        // Retry only the known access/sharing errors, for at most 30 ms;
        // persistent ACL failures and unrelated I/O errors still reach the caller.
        for (var attempt = 0;; attempt++)
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return read(stream);
            }
            catch (IOException ex) when (attempt < 15 && MailboxBusy(ex))
            {
                Thread.Sleep(2);
            }
            catch (UnauthorizedAccessException ex) when (attempt < 15 && MailboxBusy(ex))
            {
                Thread.Sleep(2);
            }
    }

    private static string ReadText(string path) => ReadShared(path, static stream =>
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        return reader.ReadToEnd();
    });

    public SessionState? ReadState()
    {
        if (_bridge.Length is 0)
            return null;

        if (File.Exists(Path.Combine(_bridge, "error.txt")))
            throw new InvalidDataException(ReadText(Path.Combine(_bridge, "error.txt")));

        try
        {
            var words = ReadText(Path.Combine(_bridge, "state.txt"))
                .Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
            if (words is not ["KTAS1", _, _, _, _] ||
                !long.TryParse(words[1], out var sequence) || sequence < 0 ||
                !long.TryParse(words[2], out var completed) || completed is < 0 or > Replay.MaxFrames ||
                !long.TryParse(words[3], out var total) || total is < 0 or > Replay.MaxFrames)
                return null;

            // The engine publishes failure independently when it cannot write error.txt.
            if (words[4] == "failed")
                throw new InvalidDataException("引擎运行失败，未收到错误详情。");

            _lastCompleted = completed;
            return new(sequence, completed, total, words[4]);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public PreviewFrame? ReadPreview(long displayed = -1)
    {
        if (_bridge.Length is 0)
            return null;

        try
        {
            return ReadShared<PreviewFrame?>(Path.Combine(_bridge, "image.rgba"), stream =>
            {
                Span<byte> header = stackalloc byte[24];
                if (stream.ReadAtLeast(header, header.Length, false) != header.Length ||
                    !header[..8].SequenceEqual("KTASIMG1"u8))
                    return null;

                var count = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
                if (count == displayed || count is < 0 or > Replay.MaxFrames)
                    return null;

                var width = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
                var height = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
                if (width is <= 0 or > 4096 || height is <= 0 or > 4096 ||
                    stream.Length != header.Length + width * height * 4)
                    return null;

                var pixels = new byte[width * height * 4];
                stream.ReadExactly(pixels);
                return new(count, width, height, pixels);
            });
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task<PreviewFrame> ReadVideoFrameAsync(int frame, CancellationToken ct = default)
    {
        if (IsLive)
            throw new InvalidOperationException("视频导出必须使用独立回放会话。");

        // After exporting frame N - 1 the paused engine has completed N frames.
        // Advance that isolated session directly instead of parsing the entire replay again.
        ct.ThrowIfCancellationRequested();
        if (Silent && IsRunning && frame is > 0 and < Replay.MaxFrames &&
            ReadState() is { Phase: "paused" } state && state.Completed == frame && frame < state.Total)
            await TargetAsync(frame + 1L, ct);
        else
            await SeekAsync(frame, ct);

        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            ct.ThrowIfCancellationRequested();
            var preview = ReadPreview();
            if (preview?.Completed == frame + 1)
                return preview;

            if (preview?.Completed > frame + 1)
                throw new InvalidDataException("导出画面与逻辑帧不一致。");

            if (!IsRunning)
                throw new IOException("导出用游戏进程已退出。");

            await Task.Delay(5, ct);
        }

        throw new TimeoutException($"未取得第 {frame} 帧的画面。");
    }

    private static void Mailbox(string path, Action<Stream> write)
    {
        for (var attempt = 0;; attempt++)
            try
            {
                AtomicFile.Write(path, write);
                return;
            }
            catch (IOException) when (attempt < 12)
            {
                Thread.Sleep(2);
            }
            catch (UnauthorizedAccessException) when (attempt < 12)
            {
                Thread.Sleep(2);
            }
    }

    public void Input(uint mask)
    {
        // An explicit release on focus loss also overrides an in-flight step.
        if (_stepInput.HasValue)
            _stepInput = mask;

        _lastInput = null;
        if (!IsRunning)
            return;

        Mailbox(Path.Combine(_bridge, "input.txt"), s =>
        {
            using var w = new StreamWriter(s, leaveOpen: true);
            w.Write($"{++_inputSequence} {mask}\n");
        });
        _lastInput = (mask, Environment.TickCount64);
    }

    public void RefreshInput(uint mask)
    {
        // Keep the selected actions until the step is acknowledged. The engine expires input after one second.
        mask = _stepInput ?? mask;
        if (_lastInput is { } last && last.Mask == mask && Environment.TickCount64 - last.WrittenAt < 250)
            return;

        Input(mask);
    }

    private void RequireRunning()
    {
        if (!IsRunning)
            throw new IOException("游戏已退出，请查看会话日志。");
    }

    private async Task<SessionState> WaitAsync(Func<SessionState, bool> predicate, TimeSpan timeout,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        Exception? inputError = null;
        while (watch.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var state = ReadState();
            if (state?.Phase == "finished")
                throw new IOException("引擎已结束，操作未完成。");

            if (state is not null)
                Progress?.Invoke(state);

            if (state is not null && predicate(state))
            {
                if (inputError is not null && _lastInput is null)
                    throw new IOException("单步输入未能更新，请检查录制。", inputError);

                return state;
            }

            RequireRunning();
            if (_stepInput is { } mask)
            {
                // The command is already published. Keep waiting for its acknowledgement while retrying input.
                try
                {
                    RefreshInput(mask);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    inputError = ex;
                }
            }

            await Task.Delay(10, ct);
        }

        throw new TimeoutException("引擎未确认操作。请确认选择的是支持 KTAS1 的新版游戏程序。");
    }

    private long PublishCommand(string verb, long arg)
    {
        var id = ++_sequence;
        Mailbox(Path.Combine(_bridge, "command.txt"), s =>
        {
            using var w = new StreamWriter(s, leaveOpen: true);
            w.Write($"{id} {verb} {arg}\n");
        });
        return id;
    }

    private async Task<SessionState> SendAsync(string verb, long arg, Func<SessionState, bool> predicate,
        CancellationToken ct, TimeSpan? timeout = null)
    {
        await _commands.WaitAsync(ct);
        try
        {
            RequireRunning();
            var id = PublishCommand(verb, arg);
            return await WaitAsync(s => s.Sequence == id && predicate(s), timeout ?? TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            _commands.Release();
        }
    }

    private static GameState State(SessionState s, string id) => new(s.Completed, s.Paused, id);

    public async Task<GameState> PauseAsync(CancellationToken ct) =>
        State(await SendAsync("pause", 0, s => s.Paused, ct), _identity);

    private static void RequireFrameCapacity(long completed)
    {
        if (completed >= Replay.MaxFrames)
            throw new InvalidOperationException($"录制已达到 {Replay.MaxFrames:N0} 帧上限。");
    }

    public async Task<GameState> StepAsync(IReadOnlyList<bool> actions, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (actions.Count != Replay.ActionCount)
            throw new ArgumentException($"{Replay.ActionCount} actions required");

        if (_stepInput.HasValue)
            throw new InvalidOperationException("请等待上一帧完成。");

        uint mask = 0;
        for (var i = 0; i < Replay.ActionCount; i++)
            if (actions[i])
                mask |= 1u << i;

        _stepInput = mask;
        try
        {
            Input(mask);
            var paused = await PauseAsync(ct);
            RequireFrameCapacity(paused.Frame);
            if (!IsLive && paused.Frame >= PlaybackFrames)
                throw new InvalidOperationException("录制已到末尾，请接管或重新定位。");

            ct.ThrowIfCancellationRequested();
            RefreshInput(mask);
            var target = paused.Frame + 1;
            return State(await SendAsync("target", target,
                state => state.Completed >= target && state.Paused, ct), _identity);
        }
        finally
        {
            _stepInput = null;
        }
    }

    private async Task EngineSpeedAsync(double speed, CancellationToken ct)
    {
        if (speed is not (0.25 or 0.5 or 0.75 or 1 or 2 or 4))
            throw new ArgumentOutOfRangeException(nameof(speed));

        if (!Supports("pacing-v1"))
            throw new NotSupportedException("游戏版本不支持倍速，请更新游戏程序并重新打开录制。");

        if (speed == 0.75 && !Supports("pacing-075-v1"))
            throw new NotSupportedException("游戏版本不支持 0.75×，请更换新版游戏程序并重新启动会话。");

        await SendAsync("speed", (long) (speed * 100), state => true, ct);
    }

    public async Task SetSpeedAsync(double speed, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (speed != 1 || Supports("pacing-v1"))
            await EngineSpeedAsync(speed, ct);

        PlaybackSpeed = speed;
    }

    public async Task<GameState> ResumeAsync(double speed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadState() is { } current)
        {
            RequireFrameCapacity(current.Completed);
            if (!IsLive && current.Completed >= current.Total)
                throw new InvalidOperationException("录制已到末尾，请接管或重新定位。");
        }

        await SetSpeedAsync(speed, ct);
        // Playback or live recording can hit its limit before the first poll.
        return State(await SendAsync("run", 0,
            s => s.Phase is "playing" or "live" || s.Phase == "paused" && s.Completed == s.Total ||
                 s is { Phase: "live-paused", Completed: Replay.MaxFrames }, ct), _identity);
    }

    public async Task SeekAsync(long frame, CancellationToken ct = default)
    {
        if (frame is < 0 or >= Replay.MaxFrames)
            throw new ArgumentOutOfRangeException(nameof(frame));

        if (IsLive)
        {
            // Validate against the acknowledged prefix before finalizing a live recording.
            var boundary = await PauseAsync(ct);
            if (frame >= boundary.Frame)
                throw new ArgumentOutOfRangeException(nameof(frame));

            await SealPausedRecordingAsync(ct);
        }

        if (PlaybackSource is null)
            throw new InvalidOperationException("尚无录制内容。");

        var target = frame + 1;
        if (target > PlaybackFrames)
            throw new ArgumentOutOfRangeException(nameof(frame));

        VerifyPlaybackSource();
        var paused = await PauseAsync(ct);
        if (paused.Frame > target)
        {
            await StopAsync(ct);
            await StartAsync(ct);
        }

        await TargetAsync(target, ct);
    }

    private async Task TargetAsync(long target, CancellationToken ct)
    {
        var fast = Supports("seek-fast-v1");
        var accelerated = !fast && Supports("pacing-v1");
        try
        {
            if (accelerated)
                await EngineSpeedAsync(4, ct);

            await SendAsync(fast ? "seek" : "target", target, s => s.Completed == target && s.Paused, ct,
                TimeSpan.FromMinutes(30));
        }
        catch (OperationCanceledException)
        {
            if (IsRunning)
                await PauseAsync(CancellationToken.None);

            throw;
        }
        finally
        {
            if (accelerated && IsRunning)
                await EngineSpeedAsync(PlaybackSpeed, CancellationToken.None);
        }

        // The final progress callback can cancel before the verified session is handed back.
        ct.ThrowIfCancellationRequested();
    }

    private async Task SealPausedRecordingAsync(CancellationToken ct)
    {
        var recorded = await FinishRecordingAsync(ct);
        LastRecoveryPath = BranchPath;
        SetPlaybackSource(BranchPath, recorded);
        await StartAsync(ct);
    }

    public async Task SwitchToPlaybackAsync(CancellationToken ct = default)
    {
        if (!IsLive)
            return;

        var paused = await PauseAsync(ct);
        await SealPausedRecordingAsync(ct);
        await SeekAsync(Math.Max(0, paused.Frame - 1), ct);
    }

    public async Task ReplayAllAsync(CancellationToken ct = default)
    {
        await SeekAsync(0, ct);
        if (PlaybackFrames > 1)
            await ResumeAsync(PlaybackSpeed, ct);
    }

    public async Task<long> TakeoverAsync(CancellationToken ct = default)
    {
        if (IsLive)
            return _lastCompleted;

        var paused = await PauseAsync(ct);
        ct.ThrowIfCancellationRequested();
        RequireFrameCapacity(paused.Frame);
        // Taking over is irreversible in the engine. Keep the previous playback restorable.
        VerifyPlaybackSource();
        VerifyInitialFiles(InitialFiles(Path.Combine(_root, "initial")));
        ct.ThrowIfCancellationRequested();

        // Once takeover begins, wait for the live boundary so capture uses the correct branch.
        Input(0);
        var boundary = await SendAsync("takeover", 0, state =>
        {
            // A local step in the external window can finish the last frame after our pause.
            if (state.Phase == "paused")
                RequireFrameCapacity(state.Completed);

            return state.Phase == "live-paused";
        }, CancellationToken.None);
        IsLive = true;
        return boundary.Completed;
    }

    public Replay ReadPlaybackSource()
    {
        var path = PlaybackSource ?? throw new InvalidOperationException("尚无录制来源。");
        // Reuse the editor's immutable replay without keeping it alive after the project is released.
        if (_playback?.TryGetTarget(out var existing) == true)
        {
            VerifyPlaybackSource();
            return existing;
        }

        using var stream = File.OpenRead(path);
        var source = Replay.ReadRaw(stream);
        VerifyPlaybackSource(source);
        _playback = new(source);
        return source;
    }

    public async Task<Replay> CaptureRecordingAsync(CancellationToken ct = default)
    {
        if (IsRunning)
            await PauseAsync(ct);

        ct.ThrowIfCancellationRequested();
        if (!IsLive)
            return ReadPlaybackSource();

        if (!IsRunning)
            return LoadRecording(BranchPath);

        if (!Supports("snapshot-v1"))
            throw new NotSupportedException("此游戏版本不支持保持进程保存，请更换新版游戏程序。");

        var acknowledged = await SendAsync("snapshot", 0, state => state.Phase == "live-paused", ct);
        var saved = LoadRecording(Path.Combine(_bridge, "recording.krec"));
        if (saved.Count != acknowledged.Completed)
            throw new InvalidDataException("保存副本与引擎帧边界不一致。");

        return saved;
    }

    public async Task<bool> FocusGameAsync(CancellationToken ct = default)
    {
        if (!ExternalWindow || !Supports("focus-v1"))
            return false;

        await SendAsync("focus", 0, state => true, ct);
        return true;
    }

    public bool TakeRecordingToggleRequest()
    {
        if (!ExternalWindow || !IsRunning)
            return false;

        var requests = Directory.EnumerateFiles(_bridge, "shortcut-*.txt")
            .Select(path => (Path: path,
                Id: long.TryParse(Path.GetFileNameWithoutExtension(path).AsSpan(9), out var id) ? id : 0))
            .Where(item => item.Id > 0).OrderBy(item => item.Id);
        foreach (var request in requests)
        {
            try
            {
                var words = ReadText(request.Path)
                    .Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
                if (words is not ["KTASKEY1", _, _] ||
                    words[1] != request.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                    words[2] != "toggle-recording")
                    throw new InvalidDataException("游戏快捷键请求无效。");

                File.Delete(request.Path);
                _recordingToggleRequests.Enqueue(request.Id);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (_recordingToggleRequests.Count > 0 &&
                                       ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Deliver earlier requests first. The failing file stays in place for the next poll.
                break;
            }
        }

        return _recordingToggleRequests.TryDequeue(out _);
    }

    public async Task<string> StopAsync(CancellationToken ct = default)
    {
        await StopAndReadBranchAsync(ct);
        return BranchPath;
    }

    public async Task<Replay> FinishRecordingAsync(CancellationToken ct = default)
    {
        var branch = await StopAndReadBranchAsync(ct);
        // A playback branch only contains the played prefix. Keep the complete source instead.
        return IsLive || _editPlan is not null ? branch ?? LoadRecording(BranchPath) : ReadPlaybackSource();
    }

    private async Task<Replay?> StopAndReadBranchAsync(CancellationToken ct)
    {
        // Stop shares command.txt with stepping and seeking. Nothing may replace it before exit.
        if (!await _commands.WaitAsync(TimeSpan.FromSeconds(15), ct))
            throw new TimeoutException("上一条引擎命令尚未完成，请取消操作后重试。");

        try
        {
            // Once stop is published, the child must finish writing the recording.
            ct.ThrowIfCancellationRequested();
            return await StopProcessAsync();
        }
        finally
        {
            _commands.Release();
        }
    }

    private async Task<Replay?> StopProcessAsync()
    {
        if (_process is null)
            return null;

        // A failed command write must leave the running process available for a retry.
        if (!_process.HasExited)
            _ = PublishCommand("stop", 0);

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            _process.Kill(true);
            await _process.WaitForExitAsync();
            throw new IOException("游戏未正常结束，录制文件可能未完成。");
        }
        finally
        {
            _process.Dispose();
            _process = null;
        }

        return LoadRecording(BranchPath);
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is null)
            return;

        try
        {
            await StopAsync();
        }
        catch
        {
            if (_process is not null)
            {
                if (!_process.HasExited)
                    _process.Kill(true);

                _process.Dispose();
                _process = null;
            }
        }
    }
}
