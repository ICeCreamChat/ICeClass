using System.Globalization;
using System.Text.Json;
using ICeClass.VideoBooth.Transport;

namespace ICeClass.VideoBooth;

internal static class ProtocolValidation
{
    internal const long MaximumSafeInteger = 9007199254740991;

    internal static string? PhoneSummary(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        var eventName = Choice("event", "periodic", "stop", "phone-off", "source-switch", "disconnect", "close");
        if (eventName is null) return null;
        var route = Choice("route", "lan", "wan", "relay") ?? "-";
        var limit = Choice("qualityLimitationReason", "none", "bandwidth", "cpu", "other") ?? "-";
        var width = Number("width", 1, 16384, integer: true);
        var height = Number("height", 1, 16384, integer: true);
        var resolution = width != "-" && height != "-" ? width + "x" + height : "-";
        var availKbps = Number("availKbps", 0, 1e9);
        var recoveries = Number("recoveries", 0, int.MaxValue, integer: true);
        return $"VideoBooth phone {eventName} route={route} resolution={resolution} " +
            $"fpsAvg={Number("averageFps", 0, 1000)} fpsMin={Number("minimumFps", 0, 1000)} " +
            $"sourceFps={Number("sourceFps", 0, 1000)} senderFps={Number("senderFps", 0, 1000)} mbps={Number("mbps", 0, 10000)} " +
            $"freezes={Number("freezeCount", 0, int.MaxValue, integer: true)} freezeSeconds={Number("totalFreezesDuration", 0, 1e9)} limit={limit}" +
            (availKbps == "-" ? "" : $" availKbps={availKbps}") + (recoveries == "-" ? "" : $" recoveries={recoveries}");

        string? Choice(string name, params string[] allowed)
        {
            if (!payload.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
            var text = value.GetString();
            return allowed.Contains(text, StringComparer.Ordinal) ? text : null;
        }

        string Number(string name, double minimum, double maximum, bool integer = false) =>
            payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
            number >= minimum && number <= maximum && (!integer || Math.Truncate(number) == number)
                ? number.ToString(integer ? "0" : "0.###", CultureInfo.InvariantCulture) : "-";
    }

    internal static long Integer(JsonElement value, long minimum = 0, long maximum = MaximumSafeInteger)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number)
            || decimal.Truncate(number) != number || number < minimum || number > maximum)
            throw new InvalidDataException("展台数字信息无效。");
        return checked((long)number);
    }

    internal static Dictionary<string, object?> EventPayload(string type, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException("展台事件信息无效。");
        if (type == "review_requested") ReviewFrameContext.CheckRequest(payload);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in payload.EnumerateObject())
        {
            object value = property.Name switch
            {
                "generation" or "capturedAt" or "workItemId" => Integer(property.Value),
                "heldAnswer" when type == "review_requested" => new {
                    capturedAt = Integer(property.Value.GetProperty("capturedAt"), 1),
                    selectedAt = Integer(property.Value.GetProperty("selectedAt"), 1) },
                _ => property.Value.Clone()
            };
            if (!values.TryAdd(property.Name, value))
                throw new InvalidDataException("展台事件字段重复。");
        }
        if (type != "open_workshop" && !values.ContainsKey("generation")) throw new InvalidDataException("展台事件缺少代次。");
        if (type == "compare_review_requested" && (values.Count != 1 || values["generation"] is not long generation || generation <= 0))
            throw new InvalidDataException("对照点评事件无效。");
        return values;
    }

    internal static object Frame(JsonElement frame)
    {
        var context = ReviewFrameContext.Parse(frame);
        var hasProcess = frame.TryGetProperty("process", out var process);
        var data = frame.GetProperty("dataUrl").GetString();
        if (data is null || !data.StartsWith("data:image/png;base64,", StringComparison.Ordinal) || data.Length > 2800000)
            throw new InvalidDataException("固定画面信息无效或过大。");
        var rotation = Integer(frame.GetProperty("rotation"), 0, 270);
        if (rotation % 90 != 0) throw new InvalidDataException("固定画面方向无效。");
        var capturedAt = Integer(frame.GetProperty("capturedAt"), 1);
        var result = new Dictionary<string, object>
        {
            ["dataUrl"] = data, ["width"] = Integer(frame.GetProperty("width"), 1, 1920), ["height"] = Integer(frame.GetProperty("height"), 1, 1920),
            ["capturedAt"] = capturedAt, ["rotation"] = rotation,
            ["mirrored"] = frame.GetProperty("mirrored").GetBoolean(), ["generation"] = Integer(frame.GetProperty("generation"))
        };
        if (hasProcess)
        {
            result["process"] = WritingProcess.Parse(process, capturedAt);
        }
        if (hasProcess || frame.TryGetProperty("processEpoch", out _))
            result["processEpoch"] = WritingProcess.ReadInteger(frame, "processEpoch");
        context.AddTo(result, supported: true);
        return result;
    }
}
