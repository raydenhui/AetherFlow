using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherFlow.Core.Model;

public enum WorkflowValueKind
{
    Null,
    Bool,
    Int,
    Double,
    String,
    Json
}

/// <summary>
/// Immutable cached JSON payload storing both the raw JSON string and a cloned <see cref="JsonElement"/>
/// root so repeated path lookups inside loops avoid re-parsing.
/// </summary>
public sealed class JsonValuePayload
{
    public string RawJson { get; }
    public JsonElement Root { get; }

    private JsonValuePayload(string rawJson, JsonElement root)
    {
        RawJson = rawJson;
        Root = root;
    }

    public static JsonValuePayload Parse(string rawJson, bool enforceBounds = true)
    {
        ArgumentNullException.ThrowIfNull(rawJson);

        if (enforceBounds && Encoding.UTF8.GetByteCount(rawJson) > WorkflowValue.MaxJsonValueBytes)
            throw new InvalidOperationException($"JSON value exceeds maximum size of {WorkflowValue.MaxJsonValueBytes} bytes (1 MiB).");

        var opts = new JsonDocumentOptions
        {
            MaxDepth = enforceBounds ? WorkflowValue.MaxJsonDepth + 1 : 64
        };

        using var doc = JsonDocument.Parse(rawJson, opts);
        var cloned = doc.RootElement.Clone();
        if (enforceBounds && MeasureDepth(cloned) > WorkflowValue.MaxJsonDepth)
            throw new InvalidOperationException($"JSON value exceeds maximum nesting depth of {WorkflowValue.MaxJsonDepth}.");

        return new JsonValuePayload(rawJson, cloned);
    }

    public static JsonValuePayload FromElement(JsonElement element, bool enforceBounds = true)
    {
        var raw = element.GetRawText();
        if (enforceBounds && Encoding.UTF8.GetByteCount(raw) > WorkflowValue.MaxJsonValueBytes)
            throw new InvalidOperationException($"JSON value exceeds maximum size of {WorkflowValue.MaxJsonValueBytes} bytes (1 MiB).");

        var cloned = element.Clone();
        if (enforceBounds && MeasureDepth(cloned) > WorkflowValue.MaxJsonDepth)
            throw new InvalidOperationException($"JSON value exceeds maximum nesting depth of {WorkflowValue.MaxJsonDepth}.");

        return new JsonValuePayload(raw, cloned);
    }

    public static int MeasureDepth(JsonElement element, int currentDepth = 0)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var max = currentDepth + 1;
            if (max > WorkflowValue.MaxJsonDepth)
                return max;
            foreach (var prop in element.EnumerateObject())
            {
                var d = MeasureDepth(prop.Value, currentDepth + 1);
                if (d > max) max = d;
                if (max > WorkflowValue.MaxJsonDepth)
                    return max;
            }
            return max;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var max = currentDepth + 1;
            if (max > WorkflowValue.MaxJsonDepth)
                return max;
            foreach (var item in element.EnumerateArray())
            {
                var d = MeasureDepth(item, currentDepth + 1);
                if (d > max) max = d;
                if (max > WorkflowValue.MaxJsonDepth)
                    return max;
            }
            return max;
        }

        return currentDepth;
    }
}

[JsonConverter(typeof(WorkflowValueJsonConverter))]
public readonly record struct WorkflowValue(
    WorkflowValueKind Kind,
    bool BoolValue = false,
    long IntValue = 0,
    double DoubleValue = 0,
    string? StringValue = null,
    JsonValuePayload? JsonPayload = null)
{
    public const int MaxJsonValueBytes = 1024 * 1024;
    public const int MaxJsonDepth = 32;

    public static WorkflowValue Null => new(WorkflowValueKind.Null);
    public static WorkflowValue FromBool(bool value) => new(WorkflowValueKind.Bool, BoolValue: value);
    public static WorkflowValue FromInt(long value) => new(WorkflowValueKind.Int, IntValue: value);
    public static WorkflowValue FromDouble(double value) => new(WorkflowValueKind.Double, DoubleValue: value);
    public static WorkflowValue FromString(string? value) => value is null ? Null : new(WorkflowValueKind.String, StringValue: value);

    public static WorkflowValue FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > MaxJsonValueBytes)
            throw new InvalidOperationException($"JSON value exceeds maximum size of {MaxJsonValueBytes} bytes (1 MiB).");

        if (string.IsNullOrWhiteSpace(json))
            return new(WorkflowValueKind.Json, StringValue: json);

        try
        {
            var payload = JsonValuePayload.Parse(json, enforceBounds: true);
            return new(WorkflowValueKind.Json, StringValue: payload.RawJson, JsonPayload: payload);
        }
        catch (JsonException)
        {
            // Keep backwards compatibility for raw unvalidated JSON strings constructed directly.
            return new(WorkflowValueKind.Json, StringValue: json);
        }
    }

    public static WorkflowValue FromJsonStrict(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("JSON string cannot be empty.");

        var payload = JsonValuePayload.Parse(json, enforceBounds: true);
        return payload.Root.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? new(WorkflowValueKind.Json, StringValue: payload.RawJson, JsonPayload: payload)
            : FromJsonElement(payload.Root);
    }

    public static bool TryParseJsonStrict(string json, out WorkflowValue value, out string? error)
    {
        value = Null;
        error = null;
        try
        {
            value = FromJsonStrict(json);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static WorkflowValue FromDictionary(IReadOnlyDictionary<string, WorkflowValue> dict)
    {
        ArgumentNullException.ThrowIfNull(dict);
        var json = WorkflowJson.Serialize(dict);
        return FromJson(json);
    }

    public bool TryGetJsonRoot(out JsonElement root)
    {
        if (Kind != WorkflowValueKind.Json)
        {
            root = default;
            return false;
        }

        if (JsonPayload is not null)
        {
            root = JsonPayload.Root;
            return true;
        }

        if (string.IsNullOrWhiteSpace(StringValue))
        {
            root = default;
            return false;
        }

        try
        {
            var payload = JsonValuePayload.Parse(StringValue, enforceBounds: true);
            root = payload.Root;
            return true;
        }
        catch
        {
            root = default;
            return false;
        }
    }

    public bool Equals(WorkflowValue other)
        => Kind == other.Kind
        && BoolValue == other.BoolValue
        && IntValue == other.IntValue
        && DoubleValue.Equals(other.DoubleValue)
        && string.Equals(StringValue, other.StringValue, StringComparison.Ordinal);

    public override int GetHashCode()
        => HashCode.Combine(Kind, BoolValue, IntValue, DoubleValue, StringValue);

    public bool AsBool() => Kind switch
    {
        WorkflowValueKind.Bool => BoolValue,
        WorkflowValueKind.Int => IntValue != 0,
        WorkflowValueKind.Double => Math.Abs(DoubleValue) > double.Epsilon,
        WorkflowValueKind.String => !string.IsNullOrEmpty(StringValue) && !string.Equals(StringValue, "false", StringComparison.OrdinalIgnoreCase),
        WorkflowValueKind.Json => !string.IsNullOrWhiteSpace(StringValue),
        _ => false
    };

    public long AsInt(long fallback = 0) => Kind switch
    {
        WorkflowValueKind.Int => IntValue,
        WorkflowValueKind.Double when !double.IsNaN(DoubleValue) && !double.IsInfinity(DoubleValue)
            && DoubleValue >= long.MinValue && DoubleValue < 9223372036854775808.0 => (long)DoubleValue,
        WorkflowValueKind.Bool => BoolValue ? 1 : 0,
        WorkflowValueKind.String when long.TryParse(StringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => fallback
    };

    public double AsDouble(double fallback = 0) => Kind switch
    {
        WorkflowValueKind.Double => DoubleValue,
        WorkflowValueKind.Int => IntValue,
        WorkflowValueKind.Bool => BoolValue ? 1.0 : 0.0,
        WorkflowValueKind.String when double.TryParse(StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => fallback
    };

    public string AsString() => Kind switch
    {
        WorkflowValueKind.Null => string.Empty,
        WorkflowValueKind.Bool => BoolValue ? "true" : "false",
        WorkflowValueKind.Int => IntValue.ToString(CultureInfo.InvariantCulture),
        WorkflowValueKind.Double => DoubleValue.ToString(CultureInfo.InvariantCulture),
        WorkflowValueKind.String => StringValue ?? string.Empty,
        WorkflowValueKind.Json => StringValue ?? "null",
        _ => string.Empty
    };

    public bool IsNumber => Kind is WorkflowValueKind.Int or WorkflowValueKind.Double;

    public object? ToClrObject() => Kind switch
    {
        WorkflowValueKind.Null => null,
        WorkflowValueKind.Bool => BoolValue,
        WorkflowValueKind.Int => IntValue,
        WorkflowValueKind.Double => DoubleValue,
        WorkflowValueKind.String => StringValue,
        WorkflowValueKind.Json => StringValue,
        _ => null
    };

    public static WorkflowValue FromJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => Null,
        JsonValueKind.True => FromBool(true),
        JsonValueKind.False => FromBool(false),
        JsonValueKind.Number when element.TryGetInt64(out var l) => FromInt(l),
        JsonValueKind.Number => FromDouble(element.GetDouble()),
        JsonValueKind.String => FromString(element.GetString()),
        _ => CreateCachedJson(element)
    };

    private static WorkflowValue CreateCachedJson(JsonElement element)
    {
        var payload = JsonValuePayload.FromElement(element, enforceBounds: true);
        return new WorkflowValue(WorkflowValueKind.Json, StringValue: payload.RawJson, JsonPayload: payload);
    }
}

public sealed class WorkflowValueJsonConverter : JsonConverter<WorkflowValue>
{
    public override WorkflowValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return WorkflowValue.FromJsonElement(doc.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, WorkflowValue value, JsonSerializerOptions options)
    {
        switch (value.Kind)
        {
            case WorkflowValueKind.Null:
                writer.WriteNullValue();
                break;
            case WorkflowValueKind.Bool:
                writer.WriteBooleanValue(value.BoolValue);
                break;
            case WorkflowValueKind.Int:
                writer.WriteNumberValue(value.IntValue);
                break;
            case WorkflowValueKind.Double:
                if (double.IsNaN(value.DoubleValue) || double.IsInfinity(value.DoubleValue))
                    writer.WriteNullValue();
                else
                    writer.WriteNumberValue(value.DoubleValue);
                break;
            case WorkflowValueKind.String:
                writer.WriteStringValue(value.StringValue);
                break;
            case WorkflowValueKind.Json:
                if (value.JsonPayload is not null)
                {
                    value.JsonPayload.Root.WriteTo(writer);
                }
                else if (string.IsNullOrWhiteSpace(value.StringValue))
                {
                    writer.WriteNullValue();
                }
                else
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(value.StringValue);
                        doc.RootElement.WriteTo(writer);
                    }
                    catch (JsonException)
                    {
                        writer.WriteStringValue(value.StringValue);
                    }
                }
                break;
        }
    }
}
