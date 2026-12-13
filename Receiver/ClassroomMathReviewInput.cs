using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ICeClass.VideoBooth.Transport;

namespace ICeClass.Receiver;

internal sealed record ClassroomMathSpeech(int DurationMs, ClassroomMathTranscript[] Segments, bool Truncated);

internal sealed record ClassroomMathTranscript(int OffsetMs, string Text, bool Frozen = false)
{
    internal object Payload() => new { offsetMs = OffsetMs, text = Text };
}

internal sealed record ClassroomMathAnswer(ClassroomMathImage Image, WritingProcess? Process, long ProcessEpoch)
{
    internal static ClassroomMathAnswer FromPayload(JsonElement payload)
    {
        var image = ClassroomMathImage.FromPayload(payload);
        if (!payload.TryGetProperty("process", out var process))
        {
            return new(image, null, payload.TryGetProperty("processEpoch", out _) ? WritingProcess.ReadInteger(payload, "processEpoch") : 0);
        }
        return new(image, WritingProcess.Parse(process, image.CapturedAt), WritingProcess.ReadInteger(payload, "processEpoch"));
    }
}

internal readonly record struct ClassroomMathHeldAnswer(long CapturedAt, long SelectedAt)
{
    internal const int SelectionWindowMs = 2000;
    internal const long MaximumTimestamp = 9007199254740991;

    internal static ClassroomMathHeldAnswer? FromRequest(JsonElement? request)
    {
        if (request is null || !request.Value.TryGetProperty("heldAnswer", out var held)) return null;
        if (held.ValueKind != JsonValueKind.Object || held.EnumerateObject().Count() != 2 ||
            !ReadTimestamp(held, "capturedAt", out var capturedAt) || !ReadTimestamp(held, "selectedAt", out var selectedAt) ||
            capturedAt > selectedAt)
            throw new InvalidDataException("展台未能确认本次定格作答，请重新定格后点评。");
        return new ClassroomMathHeldAnswer(capturedAt, selectedAt);
    }

    private static bool ReadTimestamp(JsonElement source, string name, out long timestamp)
    {
        timestamp = 0;
        return source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out timestamp) && timestamp is > 0 and <= MaximumTimestamp;
    }

    internal void RequireRecentSelection(long now)
    {
        if (now < SelectedAt || now - SelectedAt > SelectionWindowMs)
            throw new InvalidOperationException("定格作答未能及时绑定当前题目，请确认放映页后重新点评。");
    }
}

internal sealed record ClassroomMathImage(string DataUrl, int Width, int Height, long CapturedAt)
{
    internal const string DataUrlPrefix = "data:image/png;base64,";
    internal const int MaxPngBytes = 2 * 1024 * 1024;
    internal const int MaxDataUrlLength = 22 + 4 * ((MaxPngBytes + 2) / 3);
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static ClassroomMathImage FromPayload(JsonElement payload)
    {
        try
        {
            return Validate(new(payload.GetProperty("dataUrl").GetString() ?? "", payload.GetProperty("width").GetInt32(),
                payload.GetProperty("height").GetInt32(), payload.GetProperty("capturedAt").GetInt64()));
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new InvalidDataException("视频展台返回的画面无效，请继续展示后重试。"); }
    }

    internal static ClassroomMathImage FromPayload(JsonObject payload) => Validate(new(payload["dataUrl"]?.GetValue<string>() ?? "",
        payload["width"]?.GetValue<int>() ?? 0, payload["height"]?.GetValue<int>() ?? 0, payload["capturedAt"]?.GetValue<long>() ?? 0));

    private static ClassroomMathImage Validate(ClassroomMathImage image)
    {
        if (!image.DataUrl.StartsWith(DataUrlPrefix, StringComparison.Ordinal) || image.DataUrl.Length > MaxDataUrlLength ||
            image.Width is < 1 or > 1920 || image.Height is < 1 or > 1920 ||
            image.CapturedAt is <= 0 or > ClassroomMathHeldAnswer.MaximumTimestamp)
            throw new InvalidDataException("本次画面不符合点评要求，请调整展示范围后重试。");
        var base64 = image.DataUrl.AsSpan(DataUrlPrefix.Length);
        Span<byte> header = stackalloc byte[24];
        if (base64.IndexOfAny(" \r\n\t") >= 0 || !Base64.IsValid(base64, out var length) || length is < 24 or > MaxPngBytes ||
            !Convert.TryFromBase64Chars(base64[..32], header, out var written) || written != header.Length ||
            !header[..8].SequenceEqual(PngSignature))
            throw new InvalidDataException("本次画面不是有效的 PNG 图片。");
        if (BinaryPrimitives.ReadInt32BigEndian(header[16..20]) != image.Width || BinaryPrimitives.ReadInt32BigEndian(header[20..24]) != image.Height)
            throw new InvalidDataException("画面尺寸与原图不符，请重新点评。");
        return image;
    }

    internal byte[] Bytes()
    {
        var base64 = DataUrl.AsSpan(DataUrlPrefix.Length);
        var padding = base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
        var bytes = new byte[base64.Length / 4 * 3 - padding];
        if (!Convert.TryFromBase64Chars(base64, bytes, out var written) || written != bytes.Length)
            throw new InvalidDataException("本次画面不是有效的 PNG 图片。");
        return bytes;
    }
    internal object Payload() => new { dataUrl = DataUrl, width = Width, height = Height, capturedAt = CapturedAt };
    internal static void ValidatePair(ClassroomMathImage question, ClassroomMathImage answer, long now, ClassroomMathHeldAnswer? held)
    {
        var answerTime = answer.CapturedAt;
        if (held is { } selected)
        {
            if (answer.CapturedAt != selected.CapturedAt || answer.CapturedAt > selected.SelectedAt)
                throw new InvalidDataException("定格作答已变化，请重新定格后点评。");
            selected.RequireRecentSelection(question.CapturedAt);
            answerTime = selected.SelectedAt;
        }
        if (Math.Abs(question.CapturedAt - answerTime) > 2000 ||
            question.CapturedAt > now + 1000 || answerTime > now + 1000 ||
            now - question.CapturedAt > 10000 || now - answerTime > 10000)
            throw new InvalidOperationException("两次取图间隔过长，请继续展示后重新点评。");
    }
}
