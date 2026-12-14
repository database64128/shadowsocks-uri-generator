using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Outline
{
    /// <summary>Serializes and deserializes <see cref="DateTimeOffset"/> values as Unix time in milliseconds.</summary>
    public class DateTimeOffsetUnixTimeMillisecondsConverter : JsonConverter<DateTimeOffset>
    {
        /// <inheritdoc />
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64());

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value.ToUnixTimeMilliseconds());
    }
}
