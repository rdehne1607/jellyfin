using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Api.Scim;

/// <summary>A SCIM role or direct member reference.</summary>
[JsonConverter(typeof(ScimValue.Converter))]
public sealed record ScimValue(string Value, string? Type = null)
{
    internal static bool IsValid(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl);

    internal static bool IsUser(ScimValue? member)
        => IsValid(member?.Value) && (member!.Type is null || member.Type.Equals("User", StringComparison.OrdinalIgnoreCase));

    // Accept simple string arrays from clients that omit the complex SCIM wrapper.
    internal sealed class Converter : JsonConverter<ScimValue>
    {
        public override ScimValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return new ScimValue(reader.GetString()!);
            }

            var item = JsonSerializer.Deserialize<ComplexValue>(ref reader, options);
            return new ScimValue(item?.Value ?? throw new JsonException("Expected a SCIM value."), item.Type);
        }

        public override void Write(Utf8JsonWriter writer, ScimValue value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, new ComplexValue(value.Value, value.Type), options);

        private sealed record ComplexValue([property: JsonPropertyName("value")] string? Value, [property: JsonPropertyName("type")] string? Type);
    }
}
