using System.Text.Json;

namespace ForgeFleet.Supervisor;

/// <summary>
/// A parsed Pi RPC response envelope. The <see cref="Data"/> value is cloned from the record so it survives the
/// <see cref="JsonDocument"/> that produced it.
/// </summary>
internal sealed record PiRpcResponse(bool Success, string? Command, JsonElement Data, string? Error);

/// <summary>
/// The JSON shape shared by Pi's RPC request/response protocol and the <c>models.json</c> the adapter writes. Keeping
/// the serializer options and the two primitive readers in one place avoids each collaborator inventing a slightly
/// different interpretation of the same wire format. SPEC §16.7.
/// </summary>
internal static class PiRpcJson
{
    public static JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web);

    public static string? ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    public static int? ReadInteger(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var integer))
        {
            return null;
        }

        return integer;
    }

    public static bool? ReadBoolean(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(property, out var value)
            || (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False))
        {
            return null;
        }

        return value.GetBoolean();
    }
}
