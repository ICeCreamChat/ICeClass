using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICeClass.VideoBooth.Transport;

internal sealed record WritingProcess(
    [property: JsonPropertyName("durationMs")] int DurationMs,
    [property: JsonPropertyName("frames")] WritingProcess.Frame[] Frames,
    [property: JsonPropertyName("pauses")] WritingProcess.Pause[] Pauses)
{
    internal const int WindowMs = 300_000;
    internal const long MaxTimestamp = 9007199254740991;
    internal const int MaxJpegBytes = 256 * 1024;
    private const string Jpeg = "data:image/jpeg;base64,";
    internal sealed record Frame(
        [property: JsonPropertyName("dataUrl")] string DataUrl,
        [property: JsonPropertyName("width")] int Width,
        [property: JsonPropertyName("height")] int Height,
        [property: JsonPropertyName("capturedAt")] long CapturedAt);
    internal sealed record Pause(
        [property: JsonPropertyName("startMs")] int StartMs,
        [property: JsonPropertyName("endMs")] int EndMs);

    internal static WritingProcess Parse(JsonElement process, long answerAt)
    {
        RequireFields(process, "durationMs", "frames", "pauses");
        var duration = (int)ReadInteger(process, "durationMs", 8000, WindowMs);
        if (answerAt <= duration || answerAt > MaxTimestamp) throw Invalid();
        var images = process.GetProperty("frames");
        if (images.ValueKind != JsonValueKind.Array || images.GetArrayLength() is < 1 or > 5) throw Invalid();
        var previous = answerAt - duration - 1;
        var frames = new List<Frame>(images.GetArrayLength());
        foreach (var frame in images.EnumerateArray())
        {
            RequireFields(frame, "dataUrl", "width", "height", "capturedAt");
            var width = (int)ReadInteger(frame, "width", 1, 1280);
            var height = (int)ReadInteger(frame, "height", 1, 1280);
            var capturedAt = ReadInteger(frame, "capturedAt", previous + 1, answerAt - 1);
            var data = frame.GetProperty("dataUrl");
            if (data.ValueKind != JsonValueKind.String || data.GetString() is not { } url ||
                !url.StartsWith(Jpeg, StringComparison.Ordinal) || url.Length > Jpeg.Length + 4 * ((MaxJpegBytes + 2) / 3)) throw Invalid();
            var encoded = url.AsSpan(Jpeg.Length);
            if (encoded.IndexOfAny(" \r\n\t") >= 0 || !Base64.IsValid(encoded, out var length) || length is < 16 or > MaxJpegBytes)
                throw Invalid();
            var jpeg = new byte[length];
            if (!Convert.TryFromBase64Chars(encoded, jpeg, out var written) || written != length || !HasJpegSize(jpeg, width, height))
                throw Invalid();
            frames.Add(new(url, width, height, capturedAt));
            previous = capturedAt;
        }
        var intervals = process.GetProperty("pauses");
        if (intervals.ValueKind != JsonValueKind.Array || intervals.GetArrayLength() > 5) throw Invalid();
        var pauses = new List<Pause>(intervals.GetArrayLength());
        previous = 0;
        foreach (var pause in intervals.EnumerateArray())
        {
            RequireFields(pause, "startMs", "endMs");
            var start = (int)ReadInteger(pause, "startMs", previous, duration - 8000);
            var end = (int)ReadInteger(pause, "endMs", start + 8000, duration);
            pauses.Add(new(start, end));
            previous = end;
        }
        return new(duration, frames.ToArray(), pauses.ToArray());
    }

    private static bool HasJpegSize(ReadOnlySpan<byte> jpeg, int width, int height)
    {
        if (jpeg[0] != 0xff || jpeg[1] != 0xd8 || jpeg[^2] != 0xff || jpeg[^1] != 0xd9) return false;
        var sizeSeen = false;
        for (var offset = 2; offset < jpeg.Length - 4;)
        {
            if (jpeg[offset++] != 0xff) return false;
            while (offset < jpeg.Length - 3 && jpeg[offset] == 0xff) offset++;
            var marker = jpeg[offset++];
            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[offset..]);
            if (length < 2 || length > jpeg.Length - offset) return false;
            if (marker == 0xda) return sizeSeen && length >= 6 && offset + length < jpeg.Length - 2;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (sizeSeen || marker is not (0xc0 or 0xc1 or 0xc2) || length < 11 || jpeg[offset + 2] != 8 ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 3)..]) != height ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 5)..]) != width ||
                    jpeg[offset + 7] is not (1 or 3) || length != 8 + 3 * jpeg[offset + 7]) return false;
                sizeSeen = true;
            }
            if (marker is < 0xc0 or 0xd8 or 0xd9 or 0x00) return false;
            offset += length;
        }
        return false;
    }

    internal static void RequireFields(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != fields.Length ||
            fields.Any(field => !value.TryGetProperty(field, out _))) throw Invalid();
    }

    internal static long ReadInteger(JsonElement value, string field, long min = 1, long max = MaxTimestamp)
    {
        // WebView2 ExecuteScriptAsync serializes large integer timestamps in exponent notation.
        if (!value.TryGetProperty(field, out var number) || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetDecimal(out var result) || decimal.Truncate(result) != result || result < min || result > max) throw Invalid();
        return checked((long)result);
    }

    private static InvalidDataException Invalid() => new("写题过程格式无效，请继续展示后重试。");
}

internal enum LessonAudioSource { Off, Hold, Local, Phone, Paused, Reset }

internal readonly record struct LessonAudioState(long Epoch, LessonAudioSource Source, bool Frozen = false)
{
    internal static LessonAudioState Parse(JsonElement payload)
    {
        var phase = payload.TryGetProperty("frozen", out var frozen);
        WritingProcess.RequireFields(payload, phase ? ["epoch", "source", "frozen"] : ["epoch", "source"]);
        if (phase && frozen.ValueKind is not (JsonValueKind.False or JsonValueKind.True)) throw new InvalidDataException("收音阶段无效。");
        var epoch = WritingProcess.ReadInteger(payload, "epoch");
        var source = payload.GetProperty("source");
        return new(epoch, (source.ValueKind == JsonValueKind.String ? source.GetString() : null) switch
        {
            "off" => LessonAudioSource.Off,
            "hold" => LessonAudioSource.Hold,
            "paused" => LessonAudioSource.Paused,
            "reset" => LessonAudioSource.Reset,
            "local" => LessonAudioSource.Local,
            "phone" => LessonAudioSource.Phone,
            _ => throw new InvalidDataException("展台收音状态无效。")
        }, phase && frozen.GetBoolean());
    }
}

internal readonly record struct LessonAudioPcm(long Epoch, long EndedAt, string Pcm)
{
    internal const int BlockBytes = 8000;
    internal static LessonAudioPcm Parse(JsonElement payload)
    {
        WritingProcess.RequireFields(payload, "epoch", "endedAt", "pcm");
        var epoch = WritingProcess.ReadInteger(payload, "epoch");
        var endedAt = WritingProcess.ReadInteger(payload, "endedAt");
        var value = payload.GetProperty("pcm");
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 10668 } pcm ||
            pcm.AsSpan().IndexOfAny(" \r\n\t") >= 0 || !Base64.IsValid(pcm, out var length) || length != BlockBytes)
            throw new InvalidDataException("展台收音数据无效。");
        return new(epoch, endedAt, pcm);
    }
}
