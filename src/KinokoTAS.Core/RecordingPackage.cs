using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace KinokoTAS.Core;

public sealed record RecordingPackage(Replay Replay, FrameBookmark[] Bookmarks, Dictionary<string, byte[]> Initial)
{
    private const int ManifestLimit = 1024 * 1024;
    private const int MaxInitialFiles = 128;
    private const int InitialFileLimit = 16 * 1024 * 1024;
    private const int InitialLimit = 64 * 1024 * 1024;
    internal const int EmbeddedLimit = Replay.MaxLength + InitialLimit + ManifestLimit;

    private static string Hash(ReadOnlyMemory<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes.Span));

    private static bool SaveName(string name) => name.Length is > 0 and < 128 && !name.Contains('/') &&
                                                 !name.Contains('\\') && !name.Contains(':') && name != "." &&
                                                 name != ".." &&
                                                 !name.StartsWith("6kinoko_", StringComparison.OrdinalIgnoreCase) &&
                                                 (name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ||
                                                  name == "input-actions.cfg");

    public static bool IsPackage(string path)
    {
        using var stream = File.OpenRead(path);
        return IsPackage(stream);
    }

    internal static bool IsPackage(FileStream stream)
    {
        var package = stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
        stream.Position = 0;
        return package;
    }

    public static RecordingPackage Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Load(stream);
    }

    internal static byte[] ReadEntry(ZipArchiveEntry entry, long limit)
    {
        if (entry.Length > limit)
            throw new InvalidDataException("录制包内容超过限制。");

        using var stream = entry.Open();
        var bytes = new byte[(int) entry.Length];
        if (stream.ReadAtLeast(bytes, bytes.Length, false) != bytes.Length || stream.ReadByte() != -1)
            throw new InvalidDataException("录制包条目长度不符。");

        return bytes;
    }

    public static RecordingPackage Load(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        if (zip.Entries.Count < 2 || zip.Entries.Count > MaxInitialFiles + 2 ||
            zip.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zip.Entries.Count)
            throw new InvalidDataException("录制包条目无效或重复。");

        var metadata = zip.GetEntry("recording.json") ?? throw new InvalidDataException("缺少录制包清单。");
        var json = ReadEntry(metadata, ManifestLimit);
        var manifest = JsonSerializer.Deserialize(json, RecordingJsonContext.Default.RecordingManifest)
                       ?? throw new InvalidDataException("无效清单。");
        if (manifest.Version != 1 || manifest.Sha256 is null || manifest.Bookmarks is null ||
            manifest.Sha256.Count != zip.Entries.Count - 1)
            throw new InvalidDataException("不支持的录制包版本或清单。");

        byte[]? raw = null;
        var initial = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry == metadata)
                continue;

            var isReplay = entry.FullName == "replay.krec";
            if (!isReplay && (!entry.FullName.StartsWith("initial/", StringComparison.Ordinal) ||
                              !SaveName(entry.FullName[8..])))
                throw new InvalidDataException("录制包包含无效路径。");

            var bytes = ReadEntry(entry, isReplay ? Replay.MaxLength : Math.Min(InitialFileLimit, InitialLimit - total));
            if (!manifest.Sha256.TryGetValue(entry.FullName, out var hash) || Hash(bytes) != hash)
                throw new InvalidDataException("录制包文件校验失败。");

            if (isReplay)
                raw = bytes;
            else
            {
                total += bytes.Length;
                initial.Add(entry.FullName[8..], bytes);
            }
        }

        var replay = Replay.Parse(raw ?? throw new InvalidDataException("缺少回放数据。"), copy: false);
        if (manifest.Bookmarks.Any(m =>
                m is null || m.Frame < 0 || m.Frame >= replay.Count || string.IsNullOrWhiteSpace(m.Name)))
            throw new InvalidDataException("无效书签。");

        return new(replay, manifest.Bookmarks, initial);
    }

    public static void Save(string path, Replay replay, string initial, IEnumerable<FrameBookmark> bookmarks,
        IReadOnlyList<InitialFile>? expectedInitial = null)
    {
        var package = Capture(replay, initial, bookmarks, expectedInitial);
        AtomicFile.Write(path, package.WriteTo);
    }

    public static RecordingPackage Capture(Replay replay, string initial, IEnumerable<FrameBookmark> bookmarks,
        IReadOnlyList<InitialFile>? expectedInitial = null)
    {
        var saves = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        foreach (var file in Directory.EnumerateFiles(initial))
        {
            var name = Path.GetFileName(file);
            if (!SaveName(name) || saves.ContainsKey(name))
                throw new InvalidDataException("初始存档文件名无效或重复：" + name);

            using var input = File.OpenRead(file);
            var size = input.Length;
            if (saves.Count >= MaxInitialFiles || size > InitialFileLimit || size > InitialLimit - total)
                throw new InvalidDataException("初始存档数量或大小超过限制。");

            var bytes = new byte[(int) size];
            input.ReadExactly(bytes);
            saves.Add(name, bytes);
            total += bytes.Length;
        }

        // Check the bytes being packaged, even if the session manifest has been moved or replaced.
        var package = new RecordingPackage(replay, [.. bookmarks], saves);
        RecordingWorkspace.VerifyInitial(initial, replay, null, package.InitialSnapshot, expectedInitial);
        return package;
    }

    internal InitialFile[] InitialSnapshot() => Initial.OrderBy(file => file.Key, StringComparer.Ordinal)
        .Select(file => new InitialFile(file.Key, Convert.ToHexStringLower(SHA256.HashData(file.Value)))).ToArray();

    public void WriteTo(Stream stream)
    {
        if (Initial.Count > MaxInitialFiles || Initial.Values.Sum(bytes => (long) bytes.Length) > InitialLimit ||
            Bookmarks.Any(m => m is null || m.Frame < 0 || m.Frame >= Replay.Count || string.IsNullOrWhiteSpace(m.Name)))
            throw new InvalidDataException("录制包内容无效。");

        var files = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase)
        {
            ["replay.krec"] = Replay.Bytes
        };
        foreach (var file in Initial)
        {
            if (!SaveName(file.Key) || file.Value.Length > InitialFileLimit ||
                !files.TryAdd("initial/" + file.Key, file.Value))
                throw new InvalidDataException("初始存档无效或过大。");
        }

        var manifest = new RecordingManifest(1, files.ToDictionary(f => f.Key, f => Hash(f.Value)), Bookmarks);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(manifest, RecordingJsonContext.Default.RecordingManifest);
        if (metadata.Length > ManifestLimit)
            throw new InvalidDataException("录制包清单超过大小限制。");

        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
        foreach (var file in files)
        {
            using var entry = zip.CreateEntry(file.Key, CompressionLevel.Optimal).Open();
            entry.Write(file.Value.Span);
        }

        using var json = zip.CreateEntry("recording.json", CompressionLevel.Optimal).Open();
        json.Write(metadata);
    }

    public void ExtractInitial(string directory)
    {
        if (Directory.Exists(directory))
            throw new IOException("初始存档目标已存在。");

        Directory.CreateDirectory(directory);
        foreach (var file in Initial)
            File.WriteAllBytes(Path.Combine(directory, file.Key), file.Value);
    }
}
