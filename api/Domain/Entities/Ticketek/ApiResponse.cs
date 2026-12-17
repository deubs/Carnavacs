using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Carnavacs.Api.Domain.Entities.Ticketek
{
    /// <summary>One page of the Ticketek integration API (GET {TicketApi:BaseUrl}).</summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public class ApiResponse
    {
        public List<Ticket> Tickets { get; set; } = new();
        public int RemainingTickets { get; set; }
        public int RemainingPages { get; set; }
        public int PageLength { get; set; }
        public string? LastId { get; set; }
        public string? SelectedId { get; set; }
    }

    /// <summary>
    /// A Ticketek ticket. Numbers are accepted as JSON numbers or strings, and null/empty-string
    /// values on optional fields are treated as null instead of aborting the sync page.
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public class Ticket
    {
        public string _id { get; set; } = "";
        public string? Event { get; set; }
        [JsonConverter(typeof(FlexibleNullableIntConverter))]
        public int? Sequence { get; set; }
        [JsonConverter(typeof(FlexibleLongConverter))]
        public long Barcode { get; set; }
        [JsonConverter(typeof(FlexibleNullableDateTimeConverter))]
        public DateTime? CreatedAt { get; set; }
        public string? Dlvy_type { get; set; }
        [JsonConverter(typeof(FlexibleNullableIntConverter))]
        public int? Mjt { get; set; }
        public string? Price_type { get; set; }
        public string? Row { get; set; }
        [JsonConverter(typeof(FlexibleNullableIntConverter))]
        public int? Seat { get; set; }
        public string? Section { get; set; }
        public string? Showname { get; set; }
        /// <summary>1 = sold and valid; anything else is void.</summary>
        [JsonConverter(typeof(FlexibleIntConverter))]
        public int Status { get; set; }
        [JsonConverter(typeof(FlexibleNullableDateTimeConverter))]
        public DateTime? UpdatedAt { get; set; }
    }

    internal sealed class FlexibleNullableIntConverter : JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType == JsonTokenType.Number)
                return reader.TryGetInt32(out int n) ? n : null;
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (string.IsNullOrWhiteSpace(s))
                    return null;
                return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : null;
            }
            return null;
        }

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value.HasValue) writer.WriteNumberValue(value.Value);
            else writer.WriteNullValue();
        }
    }

    internal sealed class FlexibleIntConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int n))
                return n;
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    return parsed;
            }
            return 0;
        }

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value);
    }

    internal sealed class FlexibleLongConverter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long n))
                return n;
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                    return parsed;
            }
            return 0;
        }

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value);
    }

    internal sealed class FlexibleNullableDateTimeConverter : JsonConverter<DateTime?>
    {
        public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (string.IsNullOrWhiteSpace(s))
                    return null;
                if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
                    return dt;
            }
            return null;
        }

        public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
        {
            if (value.HasValue) writer.WriteStringValue(value.Value);
            else writer.WriteNullValue();
        }
    }
}
