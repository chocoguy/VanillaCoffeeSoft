using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Model.AniTrak.DataTransfer;

/// <summary>
/// Reads a JSON value that may arrive as either a string or a number into a string.
/// </summary>
//MAL is not consistent about this. The statistics.status counts come back quoted for most
//anime ("watching": "123456") and unquoted for others ("on_hold": 1234) — both shapes were
//observed in a single seasonal sync run. With the property typed as a plain string, the
//unquoted form throws, System.Text.Json abandons the whole document, and GetMALAnimeById
//returns null.
//
//That failure is worse than it looks: the anime cannot be stored by ANY path — not the
//nightly StaleRecordSyncService, not Anime/{malId}/sync, not the batch route — so it stays
//permanently missing rather than merely losing its watch counts.
public sealed class StringOrNumberJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString();

            case JsonTokenType.Number:
                //Invariant formatting so the value round-trips through int.TryParse the same
                //way a quoted one would, whatever the server's culture.
                return reader.TryGetInt64(out var whole)
                    ? whole.ToString(CultureInfo.InvariantCulture)
                    : reader.GetDouble().ToString(CultureInfo.InvariantCulture);

            case JsonTokenType.Null:
                return null;

            default:
                //Anything else is genuinely unexpected; treat it as absent rather than
                //failing the whole record over one field.
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value == null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value);
    }
}
