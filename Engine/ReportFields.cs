using System.Globalization;
using System.Text.Json;

namespace Inspector.Engine;

public static class ReportFields
{
    public static JsonElement Field(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : default;

    public static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();

    public static string Text(this JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString() ?? ""
        : value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : value.GetRawText();

    internal static double Number(this JsonElement value)
    {
        var number = value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var numeric)
            ? numeric : double.TryParse(value.Text(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : 0;
        return double.IsFinite(number) && number > 0 ? number : 0;
    }
}
