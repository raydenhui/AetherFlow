using System.Globalization;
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

[JsonConverter(typeof(WorkflowValueJsonConverter))]
public readonly record struct WorkflowValue(
    WorkflowValueKind Kind,
    bool BoolValue = false,
    long IntValue = 0,
    double DoubleValue = 0,
    string? StringValue = null)
{
    public static WorkflowValue Null => new(WorkflowValueKind.Null);
    public static WorkflowValue FromBool(bool value) => new(WorkflowValueKind.Bool, BoolValue: value);
    public static WorkflowValue FromInt(long value) => new(WorkflowValueKind.Int, IntValue: value);
    public static WorkflowValue FromDouble(double value) => new(WorkflowValueKind.Double, DoubleValue: value);
    public static WorkflowValue FromString(string? value) => value is null ? Null : new(WorkflowValueKind.String, StringValue: value);
    public static WorkflowValue FromJson(string json) => new(WorkflowValueKind.Json, StringValue: json);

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
        _ => FromJson(element.GetRawText())
    };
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
                if (string.IsNullOrWhiteSpace(value.StringValue))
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
