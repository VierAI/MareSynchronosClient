using System.Text.Json;

namespace MareSynchronos.Interop.Meta;

/// <summary>
/// Reads the vertical heels offset from a SimpleHeels IPC payload (IpcCharacterConfig JSON).
/// Offsets are in game units (yalms); we report centimetres (x100) to match the height filter.
/// An active TempOffset wins over DefaultOffset. Non-numeric, null or non-finite values are unknown (n/a).
/// </summary>
public static class HeelsOffset
{
    public static bool TryGetOffsetCm(string? heelsData, out float offsetCm)
    {
        offsetCm = 0;
        if (string.IsNullOrWhiteSpace(heelsData)) return false;
        try
        {
            using var doc = JsonDocument.Parse(heelsData);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            // An active temp/emote offset wins over the default, when it has a finite Y.
            if (root.TryGetProperty("TempOffset", out var temp))
            {
                if (temp.ValueKind == JsonValueKind.Object)
                {
                    var y = TryFinite(temp, "Y", out var yVal);
                    if (y == NumberRead.Valid)
                    {
                        offsetCm = yVal * 100f;
                        return true;
                    }
                    if (y == NumberRead.Invalid) return false;
                }
                else if (temp.ValueKind is not JsonValueKind.Null)
                {
                    return false;
                }
            }

            if (root.TryGetProperty("DefaultOffset", out _))
            {
                var d = TryFinite(root, "DefaultOffset", out var off);
                if (d == NumberRead.Valid)
                {
                    offsetCm = off * 100f;
                    return true;
                }
                if (d == NumberRead.Invalid) return false;
            }

            // A valid empty config means no offset, not "unknown".
            offsetCm = 0;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private enum NumberRead { Missing, Valid, Invalid }

    private static NumberRead TryFinite(JsonElement obj, string name, out float value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var el)) return NumberRead.Missing;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out value) && float.IsFinite(value))
            return NumberRead.Valid;
        return NumberRead.Invalid;
    }
}
