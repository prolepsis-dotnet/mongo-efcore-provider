using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// Checks, before anything is timed, that the hand-written code and the EF query return the same data, and not only as many rows.
internal static class SameData
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // Writes a reference where an object is reached again, so that a navigation that only one of the two sets is a difference.
        ReferenceHandler = ReferenceHandler.Preserve,
        Converters = { new ObjectIdConverter() }
    };

    // Returns what is different, or null. The order of the rows counts only where the query sets one.
    public static string? Difference<T>(T handWritten, T ef, bool ordered)
    {
        var (left, right) = (Rows(handWritten), Rows(ef));
        if (left.Count != right.Count)
        {
            return $"hand-written has {left.Count} rows, EF has {right.Count}";
        }

        if (left.Count == 0)
        {
            return "both return no rows, so there is nothing to measure";
        }

        if (!ordered)
        {
            left.Sort(StringComparer.Ordinal);
            right.Sort(StringComparer.Ordinal);
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return $"row {i} is {Short(left[i])} hand-written and {Short(right[i])} with EF";
            }
        }

        return null;
    }

    // The same text for the same data, also from the program that runs on the official driver. Null for no rows, which would measure nothing.
    public static string? Hash<T>(T result, bool ordered)
    {
        var rows = Rows(result);
        if (!ordered)
        {
            rows.Sort(StringComparer.Ordinal);
        }

        return rows.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows))));
    }

    public static void Check<T>(string name, T handWritten, T ef, bool ordered = false)
    {
        if (Difference(handWritten, ef, ordered) is { } difference)
        {
            throw new InvalidOperationException($"{name}: {difference}.");
        }
    }

    private static List<string> Rows<T>(T result)
        => result is System.Collections.IEnumerable rows and not string
            ? rows.Cast<object?>().Select(r => JsonSerializer.Serialize(r, Options)).ToList()
            : [JsonSerializer.Serialize(result, Options)];

    private static string Short(string row) => row.Length <= 300 ? row : row[..300] + "...";

    private sealed class ObjectIdConverter : JsonConverter<ObjectId>
    {
        public override ObjectId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => ObjectId.Parse(reader.GetString());

        public override void Write(Utf8JsonWriter writer, ObjectId value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }
}
