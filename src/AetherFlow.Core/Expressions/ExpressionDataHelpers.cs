using System.Globalization;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Expressions;

/// <summary>
/// Pure off-thread JSON, array, object, string, math, and type helpers for ExpressionEvaluator
/// and core.transform. Never touches game memory or main-thread services.
/// </summary>
public static class ExpressionDataHelpers
{
    public static bool TryInvoke(string lowerName, WorkflowValue[] args, out WorkflowValue result)
    {
        switch (lowerName)
        {
            // JSON / Objects (6)
            case "jsonparse":
                result = EvalJsonParse(args);
                return true;
            case "jsonstringify":
                result = EvalJsonStringify(args);
                return true;
            case "keys":
                result = EvalKeys(args);
                return true;
            case "values":
                result = EvalValues(args);
                return true;
            case "haskey":
                result = EvalHasKey(args);
                return true;
            case "jsonmerge":
                result = EvalJsonMerge(args);
                return true;

            // Arrays (8)
            case "first":
                result = EvalFirst(args);
                return true;
            case "last":
                result = EvalLast(args);
                return true;
            case "slice":
                result = EvalSlice(args);
                return true;
            case "pluck":
                result = EvalPluck(args);
                return true;
            case "where":
                result = EvalWhere(args);
                return true;
            case "find":
                result = EvalFind(args);
                return true;
            case "includes":
                result = EvalIncludes(args);
                return true;
            case "sum":
                result = EvalSum(args);
                return true;

            // Strings / Math / Types (15)
            case "split":
                result = EvalSplit(args);
                return true;
            case "join":
                result = EvalJoin(args);
                return true;
            case "trim":
                result = WorkflowValue.FromString(args.Length >= 1 ? args[0].AsString().Trim() : string.Empty);
                return true;
            case "lower":
                result = WorkflowValue.FromString(args.Length >= 1 ? args[0].AsString().ToLowerInvariant() : string.Empty);
                return true;
            case "upper":
                result = WorkflowValue.FromString(args.Length >= 1 ? args[0].AsString().ToUpperInvariant() : string.Empty);
                return true;
            case "replace":
                result = EvalReplace(args);
                return true;
            case "startswith":
                result = WorkflowValue.FromBool(args.Length >= 2 && args[0].AsString().StartsWith(args[1].AsString(), StringComparison.Ordinal));
                return true;
            case "endswith":
                result = WorkflowValue.FromBool(args.Length >= 2 && args[0].AsString().EndsWith(args[1].AsString(), StringComparison.Ordinal));
                return true;
            case "round":
                result = EvalRound(args);
                return true;
            case "floor":
                result = EvalFloor(args);
                return true;
            case "ceil":
                result = EvalCeil(args);
                return true;
            case "abs":
                result = EvalAbs(args);
                return true;
            case "coalesce":
                result = EvalCoalesce(args);
                return true;
            case "typeof":
                result = WorkflowValue.FromString(args.Length >= 1 ? GetTypeName(args[0]) : "null");
                return true;
            case "isnull":
                result = WorkflowValue.FromBool(args.Length == 0 || args[0].Kind == WorkflowValueKind.Null);
                return true;

            default:
                result = WorkflowValue.Null;
                return false;
        }
    }

    public static WorkflowValue EvalJsonParse(WorkflowValue[] args)
    {
        if (args.Length < 1)
            throw new ExpressionException("jsonParse(str) requires 1 argument.");

        var arg = args[0];
        if (arg.Kind == WorkflowValueKind.Json)
        {
            if (arg.StringValue is null)
                throw new ExpressionException("jsonParse() received an empty JSON value.");
            try
            {
                return WorkflowValue.FromJsonStrict(arg.StringValue);
            }
            catch (Exception ex)
            {
                throw new ExpressionException($"jsonParse() failed: {ex.Message}");
            }
        }

        if (arg.Kind != WorkflowValueKind.String || string.IsNullOrWhiteSpace(arg.StringValue))
            throw new ExpressionException("jsonParse(str) requires a non-empty JSON string.");

        try
        {
            return WorkflowValue.FromJsonStrict(arg.StringValue);
        }
        catch (Exception ex)
        {
            throw new ExpressionException($"jsonParse() failed: {ex.Message}");
        }
    }

    public static WorkflowValue EvalJsonStringify(WorkflowValue[] args)
    {
        if (args.Length < 1)
            return WorkflowValue.FromString("null");

        var val = args[0];
        var pretty = args.Length >= 2 && args[1].AsBool();

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = pretty }))
        {
            WriteWorkflowValue(writer, val);
        }

        if (ms.Length > WorkflowValue.MaxJsonValueBytes)
            throw new ExpressionException($"jsonStringify() output exceeds maximum size of {WorkflowValue.MaxJsonValueBytes} bytes (1 MiB).");

        return WorkflowValue.FromString(Encoding.UTF8.GetString(ms.ToArray()));
    }

    public static WorkflowValue EvalKeys(WorkflowValue[] args)
    {
        if (args.Length < 1 || !args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Object)
            return WorkflowValue.FromJson("[]");

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (var prop in root.EnumerateObject())
                writer.WriteStringValue(prop.Name);
            writer.WriteEndArray();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalValues(WorkflowValue[] args)
    {
        if (args.Length < 1 || !args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Object)
            return WorkflowValue.FromJson("[]");

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (var prop in root.EnumerateObject())
                prop.Value.WriteTo(writer);
            writer.WriteEndArray();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalHasKey(WorkflowValue[] args)
    {
        if (args.Length < 2 || !args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Object)
            return WorkflowValue.FromBool(false);

        return WorkflowValue.FromBool(root.TryGetProperty(args[1].AsString(), out _));
    }

    public static WorkflowValue EvalJsonMerge(WorkflowValue[] args)
    {
        if (args.Length < 2)
            throw new ExpressionException("jsonMerge(objA, objB) requires 2 arguments.");

        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var arg in new[] { args[0], args[1] })
        {
            if (arg.Kind == WorkflowValueKind.Null)
                continue;
            if (!arg.TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Object)
                throw new ExpressionException("jsonMerge(objA, objB) arguments must be JSON objects or null.");
            foreach (var prop in root.EnumerateObject())
                merged[prop.Name] = prop.Value;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var (k, v) in merged)
            {
                writer.WritePropertyName(k);
                v.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalFirst(WorkflowValue[] args)
    {
        if (args.Length < 1 || !args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            return WorkflowValue.Null;
        return WorkflowValue.FromJsonElement(root[0]);
    }

    public static WorkflowValue EvalLast(WorkflowValue[] args)
    {
        if (args.Length < 1 || !args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.Null;
        var len = root.GetArrayLength();
        return len == 0 ? WorkflowValue.Null : WorkflowValue.FromJsonElement(root[len - 1]);
    }

    public static WorkflowValue EvalSlice(WorkflowValue[] args)
    {
        if (args.Length < 2)
            throw new ExpressionException("slice(arr, start[, end]) requires at least 2 arguments.");

        var target = args[0];
        var rawStart = (int)args[1].AsInt(0);

        if (target.Kind == WorkflowValueKind.String)
        {
            var s = target.StringValue ?? string.Empty;
            var (start, end) = NormalizeSliceBounds(s.Length, rawStart, args.Length >= 3 && args[2].Kind != WorkflowValueKind.Null ? (int)args[2].AsInt(s.Length) : null);
            return WorkflowValue.FromString(end <= start ? string.Empty : s[start..end]);
        }

        if (!target.TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.FromJson("[]");

        var len = root.GetArrayLength();
        var (sIdx, eIdx) = NormalizeSliceBounds(len, rawStart, args.Length >= 3 && args[2].Kind != WorkflowValueKind.Null ? (int)args[2].AsInt(len) : null);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            for (var i = sIdx; i < eIdx; i++)
                root[i].WriteTo(writer);
            writer.WriteEndArray();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalPluck(WorkflowValue[] args)
    {
        if (args.Length < 2)
            throw new ExpressionException("pluck(arr, fieldPath) requires 2 arguments.");
        if (!args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.FromJson("[]");

        var path = args[1].AsString();
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (var item in root.EnumerateArray())
            {
                var extracted = ExtractFieldPath(item, path);
                WriteWorkflowValue(writer, extracted);
            }
            writer.WriteEndArray();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalWhere(WorkflowValue[] args)
    {
        if (args.Length < 4)
            throw new ExpressionException("where(arr, fieldPath, op, value) requires 4 arguments.");

        return FilterArray(args[0], args[1].AsString(), args[2].AsString(), args[3]);
    }

    public static WorkflowValue FilterArray(WorkflowValue arrayVal, string fieldPath, string op, WorkflowValue expected)
    {
        if (!arrayVal.TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.FromJson("[]");

        var normalizedOp = (op ?? "==").Trim();
        if (normalizedOp is not ("==" or "!=" or "<" or "<=" or ">" or ">=" or "contains" or "startsWith" or "endsWith"))
            throw new ExpressionException($"Unsupported filter operator '{op}'. Use ==, !=, <, <=, >, >=, contains, startsWith, or endsWith.");

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (var item in root.EnumerateArray())
            {
                var actual = string.IsNullOrWhiteSpace(fieldPath)
                    ? WorkflowValue.FromJsonElement(item)
                    : ExtractFieldPath(item, fieldPath);
                if (MatchesOp(actual, normalizedOp, expected))
                    item.WriteTo(writer);
            }
            writer.WriteEndArray();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalFind(WorkflowValue[] args)
    {
        if (args.Length < 3)
            throw new ExpressionException("find(arr, fieldPath, value) requires 3 arguments.");
        if (!args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.Null;

        var path = args[1].AsString();
        var expected = args[2];
        foreach (var item in root.EnumerateArray())
        {
            var actual = string.IsNullOrWhiteSpace(path)
                ? WorkflowValue.FromJsonElement(item)
                : ExtractFieldPath(item, path);
            if (ValuesEqual(actual, expected))
                return WorkflowValue.FromJsonElement(item);
        }

        return WorkflowValue.Null;
    }

    public static WorkflowValue EvalIncludes(WorkflowValue[] args)
    {
        if (args.Length < 2)
            return WorkflowValue.FromBool(false);

        if (args[0].Kind == WorkflowValueKind.String)
            return WorkflowValue.FromBool(args[0].AsString().Contains(args[1].AsString(), StringComparison.Ordinal));

        if (!args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.FromBool(false);

        var needle = args[1];
        foreach (var item in root.EnumerateArray())
        {
            if (ValuesEqual(WorkflowValue.FromJsonElement(item), needle))
                return WorkflowValue.FromBool(true);
        }
        return WorkflowValue.FromBool(false);
    }

    public static WorkflowValue EvalSum(WorkflowValue[] args)
    {
        if (args.Length < 1 || !args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.FromInt(0);

        var path = args.Length >= 2 ? args[1].AsString() : string.Empty;
        long intSum = 0;
        double dblSum = 0;
        var hasFloat = false;

        foreach (var item in root.EnumerateArray())
        {
            var val = string.IsNullOrWhiteSpace(path)
                ? WorkflowValue.FromJsonElement(item)
                : ExtractFieldPath(item, path);

            if (val.Kind == WorkflowValueKind.Int)
            {
                intSum += val.IntValue;
                dblSum += val.IntValue;
            }
            else if (val.Kind == WorkflowValueKind.Double)
            {
                hasFloat = true;
                dblSum += val.DoubleValue;
            }
            else if (val.Kind == WorkflowValueKind.String &&
                     double.TryParse(val.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                hasFloat = true;
                dblSum += parsed;
            }
        }

        return hasFloat ? WorkflowValue.FromDouble(dblSum) : WorkflowValue.FromInt(intSum);
    }

    public static WorkflowValue EvalSplit(WorkflowValue[] args)
    {
        if (args.Length < 2)
            throw new ExpressionException("split(str, sep) requires 2 arguments.");

        var str = args[0].AsString();
        var sep = args[1].AsString();
        string[] parts = sep.Length == 0
            ? str.Select(static c => c.ToString()).ToArray()
            : str.Split(sep, StringSplitOptions.None);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (var p in parts)
                writer.WriteStringValue(p);
            writer.WriteEndArray();
        }
        return FromUtf8BufferStrict(ms);
    }

    public static WorkflowValue EvalJoin(WorkflowValue[] args)
    {
        if (args.Length < 1)
            return WorkflowValue.FromString(string.Empty);

        var sep = args.Length >= 2 ? args[1].AsString() : ",";
        if (!args[0].TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return WorkflowValue.FromString(args[0].AsString());

        var parts = new List<string>(root.GetArrayLength());
        foreach (var item in root.EnumerateArray())
            parts.Add(WorkflowValue.FromJsonElement(item).AsString());
        return WorkflowValue.FromString(string.Join(sep, parts));
    }

    public static WorkflowValue EvalRound(WorkflowValue[] args)
    {
        if (args.Length < 1)
            return WorkflowValue.FromInt(0);

        var num = args[0].AsDouble();
        var digits = args.Length >= 2 ? Math.Clamp((int)args[1].AsInt(0), 0, 15) : 0;
        var rounded = Math.Round(num, digits, MidpointRounding.AwayFromZero);

        if (digits == 0 && !double.IsNaN(rounded) && !double.IsInfinity(rounded) &&
            rounded >= long.MinValue && rounded < 9223372036854775808.0)
        {
            return WorkflowValue.FromInt((long)rounded);
        }

        return WorkflowValue.FromDouble(rounded);
    }

    public static WorkflowValue EvalReplace(WorkflowValue[] args)
    {
        if (args.Length == 0)
            return WorkflowValue.FromString(string.Empty);
        var source = args[0].AsString();
        if (args.Length < 2)
            return WorkflowValue.FromString(source);
        var oldVal = args[1].AsString();
        if (oldVal.Length == 0)
            return WorkflowValue.FromString(source);
        var newVal = args.Length >= 3 ? args[2].AsString() : string.Empty;
        return WorkflowValue.FromString(source.Replace(oldVal, newVal, StringComparison.Ordinal));
    }

    public static WorkflowValue EvalFloor(WorkflowValue[] args)
    {
        var d = args.Length >= 1 ? args[0].AsDouble(double.NaN) : double.NaN;
        if (!double.IsFinite(d))
            return WorkflowValue.Null;
        var f = Math.Floor(d);
        return f >= long.MinValue && f <= 9223372036854775000.0
            ? WorkflowValue.FromInt((long)f)
            : WorkflowValue.FromDouble(f);
    }

    public static WorkflowValue EvalCeil(WorkflowValue[] args)
    {
        var d = args.Length >= 1 ? args[0].AsDouble(double.NaN) : double.NaN;
        if (!double.IsFinite(d))
            return WorkflowValue.Null;
        var c = Math.Ceiling(d);
        return c >= long.MinValue && c <= 9223372036854775000.0
            ? WorkflowValue.FromInt((long)c)
            : WorkflowValue.FromDouble(c);
    }

    public static WorkflowValue EvalAbs(WorkflowValue[] args)
    {
        if (args.Length < 1)
            return WorkflowValue.Null;
        if (args[0].Kind == WorkflowValueKind.Int && args[0].IntValue != long.MinValue)
            return WorkflowValue.FromInt(Math.Abs(args[0].IntValue));
        var d = args[0].AsDouble(double.NaN);
        return double.IsFinite(d) ? WorkflowValue.FromDouble(Math.Abs(d)) : WorkflowValue.Null;
    }

    public static WorkflowValue EvalCoalesce(WorkflowValue[] args)
    {
        foreach (var a in args)
        {
            if (a.Kind != WorkflowValueKind.Null)
                return a;
        }
        return WorkflowValue.Null;
    }

    public static string GetTypeName(WorkflowValue value) => value.Kind switch
    {
        WorkflowValueKind.Null => "null",
        WorkflowValueKind.Bool => "bool",
        WorkflowValueKind.Int => "int",
        WorkflowValueKind.Double => "double",
        WorkflowValueKind.String => "string",
        WorkflowValueKind.Json => value.TryGetJsonRoot(out var root)
            ? (root.ValueKind == JsonValueKind.Array ? "array" : (root.ValueKind == JsonValueKind.Object ? "object" : "json"))
            : "json",
        _ => "null"
    };

    public static WorkflowValue ExtractFieldPath(JsonElement root, string fieldPath)
    {
        if (string.IsNullOrWhiteSpace(fieldPath))
            return WorkflowValue.FromJsonElement(root);

        var current = root;
        foreach (var segment in fieldPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var prop))
            {
                current = prop;
            }
            else if (current.ValueKind == JsonValueKind.Array &&
                     int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) &&
                     idx >= 0 && idx < current.GetArrayLength())
            {
                current = current[idx];
            }
            else
            {
                return WorkflowValue.Null;
            }
        }

        return WorkflowValue.FromJsonElement(current);
    }

    public static bool ValuesEqual(WorkflowValue l, WorkflowValue r)
    {
        if (l.Kind == WorkflowValueKind.Null && r.Kind == WorkflowValueKind.Null)
            return true;
        if (l.Kind == WorkflowValueKind.Null || r.Kind == WorkflowValueKind.Null)
            return false;
        if (l.Kind == WorkflowValueKind.Bool && r.Kind == WorkflowValueKind.Bool)
            return l.BoolValue == r.BoolValue;
        if (l.IsNumber && r.IsNumber)
        {
            if (l.Kind == WorkflowValueKind.Int && r.Kind == WorkflowValueKind.Int)
                return l.IntValue == r.IntValue;
            return Math.Abs(l.AsDouble() - r.AsDouble()) < 1e-9;
        }
        if (l.Kind == WorkflowValueKind.String && r.Kind == WorkflowValueKind.String)
            return string.Equals(l.StringValue, r.StringValue, StringComparison.Ordinal);
        if (l.Kind == WorkflowValueKind.Json && r.Kind == WorkflowValueKind.Json)
            return string.Equals(l.StringValue, r.StringValue, StringComparison.Ordinal);
        return false;
    }

    public static bool TryCompare(WorkflowValue l, WorkflowValue r, out int result)
    {
        if (l.Kind == WorkflowValueKind.Null || r.Kind == WorkflowValueKind.Null)
        {
            result = 0;
            return false;
        }
        if (l.IsNumber && r.IsNumber)
        {
            if (l.Kind == WorkflowValueKind.Int && r.Kind == WorkflowValueKind.Int)
            {
                result = l.IntValue.CompareTo(r.IntValue);
                return true;
            }
            var ld = l.AsDouble();
            var rd = r.AsDouble();
            if (double.IsNaN(ld) || double.IsNaN(rd))
            {
                result = 0;
                return false;
            }
            result = ld.CompareTo(rd);
            return true;
        }
        if (l.Kind == WorkflowValueKind.String && r.Kind == WorkflowValueKind.String)
        {
            result = string.Compare(l.StringValue, r.StringValue, StringComparison.Ordinal);
            return true;
        }
        if (l.Kind == WorkflowValueKind.Bool && r.Kind == WorkflowValueKind.Bool)
        {
            result = l.BoolValue.CompareTo(r.BoolValue);
            return true;
        }
        result = 0;
        return false;
    }

    public static void WriteWorkflowValue(Utf8JsonWriter writer, WorkflowValue value)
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
                if (value.TryGetJsonRoot(out var root))
                    root.WriteTo(writer);
                else
                    writer.WriteStringValue(value.StringValue ?? string.Empty);
                break;
        }
    }

    public static WorkflowValue FromUtf8BufferStrict(MemoryStream ms)
    {
        if (ms.Length > WorkflowValue.MaxJsonValueBytes)
            throw new ExpressionException($"Resulting JSON value exceeds maximum size of {WorkflowValue.MaxJsonValueBytes} bytes (1 MiB).");
        var raw = Encoding.UTF8.GetString(ms.ToArray());
        try
        {
            return WorkflowValue.FromJsonStrict(raw);
        }
        catch (Exception ex)
        {
            throw new ExpressionException(ex.Message);
        }
    }

    private static bool MatchesOp(WorkflowValue actual, string op, WorkflowValue expected) => op switch
    {
        "==" => ValuesEqual(actual, expected),
        "!=" => !ValuesEqual(actual, expected),
        "<" => TryCompare(actual, expected, out var c1) && c1 < 0,
        "<=" => TryCompare(actual, expected, out var c2) && c2 <= 0,
        ">" => TryCompare(actual, expected, out var c3) && c3 > 0,
        ">=" => TryCompare(actual, expected, out var c4) && c4 >= 0,
        "contains" => actual.AsString().Contains(expected.AsString(), StringComparison.OrdinalIgnoreCase),
        "startsWith" => actual.AsString().StartsWith(expected.AsString(), StringComparison.OrdinalIgnoreCase),
        "endsWith" => actual.AsString().EndsWith(expected.AsString(), StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static (int Start, int End) NormalizeSliceBounds(int length, int rawStart, int? rawEnd)
    {
        var start = rawStart < 0 ? Math.Max(0, length + rawStart) : Math.Min(length, rawStart);
        var end = rawEnd is null
            ? length
            : (rawEnd.Value < 0 ? Math.Max(0, length + rawEnd.Value) : Math.Min(length, rawEnd.Value));
        return (start, end);
    }
}
