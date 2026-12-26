using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KinokoTAS.Core;

public sealed record RecordingManifest(int Version, Dictionary<string, string> Sha256, FrameBookmark[] Bookmarks);

[JsonSourceGenerationOptions(WriteIndented = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SessionMetadata))]
[JsonSerializable(typeof(ProjectManifest))]
[JsonSerializable(typeof(RecordingManifest))]
[JsonSerializable(typeof(FrameBookmark[]))]
public partial class RecordingJsonContext : JsonSerializerContext;

// A draft can have a million frames. Track the two required fields without per-frame allocations.
internal sealed class FrameIntentConverter : JsonConverter<FrameIntent>
{
    public override FrameIntent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("草稿帧格式无效。");

        int? source = null;
        uint? mask = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("SourceFrame"u8))
            {
                if (source.HasValue || !reader.Read())
                    throw new JsonException("草稿来源帧重复或缺失。");

                source = reader.GetInt32();
            }
            else if (reader.ValueTextEquals("Mask"u8))
            {
                if (mask.HasValue || !reader.Read())
                    throw new JsonException("草稿按键掩码重复或缺失。");

                mask = reader.GetUInt32();
            }
            else
                reader.Skip();
        }

        if (reader.TokenType != JsonTokenType.EndObject || source is null || mask is null)
            throw new JsonException("草稿帧缺少来源或按键掩码。");

        return new(source.Value, mask.Value);
    }

    public override void Write(Utf8JsonWriter writer, FrameIntent value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("SourceFrame"u8, value.SourceFrame);
        writer.WriteNumber("Mask"u8, value.Mask);
        writer.WriteEndObject();
    }
}
