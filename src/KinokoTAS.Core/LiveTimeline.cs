using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace KinokoTAS.Core;

// Read only complete, individually checked records; never fabricate replay footers.
public sealed class LiveTimeline
{
    private string _path = "";
    private readonly List<uint> _masks = [];

    public IReadOnlyList<uint> Masks => _masks;

    public void Read(string file, long completed)
    {
        if (_path != file)
        {
            _path = file;
            _masks.Clear();
        }

        if (!File.Exists(file))
            return;

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length < Replay.HeaderSize)
            return;

        Span<byte> header = stackalloc byte[Replay.HeaderSize];
        stream.ReadExactly(header);
        if (!header[..8].SequenceEqual("KINORPL1"u8) || BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != Replay.ActionCount)
            throw new InvalidDataException("实时录制格式错误。");

        // Read one complete prefix per refresh. The writer may still be flushing the next record.
        var records = (length - Replay.HeaderSize) / Replay.RecordSize;
        var available = Math.Min(records, Math.Min(completed, Replay.MaxFrames));
        if (available <= _masks.Count)
            return;

        _ = _masks.EnsureCapacity((int) available);
        stream.Position = Replay.HeaderSize + (long) _masks.Count * Replay.RecordSize;
        Span<byte> record = stackalloc byte[Replay.RecordSize];
        while (_masks.Count < available)
        {
            stream.ReadExactly(record);
            if (record[0] != 1 || BinaryPrimitives.ReadUInt64LittleEndian(record[1..]) != (ulong) _masks.Count ||
                Replay.Hash(record.Slice(1, 199)) != BinaryPrimitives.ReadUInt64LittleEndian(record[200..]))
                throw new InvalidDataException("实时录制帧校验失败。");

            uint mask = 0;
            for (var i = 0; i < Replay.ActionCount; i++)
                if (BinaryPrimitives.ReadInt32LittleEndian(record[(9 + i * 4)..]) > 0)
                    mask |= 1u << i;

            _masks.Add(mask);
        }
    }
}
