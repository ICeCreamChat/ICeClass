using System.Buffers.Binary;
using System.Buffers.Text;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICeClass.VideoBooth.Transport;

/// <summary>Validated, in-memory additions to a single upright answer. Never sent with a review event.</summary>
internal sealed record ReviewFrameContext(ReviewFrameContext.Area? Focus, ReviewFrameContext.View[]? Comparisons,
    ReviewFrameContext.View? Detail)
{
    internal sealed record Area(
        [property: JsonPropertyName("x")] int X, [property: JsonPropertyName("y")] int Y,
        [property: JsonPropertyName("width")] int Width, [property: JsonPropertyName("height")] int Height);
    internal sealed record View(
        [property: JsonPropertyName("dataUrl")] string DataUrl,
        [property: JsonPropertyName("width")] int Width, [property: JsonPropertyName("height")] int Height);

    private const string Png = "data:image/png;base64,";
    private const string Jpeg = "data:image/jpeg;base64,";
    private const int MaxJpegBytes = 128 * 1024;
    private const int MaxPngBytes = 2 * 1024 * 1024;

    internal static void CheckRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(request.GetRawText()) > 32 * 1024)
            throw InvalidRequest();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in request.EnumerateObject())
        {
            if (!seen.Add(field.Name)) throw InvalidRequest();
            switch (field.Name)
            {
                case "generation": case "capturedAt": case "workItemId":
                    WritingProcess.ReadInteger(request, field.Name);
                    break;
                case "reviewFormat":
                    Integer(request, field.Name, 1, 2);
                    break;
                case "allowPhoneQuestion" when field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    break;
                case "heldAnswer":
                    var held = field.Value;
                    if (held.ValueKind != JsonValueKind.Object || held.EnumerateObject().Count() != 2 ||
                        WritingProcess.ReadInteger(held, "capturedAt") > WritingProcess.ReadInteger(held, "selectedAt"))
                        throw InvalidRequest();
                    break;
                default: throw InvalidRequest();
            }
        }
    }

    internal static ReviewFrameContext Parse(JsonElement frame, bool allowLegacyOrientation = false)
    {
        if (frame.ValueKind != JsonValueKind.Object) throw Invalid();
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in frame.EnumerateObject())
        {
            if (!fields.Add(field.Name) || field.Name is not ("dataUrl" or "width" or "height" or "capturedAt" or
                "rotation" or "mirrored" or "generation" or "process" or "processEpoch" or "focus" or "comparisons" or "detail"))
                throw Invalid();
        }
        if (!fields.IsSupersetOf(["dataUrl", "width", "height", "capturedAt", "generation"]) ||
            fields.Contains("process") && !fields.Contains("processEpoch")) throw Invalid();
        var hasContext = fields.Contains("focus") || fields.Contains("comparisons") || fields.Contains("detail");
        if (!allowLegacyOrientation || hasContext || fields.Contains("rotation") || fields.Contains("mirrored"))
        {
            if (Integer(frame, "rotation", 0, 270) % 90 != 0 || !frame.TryGetProperty("mirrored", out var mirrored) ||
                mirrored.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
        }

        var width = Integer(frame, "width", 1, 1920);
        var height = Integer(frame, "height", 1, 1920);
        Area? focus = null;
        if (frame.TryGetProperty("focus", out var area))
        {
            if (area.ValueKind != JsonValueKind.Object || area.EnumerateObject().Count() != 4) throw Invalid();
            // The PNG already includes rotation and mirroring. Subtraction avoids overflowing x + width.
            var x = Integer(area, "x", 0, width - 1);
            var y = Integer(area, "y", 0, height - 1);
            focus = new(x, y, Integer(area, "width", 1, width - x), Integer(area, "height", 1, height - y));
        }
        View[]? comparisons = null;
        if (frame.TryGetProperty("comparisons", out var samples))
        {
            if (samples.ValueKind != JsonValueKind.Array || samples.GetArrayLength() is < 1 or > 3) throw Invalid();
            comparisons = samples.EnumerateArray().Select(ReadView).ToArray();
        }
        var detail = frame.TryGetProperty("detail", out var enhanced) ? ReadView(enhanced) : null;
        if (comparisons is not null && (comparisons.Distinct().Count() != comparisons.Length ||
            detail is not null && comparisons.Contains(detail)))
            throw new InvalidDataException("对比作业或增强图重复，请重新选择不同的作业。");
        if (hasContext)
        {
            var bytes = Decode(frame, Png, MaxPngBytes, out _);
            if (bytes.Length < 33 || bytes[0] != 0x89 || !bytes.AsSpan(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)) != 13 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) != width ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) != height) throw Invalid();
            CheckImage(bytes, ImageFormat.Png, width, height);
        }
        return new(focus, comparisons, detail);
    }

    internal void AddTo(Dictionary<string, object> payload, bool supported)
    {
        if (!supported)
        {
            if (Focus is not null || Comparisons is not null)
                throw new InvalidOperationException("当前学校服务不支持圈选或多份作业对比，请更新学校服务后重试。");
            return;
        }
        if (Focus is not null) payload["focus"] = Focus;
        if (Comparisons is not null) payload["comparisons"] = Comparisons;
        if (Detail is not null) payload["detail"] = Detail;
    }

    private static int Integer(JsonElement value, string key, int min, int max)
    {
        if (!value.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt32(out var number) || number < min || number > max) throw Invalid();
        return number;
    }

    private static View ReadView(JsonElement view)
    {
        if (view.ValueKind != JsonValueKind.Object || view.EnumerateObject().Count() != 3) throw Invalid();
        var width = Integer(view, "width", 1, 1280);
        var height = Integer(view, "height", 1, 1280);
        var bytes = Decode(view, Jpeg, MaxJpegBytes, out var url);
        var anonymous = AnonymousJpeg(bytes, width, height);
        CheckImage(anonymous, ImageFormat.Jpeg, width, height);
        return new(ReferenceEquals(bytes, anonymous) ? url : Jpeg + Convert.ToBase64String(anonymous), width, height);
    }

    private static byte[] Decode(JsonElement value, string prefix, int maximum, out string url)
    {
        if (!value.TryGetProperty("dataUrl", out var data) || data.ValueKind != JsonValueKind.String ||
            data.GetString() is not { } text || !text.StartsWith(prefix, StringComparison.Ordinal) ||
            text.Length > prefix.Length + 4 * ((maximum + 2) / 3)) throw Invalid();
        var encoded = text.AsSpan(prefix.Length);
        if (encoded.IndexOfAny(" \r\n\t") >= 0 || !Base64.IsValid(encoded, out var length) || length < 16 || length > maximum)
            throw Invalid();
        var bytes = new byte[length];
        if (!Convert.TryFromBase64Chars(encoded, bytes, out var written) || written != length) throw Invalid();
        // Base64 decoding alone ignores nonzero padding bits. Require one spelling per image.
        Span<char> tail = stackalloc char[4];
        var remaining = length % 3;
        if (remaining > 0 &&
            (!Convert.TryToBase64Chars(bytes.AsSpan(length - remaining), tail, out _) || !tail.SequenceEqual(encoded[^4..])))
            throw Invalid();
        url = text;
        return bytes;
    }

    // Bound the decoded dimensions before invoking GDI+. Reject extra images and metadata that can identify a capture.
    private static byte[] AnonymousJpeg(byte[] source, int width, int height)
    {
        ReadOnlySpan<byte> bytes = source;
        if (bytes[0] != 0xff || bytes[1] != 0xd8) throw Invalid();
        var sized = false;
        var scanned = false;
        using var profile = new MemoryStream();
        using var cleaned = new MemoryStream();
        int parts = 0, expected = 0, keepFrom = 0;
        for (var offset = 2; offset < bytes.Length;)
        {
            var startMarker = offset;
            if (bytes[offset++] != 0xff) throw Invalid();
            while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
            if (offset >= bytes.Length) throw Invalid();
            var marker = bytes[offset++];
            if (marker == 0xd9 && scanned && offset == bytes.Length)
            {
                if (parts == 0) return source;
                var header = profile.GetBuffer().AsSpan(0, (int)profile.Length);
                if (parts != expected || header.Length < 128 || !header.Slice(36, 4).SequenceEqual("acsp"u8) ||
                    BinaryPrimitives.ReadInt32BigEndian(header) != header.Length) throw Invalid();
                cleaned.Write(bytes[keepFrom..]);
                return cleaned.ToArray();
            }
            if (marker is not (0xc0 or 0xc1 or 0xc2 or 0xc4 or 0xda or 0xdb or 0xdd or 0xe0 or 0xe2 or 0xee) ||
                bytes.Length - offset < 2) throw Invalid();
            var size = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (size < 2 || size > bytes.Length - offset) throw Invalid();
            var payload = bytes.Slice(offset + 2, size - 2);
            offset += size;
            if (marker == 0xe2)
            {
                // Canvas ICC profiles can contain dates and device descriptions. Keep only the encoded image.
                if (payload.Length <= 14 || !payload.StartsWith("ICC_PROFILE\0"u8)) throw Invalid();
                if (parts == 0) expected = payload[13];
                if (payload[13] != expected || payload[12] != ++parts || parts > expected) throw Invalid();
                profile.Write(payload[14..]);
                cleaned.Write(bytes[keepFrom..startMarker]);
                keepFrom = offset;
                continue;
            }
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (sized || payload.Length < 9 || payload[0] != 8 ||
                    BinaryPrimitives.ReadUInt16BigEndian(payload[1..]) != height ||
                    BinaryPrimitives.ReadUInt16BigEndian(payload[3..]) != width ||
                    payload[5] is not (1 or 3) || payload.Length != 6 + 3 * payload[5]) throw Invalid();
                sized = true;
            }
            if (marker == 0xe0 && (size != 16 || !payload.StartsWith("JFIF\0"u8) || !payload.EndsWith("\0\0"u8)) ||
                marker == 0xee && (size != 14 || !payload.StartsWith("Adobe"u8))) throw Invalid();
            if (marker != 0xda) continue;
            if (!sized || payload.Length < 6) throw Invalid();
            scanned = true;
            var start = offset;
            while (offset < bytes.Length - 1)
            {
                if (bytes[offset] != 0xff) { offset++; continue; }
                if (bytes[offset + 1] is not (0 or >= 0xd0 and <= 0xd7)) break;
                offset += 2;
            }
            if (offset == start) throw Invalid();
        }
        throw Invalid();
    }

    private static void CheckImage(byte[] bytes, ImageFormat format, int width, int height)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (!image.RawFormat.Equals(format) || image.Width != width || image.Height != height) throw Invalid();
        }
        catch (Exception error) when (error is ArgumentException or ExternalException)
        {
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("定格画面、圈选区域或对比图片无效，请重新定格后重试。");
    private static InvalidDataException InvalidRequest() => new("展台点评请求无效，请重新开始点评。");
}
