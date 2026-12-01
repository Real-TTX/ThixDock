using System.Globalization;
using System.Text.Json;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// Reading Docker's JSON without failing on what a version leaves out: a missing or null property gives the default. Docker's answers are read
/// with JsonDocument (no reflection: safe to trim) and turned into the records of Models.
/// </summary>
internal static class JsonRead
{
    public static JsonElement? Prop(this JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            return value;
        }

        // Docker writes "Id", some versions "ID"; snake_case in stats
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null)
            {
                return property.Value;
            }
        }

        return null;
    }

    public static string Str(this JsonElement element, string name) => element.Prop(name) is { } value
        ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => "",
        }
        : "";

    public static long Long(this JsonElement element, string name) => element.Prop(name) is { } value
        ? value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out var number) ? number : (long)value.GetDouble(),
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        }
        : 0;

    public static int Int(this JsonElement element, string name) => (int)Math.Clamp(element.Long(name), int.MinValue, int.MaxValue);

    public static double Double(this JsonElement element, string name) => element.Prop(name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : 0;

    public static bool Bool(this JsonElement element, string name) => element.Prop(name) is { ValueKind: JsonValueKind.True };

    public static JsonElement Obj(this JsonElement element, string name) => element.Prop(name) is { ValueKind: JsonValueKind.Object } value ? value : default;

    public static IEnumerable<JsonElement> Arr(this JsonElement element, string name) =>
        element.Prop(name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    public static List<string> Strings(this JsonElement element, string name) =>
        element.Arr(name).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString() ?? "").ToList();

    public static Dictionary<string, string> Map(this JsonElement element, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.Prop(name) is { ValueKind: JsonValueKind.Object } value)
        {
            foreach (var property in value.EnumerateObject())
            {
                map[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.GetRawText();
            }
        }

        return map;
    }

    /// <summary>The names of an object's properties (ExposedPorts: {"80/tcp": {}}).</summary>
    public static List<string> Keys(this JsonElement element, string name) =>
        element.Prop(name) is { ValueKind: JsonValueKind.Object } value ? value.EnumerateObject().Select(property => property.Name).ToList() : [];

    /// <summary>A Unix time in seconds.</summary>
    public static DateTimeOffset UnixTime(this JsonElement element, string name) =>
        DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, element.Long(name)));

    /// <summary>An RFC 3339 time; null for Docker's "0001-01-01T00:00:00Z" (never).</summary>
    public static DateTimeOffset? Time(this JsonElement element, string name)
    {
        var text = element.Str(name);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && time.Year > 1 ? time : null;
    }

    /// <summary>A command as one line ("nginx -g 'daemon off;'").</summary>
    public static string CommandLine(this JsonElement element, string name) => element.Prop(name) switch
    {
        { ValueKind: JsonValueKind.Array } array => string.Join(' ', array.EnumerateArray().Select(part => Quote(part.GetString() ?? ""))),
        { ValueKind: JsonValueKind.String } text => text.GetString() ?? "",
        _ => "",
    };

    private static string Quote(string part) => part.Length == 0 || part.Any(char.IsWhiteSpace) || part.Contains('"') ? $"\"{part.Replace("\"", "\\\"")}\"" : part;
}
