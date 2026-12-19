namespace Inspector.Engine;

internal static class NativeReport
{
    internal static Dictionary<string, object?> Create(string format, Dictionary<string, object?> data,
        string status = "complete", IEnumerable<object>? warnings = null,
        Dictionary<string, bool>? capabilities = null)
    {
        var features = new Dictionary<string, bool>
        {
            ["metadata"] = data.GetValueOrDefault("metadataEntries") is not null,
            ["tensors"] = data.GetValueOrDefault("tensors") is not null,
            ["graph"] = data.GetValueOrDefault("graph") is not null,
        };
        if (capabilities is not null)
            foreach (var (key, enabled) in capabilities)
                features[key] = enabled;

        data["format"] = format;
        if (data.GetValueOrDefault("metadataEntries") is null)
            data["metadataEntries"] = Array.Empty<object>();
        data["capabilities"] = features;
        data["status"] = status;
        data["warnings"] = warnings?.ToArray() ?? [];
        return data;
    }

    internal static object Warning(string code, string message, string? path = null) =>
        path is null ? new { code, message } : new { code, message, path };
}
