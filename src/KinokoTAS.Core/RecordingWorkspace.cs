using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KinokoTAS.Core;

/// <summary>Owns editor-created session files; user recordings are read-only until explicitly saved.</summary>
public sealed class RecordingWorkspace(string rootDirectory)
{
    private static readonly string[] _Resources = ["6kinoko_a.dat", "6kinoko_b.dat", "6kinoko_c.dat"];

    private string Sessions => Path.Combine(rootDirectory, "sessions");

    private string NewSessionDirectory() => Path.Combine(Sessions,
        "session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);

    public string? FindInitialDirectory(string? source, TasProject? project = null)
    {
        if (source is null)
            return null;

        // An open project's inputs and initial state must come from the same snapshot.
        RecordingPackage? package;
        if (project is not null)
            package = project.EmbeddedRecording;
        else if (Path.GetExtension(source).Equals(".ktas", StringComparison.OrdinalIgnoreCase))
            package = TasProject.Load(source).EmbeddedRecording!;
        else if (Path.GetExtension(source).Equals(".krec", StringComparison.OrdinalIgnoreCase) &&
                 RecordingPackage.IsPackage(source))
            package = RecordingPackage.Load(source);
        else
            package = null;

        if (package is not null)
        {
            var directory = Path.Combine(Sessions, "unpacked-" + Guid.NewGuid().ToString("N"), "initial");
            package.ExtractInitial(directory);
            return directory;
        }

        var parent = Directory.GetParent(source);
        foreach (var root in new[] { parent?.FullName, parent?.Parent?.FullName })
            if (root is not null && Directory.Exists(Path.Combine(root, "initial")))
                return Path.Combine(root, "initial");

        return null;
    }

    public FileGameSession CreateRecordingSession(string executable, bool externalWindow)
    {
        var initial = Path.Combine(Sessions, "empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(initial);
        var text = FileGameSession.HashFile(executable);
        foreach (var resource in _Resources)
            text += FileGameSession.HashFile(Path.Combine(Path.GetDirectoryName(executable)!, resource));

        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return new(executable, NewSessionDirectory(), null, initial, identity, externalWindow);
    }

    public FileGameSession CreatePlaybackSession(string executable, TasProject project, string initial,
        bool externalWindow)
    {
        var session = new FileGameSession(executable, NewSessionDirectory(), project.Source, initial, externalWindow);
        // Check the snapshot the child will actually use, after any confirmation dialog.
        VerifyInitial(initial, project.Source, executable, () => session.InitialSnapshot,
            project.EmbeddedRecording?.InitialSnapshot());
        return session;
    }

    public static void VerifyInitial(string initial, Replay replay, string? executable = null, string? snapshot = null) =>
        VerifyInitial(initial, replay, executable, () => FileGameSession.InitialFiles(snapshot ?? initial));

    internal static void VerifyInitial(string initial, Replay replay, string? executable,
        Func<IReadOnlyList<InitialFile>> readSnapshot, IReadOnlyList<InitialFile>? expected = null)
    {
        IReadOnlyList<InitialFile>? snapshot = null;
        IReadOnlyList<InitialFile> Snapshot() => snapshot ??= readSnapshot();
        if (expected is not null && !expected.SequenceEqual(Snapshot()))
            throw new InvalidDataException("会话初始存档或配置已更改。");

        if (new DirectoryInfo(initial).Parent is not { } root)
            return;

        void VerifyFiles(IEnumerable<InitialFile> files)
        {
            var hashes = Snapshot().ToDictionary(file => file.Path, file => file.Sha256,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var file in files)
                if (file?.Path is null || !hashes.Remove(file.Path, out var hash) || hash != file.Sha256)
                    throw new InvalidDataException("初始存档/配置校验失败。");

            if (hashes.Count != 0)
                throw new InvalidDataException("初始存档包含清单以外的文件。");
        }

        var manifest = Path.Combine(root.FullName, "session-manifest.json");
        if (File.Exists(manifest))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            if (!json.RootElement.TryGetProperty("identity", out var identity) || identity.GetString() != replay.Identity)
                throw new InvalidDataException("初始存档清单与录制身份不一致。");

            VerifyFiles(json.RootElement.GetProperty("files").EnumerateArray().Select(entry =>
                new InitialFile(entry.GetProperty("path").GetString()!, entry.GetProperty("sha256").GetString()!)));

            if (executable is not null)
            {
                foreach (var entry in json.RootElement.GetProperty("runtime").EnumerateArray())
                {
                    var name = entry.GetProperty("path").GetString()!;
                    if (name.StartsWith("6kinoko_", StringComparison.OrdinalIgnoreCase) &&
                        (Path.GetFileName(name) != name ||
                         FileGameSession.HashFile(Path.Combine(Path.GetDirectoryName(executable)!, name)) !=
                         entry.GetProperty("sha256").GetString()))
                        throw new InvalidDataException("游戏资源与录制不匹配。");
                }
            }
        }

        manifest = Path.Combine(root.FullName, "session.json");
        if (!File.Exists(manifest))
            return;

        var metadata = JsonSerializer.Deserialize(File.ReadAllText(manifest), RecordingJsonContext.Default.SessionMetadata);
        if (metadata is not { InitialFiles: not null } || metadata.Identity != replay.Identity)
            throw new InvalidDataException("分支初始存档清单无效或与录制身份不一致。");

        VerifyFiles(metadata.InitialFiles);
    }

    public Task<VideoExportResult> ExportVideoAsync(string saved, string executable, string output, int first, int last,
        string encoder, IProgress<VideoExportProgress>? progress, CancellationToken token,
        RecordingPackage? snapshot = null) => Task.Run(async () =>
    {
        // The range dialog may have been open while the file was moved or replaced.
        var package = snapshot ?? RecordingPackage.Load(saved);
        token.ThrowIfCancellationRequested();
        var root = Path.Combine(rootDirectory, "video-exports",
            "export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var initial = Path.Combine(root, "initial");
        package.ExtractInitial(initial);
        token.ThrowIfCancellationRequested();
        var session = new FileGameSession(executable, Path.Combine(root, "session"), package.Replay, initial,
            externalWindow: false, silent: true);
        VerifyInitial(initial, package.Replay, executable, () => session.InitialSnapshot, package.InitialSnapshot());
        return await VideoExporter.ExportAsync(session, encoder, output, first, last, progress, token)
            .ConfigureAwait(false);
    }, token);
}
