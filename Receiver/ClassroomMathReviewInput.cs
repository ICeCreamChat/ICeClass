using System.Text.Json;

namespace ICeClass.Receiver;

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
    internal static ClassroomMathImage FromPayload(JsonElement payload)
    {
        try
        {
            var image = new ClassroomMathImage(payload.GetProperty("dataUrl").GetString() ?? "", payload.GetProperty("width").GetInt32(),
                payload.GetProperty("height").GetInt32(), payload.GetProperty("capturedAt").GetInt64());
            if (!image.DataUrl.StartsWith("data:image/png;base64,", StringComparison.Ordinal) || image.DataUrl.Length > 2_796_230 ||
                image.Width is < 1 or > 1920 || image.Height is < 1 or > 1920 ||
                image.CapturedAt is <= 0 or > ClassroomMathHeldAnswer.MaximumTimestamp)
                throw new InvalidDataException("本次画面不符合点评要求，请调整展示范围后重试。");
            var bytes = Convert.FromBase64String(image.DataUrl[22..]);
            if (bytes.Length is < 24 or > 2 * 1024 * 1024 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidDataException("本次画面不是有效的 PNG 图片。");
            if (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)) != image.Width ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)) != image.Height)
                throw new InvalidDataException("画面尺寸与原图不符，请重新点评。");
            return image;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new InvalidDataException("视频展台返回的画面无效，请继续展示后重试。"); }
    }
    internal byte[] Bytes() => Convert.FromBase64String(DataUrl[22..]);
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
