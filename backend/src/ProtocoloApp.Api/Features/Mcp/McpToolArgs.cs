using System.Globalization;
using System.Text.Json;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>A rule error of a tool: a stable <see cref="Code"/> and a pt-BR message, returned as <c>isError</c>.</summary>
public sealed class McpToolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// The arguments of a tool call, read by hand so an absent argument and an explicit <c>null</c> stay different (the check-in
/// tools keep the stored value of an absent field and clear it on <c>null</c>).
/// </summary>
public sealed class McpToolArgs(IDictionary<string, JsonElement>? values)
{
    private readonly IDictionary<string, JsonElement> _values = values ?? new Dictionary<string, JsonElement>();

    /// <summary>Whether the argument was sent, <c>null</c> included.</summary>
    public bool Has(string name) => _values.ContainsKey(name);

    public string? String(string name, int maxLength = 2000)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid(name);
        var text = value.GetString()!.Trim();
        if (text.Length > maxLength)
            throw new McpToolException(Code(name), $"'{name}' tem mais de {maxLength} caracteres.");
        return text.Length == 0 ? null : text;
    }

    public int? Int(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        // Some clients send numbers as strings.
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        throw Invalid(name);
    }

    public decimal? Decimal(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString()?.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out number))
            return number;
        throw Invalid(name);
    }

    public bool? Bool(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid(name),
        };
    }

    /// <summary>A JSON object argument (a whole plan document); null when absent or <c>null</c>.</summary>
    public JsonElement? Object(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw Invalid(name);
        return value;
    }

    public IReadOnlyList<JsonElement> Objects(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.Object))
            throw Invalid(name);
        return value.EnumerateArray().ToList();
    }

    public static McpToolArgs Of(JsonElement obj)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            values[property.Name] = property.Value;
        return new McpToolArgs(values);
    }

    public static string Code(string name) => $"invalid_payload:{name}";

    private static McpToolException Invalid(string name) => new(Code(name), $"Valor inválido em '{name}'.");
}
