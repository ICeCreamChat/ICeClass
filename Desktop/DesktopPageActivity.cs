using System.Text.Json;

namespace ICeClass.Desktop;

/// <summary>Tracks media and dialog activity reported by the current WebView document.</summary>
internal sealed class DesktopPageActivity
{
    internal const string ScriptResource = "ICeClass.Desktop.update-work.js";
    private readonly HashSet<Guid> _busyFrames = [];
    internal bool Busy => _busyFrames.Count > 0;
    internal void Reset() => _busyFrames.Clear();

    internal bool TryApply(string message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "iceclass-update-work" ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var frame) ||
                !root.TryGetProperty("busy", out var busy) || busy.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            if (busy.GetBoolean()) _busyFrames.Add(frame);
            else _busyFrames.Remove(frame);
            return true;
        }
        catch (JsonException) { return false; }
    }
}
