using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Expressions;

public sealed record ExpressionContext(
    IReadOnlyDictionary<string, WorkflowValue> Variables,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>> NodeOutputs,
    IGameGateway Game);

public sealed class ExpressionException(string message) : Exception(message);

/// <summary>
/// Zero-dependency pure-C# Pratt parser with bounded cached ASTs.
/// Runs completely off FFXIV's main thread.
/// </summary>
public sealed class ExpressionEvaluator
{
    public const int MaxCacheEntries = 2048;
    private const int MaxParseDepth = 128;

    public static readonly IReadOnlyList<string> BuiltInFunctionNames =
    [
        "itemCount",
        "leveAllowances",
        "acceptedLeves",
        "gil",
        "territoryId",
        "isLoggedIn",
        "isBetweenAreas",
        "isDead",
        "isInCombat",
        "isMounted",
        "isOccupied",
        "targetDataId",
        "targetName",
        "addonVisible",
        "hasCondition",
        "distanceTo",
        "len",
        "contains",
        "min",
        "max"
    ];

    private readonly ConcurrentDictionary<string, ExprNode> _cache = new(StringComparer.Ordinal);

    internal int CacheCount => _cache.Count;

    /// <summary>
    /// Validates expression syntax without evaluating it.
    /// Returns null if valid, or a descriptive error message if invalid.
    /// </summary>
    public static string? ValidateSyntax(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return null;

        try
        {
            _ = new Parser(expression).Parse();
            return null;
        }
        catch (ExpressionException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Validates template interpolation syntax (including string-aware '{{ }}' blocks and '\{{' escapes).
    /// Returns null if valid, or the first syntax error message if invalid.
    /// </summary>
    public static string? ValidateTemplate(string? template)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return null;

        try
        {
            var segments = ScanTemplate(template);
            foreach (var seg in segments)
            {
                if (!seg.IsExpression) continue;
                var error = ValidateSyntax(seg.Text);
                if (error is not null)
                    return error;
            }
            return null;
        }
        catch (ExpressionException ex)
        {
            return ex.Message;
        }
    }

    public async ValueTask<WorkflowValue> EvaluateAsync(string expression, ExpressionContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return WorkflowValue.Null;

        var ast = GetOrParse(expression);
        return await ast.EvalAsync(ctx, ct).ConfigureAwait(false);
    }

    public async ValueTask<string> RenderTemplateAsync(string template, ExpressionContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return template;

        var segments = ScanTemplate(template);
        var sb = new StringBuilder(template.Length);
        foreach (var seg in segments)
        {
            if (seg.IsExpression)
            {
                var evaluated = await EvaluateAsync(seg.Text, ctx, ct).ConfigureAwait(false);
                sb.Append(evaluated.AsString());
            }
            else
            {
                sb.Append(seg.Text);
            }
        }

        return sb.ToString();
    }

    public async ValueTask<WorkflowValue> ResolveValueAsync(WorkflowValue raw, ExpressionContext ctx, CancellationToken ct)
    {
        if (raw.Kind != WorkflowValueKind.String || raw.StringValue is null)
            return raw;

        if (!raw.StringValue.Contains("{{", StringComparison.Ordinal))
            return raw;

        var segments = ScanTemplate(raw.StringValue);
        var exprCount = 0;
        var hasNonWhitespaceLiteral = false;
        string? singleExpr = null;

        foreach (var seg in segments)
        {
            if (seg.IsExpression)
            {
                exprCount++;
                singleExpr = seg.Text;
            }
            else if (seg.IsEscapedOpen || !string.IsNullOrWhiteSpace(seg.Text))
            {
                hasNonWhitespaceLiteral = true;
            }
        }

        if (exprCount == 1 && !hasNonWhitespaceLiteral && singleExpr is not null)
            return await EvaluateAsync(singleExpr, ctx, ct).ConfigureAwait(false);

        var sb = new StringBuilder(raw.StringValue.Length);
        foreach (var seg in segments)
        {
            if (seg.IsExpression)
            {
                var evaluated = await EvaluateAsync(seg.Text, ctx, ct).ConfigureAwait(false);
                sb.Append(evaluated.AsString());
            }
            else
            {
                sb.Append(seg.Text);
            }
        }

        return WorkflowValue.FromString(sb.ToString());
    }

    private ExprNode GetOrParse(string expression)
    {
        if (_cache.TryGetValue(expression, out var cached))
            return cached;

        var parsed = new Parser(expression).Parse();
        if (_cache.Count >= MaxCacheEntries)
            _cache.Clear();

        _cache.TryAdd(expression, parsed);
        return parsed;
    }

    private readonly record struct TemplateSegment(bool IsExpression, string Text, bool IsEscapedOpen = false);

    private static List<TemplateSegment> ScanTemplate(string template)
    {
        var segments = new List<TemplateSegment>();
        var literal = new StringBuilder();
        var i = 0;

        while (i < template.Length)
        {
            // Literal escape: \{{ emits literal {{ without starting an expression.
            if (template[i] == '\\' && i + 2 < template.Length && template[i + 1] == '{' && template[i + 2] == '{')
            {
                if (literal.Length > 0)
                {
                    segments.Add(new TemplateSegment(false, literal.ToString()));
                    literal.Clear();
                }
                segments.Add(new TemplateSegment(false, "{{", IsEscapedOpen: true));
                i += 3;
                continue;
            }

            if (template[i] == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                if (literal.Length > 0)
                {
                    segments.Add(new TemplateSegment(false, literal.ToString()));
                    literal.Clear();
                }

                var exprStart = i + 2;
                var close = FindTemplateClose(template, exprStart);
                if (close < 0)
                    throw new ExpressionException("Unclosed '{{' template expression.");

                var inner = template.Substring(exprStart, close - exprStart).Trim();
                segments.Add(new TemplateSegment(true, inner));
                i = close + 2;
                continue;
            }

            literal.Append(template[i]);
            i++;
        }

        if (literal.Length > 0)
            segments.Add(new TemplateSegment(false, literal.ToString()));

        return segments;
    }

    private static int FindTemplateClose(string template, int startIndex)
    {
        char inQuote = '\0';
        var i = startIndex;

        while (i < template.Length)
        {
            var c = template[i];

            if (inQuote != '\0')
            {
                if (c == '\\' && i + 1 < template.Length)
                {
                    i += 2;
                    continue;
                }
                if (c == inQuote)
                    inQuote = '\0';
                i++;
                continue;
            }

            if (c is '"' or '\'')
            {
                inQuote = c;
                i++;
                continue;
            }

            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
                return i;

            i++;
        }

        return -1;
    }

    private enum TokenKind
    {
        Eof, Number, String, Identifier, True, False, Null,
        LParen, RParen, LBracket, RBracket, Comma, Dot,
        Plus, Minus, Star, Slash, Percent, Bang,
        EqEq, BangEq, Lt, LtEq, Gt, GtEq,
        AndAnd, OrOr
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position);

    private sealed class Lexer(string src)
    {
        private int _pos;

        public List<Token> Tokenize()
        {
            var tokens = new List<Token>();
            while (true)
            {
                SkipWhitespace();
                if (_pos >= src.Length)
                {
                    tokens.Add(new Token(TokenKind.Eof, string.Empty, _pos));
                    return tokens;
                }

                var start = _pos;
                var c = src[_pos];

                if (char.IsDigit(c))
                {
                    while (_pos < src.Length)
                    {
                        var ch = src[_pos];
                        if (char.IsDigit(ch))
                        {
                            _pos++;
                            continue;
                        }

                        if (ch == '.')
                        {
                            // Do not consume '.' into a number when it introduces a property identifier
                            // (e.g. $vars.items.0.qty), while still keeping malformed numbers like 12. or 1.2.3.
                            var nextChar = _pos + 1 < src.Length ? src[_pos + 1] : '\0';
                            if (char.IsLetter(nextChar) || nextChar is '_' or '$')
                                break;

                            _pos++;
                            continue;
                        }

                        break;
                    }

                    tokens.Add(new Token(TokenKind.Number, src[start.._pos], start));
                    continue;
                }

                if (c is '"' or '\'')
                {
                    var quote = c;
                    _pos++;
                    var sb = new StringBuilder();
                    while (_pos < src.Length && src[_pos] != quote)
                    {
                        if (src[_pos] == '\\' && _pos + 1 < src.Length)
                        {
                            _pos++;
                            sb.Append(src[_pos] switch
                            {
                                'n' => '\n',
                                'r' => '\r',
                                't' => '\t',
                                _ => src[_pos]
                            });
                        }
                        else
                        {
                            sb.Append(src[_pos]);
                        }
                        _pos++;
                    }
                    if (_pos >= src.Length)
                        throw new ExpressionException($"Unterminated string literal at position {start}.");
                    _pos++;
                    tokens.Add(new Token(TokenKind.String, sb.ToString(), start));
                    continue;
                }

                if (char.IsLetter(c) || c == '_' || c == '$')
                {
                    while (_pos < src.Length && (char.IsLetterOrDigit(src[_pos]) || src[_pos] is '_' or '$')) _pos++;
                    var text = src[start.._pos];
                    var kind = text switch
                    {
                        "true" => TokenKind.True,
                        "false" => TokenKind.False,
                        "null" => TokenKind.Null,
                        _ => TokenKind.Identifier
                    };
                    tokens.Add(new Token(kind, text, start));
                    continue;
                }

                tokens.Add(ReadSymbol(start));
            }
        }

        private Token ReadSymbol(int start)
        {
            var c = src[_pos++];
            var next = _pos < src.Length ? src[_pos] : '\0';
            switch (c)
            {
                case '(': return new Token(TokenKind.LParen, "(", start);
                case ')': return new Token(TokenKind.RParen, ")", start);
                case '[': return new Token(TokenKind.LBracket, "[", start);
                case ']': return new Token(TokenKind.RBracket, "]", start);
                case ',': return new Token(TokenKind.Comma, ",", start);
                case '.': return new Token(TokenKind.Dot, ".", start);
                case '+': return new Token(TokenKind.Plus, "+", start);
                case '-': return new Token(TokenKind.Minus, "-", start);
                case '*': return new Token(TokenKind.Star, "*", start);
                case '/': return new Token(TokenKind.Slash, "/", start);
                case '%': return new Token(TokenKind.Percent, "%", start);
                case '!' when next == '=': _pos++; return new Token(TokenKind.BangEq, "!=", start);
                case '!': return new Token(TokenKind.Bang, "!", start);
                case '=' when next == '=': _pos++; return new Token(TokenKind.EqEq, "==", start);
                case '<' when next == '=': _pos++; return new Token(TokenKind.LtEq, "<=", start);
                case '<': return new Token(TokenKind.Lt, "<", start);
                case '>' when next == '=': _pos++; return new Token(TokenKind.GtEq, ">=", start);
                case '>': return new Token(TokenKind.Gt, ">", start);
                case '&' when next == '&': _pos++; return new Token(TokenKind.AndAnd, "&&", start);
                case '|' when next == '|': _pos++; return new Token(TokenKind.OrOr, "||", start);
                default:
                    throw new ExpressionException($"Unexpected character '{c}' at position {start}.");
            }
        }

        private void SkipWhitespace()
        {
            while (_pos < src.Length && char.IsWhiteSpace(src[_pos])) _pos++;
        }
    }

    private abstract class ExprNode
    {
        public abstract ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct);
    }

    private sealed class LiteralExpr(WorkflowValue value) : ExprNode
    {
        public override ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct) => ValueTask.FromResult(value);
    }

    private readonly record struct PathStep(string? PropertyName, ExprNode? IndexExpr);

    private sealed class PathExpr(string root, IReadOnlyList<PathStep> steps) : ExprNode
    {
        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            WorkflowValue current;
            int nextStep;

            if ((root is "vars" or "$vars") && steps.Count >= 1)
            {
                var varName = await ResolveStepKeyAsync(steps[0], ctx, ct).ConfigureAwait(false);
                if (varName is null || !ctx.Variables.TryGetValue(varName, out current))
                    return WorkflowValue.Null;
                nextStep = 1;
            }
            else if ((root is "nodes" or "$nodes") && steps.Count >= 2)
            {
                var nodeId = await ResolveStepKeyAsync(steps[0], ctx, ct).ConfigureAwait(false);
                var outputKey = await ResolveStepKeyAsync(steps[1], ctx, ct).ConfigureAwait(false);
                if (nodeId is null || outputKey is null ||
                    !ctx.NodeOutputs.TryGetValue(nodeId, out var outputs) ||
                    !outputs.TryGetValue(outputKey, out current))
                {
                    return WorkflowValue.Null;
                }
                nextStep = 2;
            }
            else if (ctx.Variables.TryGetValue(root, out current))
            {
                nextStep = 0;
            }
            else
            {
                return WorkflowValue.Null;
            }

            if (nextStep >= steps.Count)
                return current;

            return await TraverseJsonAsync(current, steps, nextStep, ctx, ct).ConfigureAwait(false);
        }

        private static async ValueTask<string?> ResolveStepKeyAsync(PathStep step, ExpressionContext ctx, CancellationToken ct)
        {
            if (step.PropertyName is not null)
                return step.PropertyName;
            if (step.IndexExpr is not null)
                return (await step.IndexExpr.EvalAsync(ctx, ct).ConfigureAwait(false)).AsString();
            return null;
        }

        private static async ValueTask<WorkflowValue> TraverseJsonAsync(
            WorkflowValue value,
            IReadOnlyList<PathStep> steps,
            int startIndex,
            ExpressionContext ctx,
            CancellationToken ct)
        {
            if (value.Kind != WorkflowValueKind.Json || string.IsNullOrWhiteSpace(value.StringValue))
                return WorkflowValue.Null;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(value.StringValue);
            }
            catch (JsonException)
            {
                return WorkflowValue.Null;
            }

            using (doc)
            {
                var element = doc.RootElement;
                for (var i = startIndex; i < steps.Count; i++)
                {
                    var step = steps[i];
                    if (step.PropertyName is not null)
                    {
                        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(step.PropertyName, out var prop))
                        {
                            element = prop;
                        }
                        else if (element.ValueKind == JsonValueKind.Array &&
                                 int.TryParse(step.PropertyName, NumberStyles.None, CultureInfo.InvariantCulture, out var arrIdx) &&
                                 arrIdx >= 0 && arrIdx < element.GetArrayLength())
                        {
                            element = element[arrIdx];
                        }
                        else
                        {
                            return WorkflowValue.Null;
                        }
                    }
                    else if (step.IndexExpr is not null)
                    {
                        var idxVal = await step.IndexExpr.EvalAsync(ctx, ct).ConfigureAwait(false);
                        if (element.ValueKind == JsonValueKind.Array)
                        {
                            if (!idxVal.IsNumber) return WorkflowValue.Null;
                            var arrIdx = idxVal.AsInt(-1);
                            if (arrIdx < 0 || arrIdx >= element.GetArrayLength())
                                return WorkflowValue.Null;
                            element = element[(int)arrIdx];
                        }
                        else if (element.ValueKind == JsonValueKind.Object)
                        {
                            var key = idxVal.AsString();
                            if (!element.TryGetProperty(key, out var prop))
                                return WorkflowValue.Null;
                            element = prop;
                        }
                        else
                        {
                            return WorkflowValue.Null;
                        }
                    }
                }

                return WorkflowValue.FromJsonElement(element);
            }
        }
    }

    private sealed class UnaryExpr(TokenKind op, ExprNode operand) : ExprNode
    {
        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            var val = await operand.EvalAsync(ctx, ct).ConfigureAwait(false);
            return op switch
            {
                TokenKind.Bang => WorkflowValue.FromBool(!val.AsBool()),
                TokenKind.Plus => val.Kind == WorkflowValueKind.Int
                    ? val
                    : WorkflowValue.FromDouble(val.AsDouble()),
                TokenKind.Minus => val.Kind == WorkflowValueKind.Int
                    ? (val.IntValue == long.MinValue
                        ? WorkflowValue.FromDouble(-(double)val.IntValue)
                        : WorkflowValue.FromInt(-val.IntValue))
                    : WorkflowValue.FromDouble(-val.AsDouble()),
                _ => throw new ExpressionException($"Unsupported unary operator '{op}'.")
            };
        }
    }

    private sealed class BinaryExpr(TokenKind op, ExprNode left, ExprNode right) : ExprNode
    {
        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            if (op == TokenKind.AndAnd)
            {
                var l = await left.EvalAsync(ctx, ct).ConfigureAwait(false);
                if (!l.AsBool()) return WorkflowValue.FromBool(false);
                var r = await right.EvalAsync(ctx, ct).ConfigureAwait(false);
                return WorkflowValue.FromBool(r.AsBool());
            }

            if (op == TokenKind.OrOr)
            {
                var l = await left.EvalAsync(ctx, ct).ConfigureAwait(false);
                if (l.AsBool()) return WorkflowValue.FromBool(true);
                var r = await right.EvalAsync(ctx, ct).ConfigureAwait(false);
                return WorkflowValue.FromBool(r.AsBool());
            }

            var lv = await left.EvalAsync(ctx, ct).ConfigureAwait(false);
            var rv = await right.EvalAsync(ctx, ct).ConfigureAwait(false);

            return op switch
            {
                TokenKind.Plus => EvalAdd(lv, rv),
                TokenKind.Minus => EvalNum(lv, rv, static (a, b) => a - b, static (a, b) => a - b),
                TokenKind.Star => EvalNum(lv, rv, static (a, b) => a * b, static (a, b) => a * b),
                TokenKind.Slash => EvalDiv(lv, rv),
                TokenKind.Percent => EvalMod(lv, rv),
                TokenKind.EqEq => WorkflowValue.FromBool(ValuesEqual(lv, rv)),
                TokenKind.BangEq => WorkflowValue.FromBool(!ValuesEqual(lv, rv)),
                TokenKind.Lt => WorkflowValue.FromBool(TryCompare(lv, rv, out var c1) && c1 < 0),
                TokenKind.LtEq => WorkflowValue.FromBool(TryCompare(lv, rv, out var c2) && c2 <= 0),
                TokenKind.Gt => WorkflowValue.FromBool(TryCompare(lv, rv, out var c3) && c3 > 0),
                TokenKind.GtEq => WorkflowValue.FromBool(TryCompare(lv, rv, out var c4) && c4 >= 0),
                _ => throw new ExpressionException($"Unsupported binary operator '{op}'.")
            };
        }

        private static WorkflowValue EvalAdd(WorkflowValue l, WorkflowValue r)
        {
            if (l.Kind == WorkflowValueKind.String || r.Kind == WorkflowValueKind.String)
                return WorkflowValue.FromString(l.AsString() + r.AsString());
            return EvalNum(l, r, static (a, b) => a + b, static (a, b) => a + b);
        }

        private static WorkflowValue EvalDiv(WorkflowValue l, WorkflowValue r)
        {
            var denom = r.AsDouble();
            if (double.IsNaN(denom) || Math.Abs(denom) < double.Epsilon)
                throw new ExpressionException("Division by zero.");
            return WorkflowValue.FromDouble(l.AsDouble() / denom);
        }

        private static WorkflowValue EvalMod(WorkflowValue l, WorkflowValue r)
        {
            if (l.Kind == WorkflowValueKind.Int && r.Kind == WorkflowValueKind.Int)
            {
                if (r.IntValue == 0)
                    throw new ExpressionException("Modulo by zero.");
                if (l.IntValue == long.MinValue && r.IntValue == -1)
                    return WorkflowValue.FromInt(0);
                return WorkflowValue.FromInt(l.IntValue % r.IntValue);
            }

            var denom = r.AsDouble();
            if (double.IsNaN(denom) || Math.Abs(denom) < double.Epsilon)
                throw new ExpressionException("Modulo by zero.");
            return WorkflowValue.FromDouble(l.AsDouble() % denom);
        }

        private static WorkflowValue EvalNum(WorkflowValue l, WorkflowValue r, Func<long, long, long> intOp, Func<double, double, double> dblOp)
        {
            if (l.Kind == WorkflowValueKind.Int && r.Kind == WorkflowValueKind.Int)
                return WorkflowValue.FromInt(intOp(l.IntValue, r.IntValue));
            return WorkflowValue.FromDouble(dblOp(l.AsDouble(), r.AsDouble()));
        }

        private static bool ValuesEqual(WorkflowValue l, WorkflowValue r)
        {
            if (l.Kind == WorkflowValueKind.Null || r.Kind == WorkflowValueKind.Null)
                return l.Kind == r.Kind;

            if (l.Kind == WorkflowValueKind.Bool || r.Kind == WorkflowValueKind.Bool)
                return l.Kind == WorkflowValueKind.Bool && r.Kind == WorkflowValueKind.Bool && l.BoolValue == r.BoolValue;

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

        private static bool TryCompare(WorkflowValue l, WorkflowValue r, out int result)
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
    }

    private sealed class CallExpr(string name, IReadOnlyList<ExprNode> args) : ExprNode
    {
        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            var evalArgs = new WorkflowValue[args.Count];
            for (var i = 0; i < args.Count; i++)
                evalArgs[i] = await args[i].EvalAsync(ctx, ct).ConfigureAwait(false);

            var snap = ctx.Game.LatestSnapshot;
            return name.ToLowerInvariant() switch
            {
                "itemcount" => await EvalItemCountAsync(evalArgs, ctx, ct).ConfigureAwait(false),
                "leveallowances" => WorkflowValue.FromInt(snap.LeveAllowances),
                "acceptedleves" => WorkflowValue.FromInt(snap.AcceptedLeveQuests),
                "gil" => WorkflowValue.FromInt(snap.Gil),
                "territoryid" => WorkflowValue.FromInt(snap.TerritoryType),
                "isloggedin" => WorkflowValue.FromBool(snap.IsLoggedIn),
                "isbetweenareas" => WorkflowValue.FromBool(snap.IsBetweenAreas),
                "isdead" => WorkflowValue.FromBool(snap.IsDead),
                "isincombat" => WorkflowValue.FromBool(snap.IsInCombat),
                "ismounted" => WorkflowValue.FromBool(snap.IsMounted),
                "isoccupied" => WorkflowValue.FromBool(snap.IsOccupied),
                "targetdataid" => WorkflowValue.FromInt(snap.TargetDataId),
                "targetname" => WorkflowValue.FromString(snap.TargetName),
                "addonvisible" => WorkflowValue.FromBool(evalArgs.Length >= 1 && snap.VisibleAddons.Contains(evalArgs[0].AsString())),
                "hascondition" => WorkflowValue.FromBool(evalArgs.Length >= 1 && snap.ActiveConditions.Contains(evalArgs[0].AsString())),
                "distanceto" => EvalDistance(evalArgs, snap),
                "len" => EvalLen(evalArgs),
                "contains" => WorkflowValue.FromBool(evalArgs.Length >= 2 && evalArgs[0].AsString().Contains(evalArgs[1].AsString(), StringComparison.OrdinalIgnoreCase)),
                "min" => EvalMin(evalArgs),
                "max" => EvalMax(evalArgs),
                _ => throw new ExpressionException($"Unknown function '{name}'.")
            };
        }

        private static async ValueTask<WorkflowValue> EvalItemCountAsync(WorkflowValue[] evalArgs, ExpressionContext ctx, CancellationToken ct)
        {
            if (evalArgs.Length < 1)
                throw new ExpressionException("itemCount(itemId[, hqOnly]) requires at least 1 argument.");
            var itemId = (uint)Math.Max(0, evalArgs[0].AsInt());
            var hqOnly = evalArgs.Length >= 2 && evalArgs[1].AsBool();
            var count = await ctx.Game.GetItemCountAsync(itemId, hqOnly, ct).ConfigureAwait(false);
            return WorkflowValue.FromInt(count);
        }

        private static WorkflowValue EvalDistance(WorkflowValue[] evalArgs, GameStateSnapshot snap)
        {
            if (evalArgs.Length < 3)
                throw new ExpressionException("distanceTo(x, y, z) requires 3 numeric arguments.");
            var target = new Vec3((float)evalArgs[0].AsDouble(), (float)evalArgs[1].AsDouble(), (float)evalArgs[2].AsDouble());
            return WorkflowValue.FromDouble(snap.PlayerPosition.DistanceTo(target));
        }

        private static WorkflowValue EvalLen(WorkflowValue[] evalArgs)
        {
            if (evalArgs.Length < 1)
                return WorkflowValue.FromInt(0);

            var arg = evalArgs[0];
            if (arg.Kind == WorkflowValueKind.Json && !string.IsNullOrWhiteSpace(arg.StringValue))
            {
                try
                {
                    using var doc = JsonDocument.Parse(arg.StringValue);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        return WorkflowValue.FromInt(doc.RootElement.GetArrayLength());
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        return WorkflowValue.FromInt(doc.RootElement.EnumerateObject().Count());
                }
                catch (JsonException) { }
            }

            return WorkflowValue.FromInt(arg.AsString().Length);
        }

        private static WorkflowValue EvalMin(WorkflowValue[] evalArgs)
        {
            if (evalArgs.Length < 2)
                return WorkflowValue.Null;
            if (evalArgs[0].Kind == WorkflowValueKind.Int && evalArgs[1].Kind == WorkflowValueKind.Int)
                return WorkflowValue.FromInt(Math.Min(evalArgs[0].IntValue, evalArgs[1].IntValue));
            return WorkflowValue.FromDouble(Math.Min(evalArgs[0].AsDouble(), evalArgs[1].AsDouble()));
        }

        private static WorkflowValue EvalMax(WorkflowValue[] evalArgs)
        {
            if (evalArgs.Length < 2)
                return WorkflowValue.Null;
            if (evalArgs[0].Kind == WorkflowValueKind.Int && evalArgs[1].Kind == WorkflowValueKind.Int)
                return WorkflowValue.FromInt(Math.Max(evalArgs[0].IntValue, evalArgs[1].IntValue));
            return WorkflowValue.FromDouble(Math.Max(evalArgs[0].AsDouble(), evalArgs[1].AsDouble()));
        }
    }

    private sealed class Parser(string src)
    {
        private readonly List<Token> _tokens = new Lexer(src).Tokenize();
        private int _pos;
        private int _depth;

        private Token Current => _tokens[_pos];

        public ExprNode Parse()
        {
            var expr = ParseOr();
            if (Current.Kind != TokenKind.Eof)
                throw new ExpressionException($"Unexpected token '{Current.Text}' at position {Current.Position}.");
            return expr;
        }

        private void EnterDepth()
        {
            if (++_depth > MaxParseDepth)
                throw new ExpressionException($"Expression exceeds maximum nesting depth of {MaxParseDepth}.");
        }

        private void ExitDepth() => _depth--;

        private ExprNode ParseOr()
        {
            var left = ParseAnd();
            while (Match(TokenKind.OrOr))
                left = new BinaryExpr(TokenKind.OrOr, left, ParseAnd());
            return left;
        }

        private ExprNode ParseAnd()
        {
            var left = ParseEquality();
            while (Match(TokenKind.AndAnd))
                left = new BinaryExpr(TokenKind.AndAnd, left, ParseEquality());
            return left;
        }

        private ExprNode ParseEquality()
        {
            var left = ParseComparison();
            while (Current.Kind is TokenKind.EqEq or TokenKind.BangEq)
            {
                var op = Consume().Kind;
                left = new BinaryExpr(op, left, ParseComparison());
            }
            return left;
        }

        private ExprNode ParseComparison()
        {
            var left = ParseTerm();
            while (Current.Kind is TokenKind.Lt or TokenKind.LtEq or TokenKind.Gt or TokenKind.GtEq)
            {
                var op = Consume().Kind;
                left = new BinaryExpr(op, left, ParseTerm());
            }
            return left;
        }

        private ExprNode ParseTerm()
        {
            var left = ParseFactor();
            while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                var op = Consume().Kind;
                left = new BinaryExpr(op, left, ParseFactor());
            }
            return left;
        }

        private ExprNode ParseFactor()
        {
            var left = ParseUnary();
            while (Current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                var op = Consume().Kind;
                left = new BinaryExpr(op, left, ParseUnary());
            }
            return left;
        }

        private ExprNode ParseUnary()
        {
            if (Current.Kind is TokenKind.Bang or TokenKind.Minus or TokenKind.Plus)
            {
                EnterDepth();
                try
                {
                    var op = Consume().Kind;
                    return new UnaryExpr(op, ParseUnary());
                }
                finally
                {
                    ExitDepth();
                }
            }
            return ParsePrimary();
        }

        private ExprNode ParsePrimary()
        {
            var tok = Current;
            switch (tok.Kind)
            {
                case TokenKind.Number:
                    Consume();
                    return ParseNumberLiteral(tok);

                case TokenKind.String:
                    Consume();
                    return new LiteralExpr(WorkflowValue.FromString(tok.Text));

                case TokenKind.True:
                    Consume();
                    return new LiteralExpr(WorkflowValue.FromBool(true));

                case TokenKind.False:
                    Consume();
                    return new LiteralExpr(WorkflowValue.FromBool(false));

                case TokenKind.Null:
                    Consume();
                    return new LiteralExpr(WorkflowValue.Null);

                case TokenKind.LParen:
                    EnterDepth();
                    try
                    {
                        Consume();
                        var inner = ParseOr();
                        Expect(TokenKind.RParen, "Expected ')' to close grouped expression.");
                        return inner;
                    }
                    finally
                    {
                        ExitDepth();
                    }

                case TokenKind.Identifier:
                    Consume();
                    if (Match(TokenKind.LParen))
                    {
                        EnterDepth();
                        try
                        {
                            var args = new List<ExprNode>();
                            if (Current.Kind != TokenKind.RParen)
                            {
                                do
                                {
                                    args.Add(ParseOr());
                                } while (Match(TokenKind.Comma));
                            }
                            Expect(TokenKind.RParen, $"Expected ')' after arguments to '{tok.Text}'.");
                            return new CallExpr(tok.Text, args);
                        }
                        finally
                        {
                            ExitDepth();
                        }
                    }

                    var steps = new List<PathStep>();
                    while (true)
                    {
                        if (Match(TokenKind.Dot))
                        {
                            if (Current.Kind == TokenKind.Identifier)
                            {
                                steps.Add(new PathStep(Consume().Text, null));
                            }
                            else if (Current.Kind == TokenKind.Number)
                            {
                                var numTok = Consume();
                                var parts = numTok.Text.Split('.');
                                if (parts.All(static p => p.Length > 0 && p.All(char.IsDigit)))
                                {
                                    foreach (var part in parts)
                                        steps.Add(new PathStep(part, null));
                                }
                                else
                                {
                                    throw new ExpressionException($"Expected identifier or index after '.'. Got '{numTok.Text}' at position {numTok.Position}.");
                                }
                            }
                            else
                            {
                                throw new ExpressionException($"Expected identifier or index after '.'. Got '{Current.Text}' at position {Current.Position}.");
                            }
                        }
                        else if (Match(TokenKind.LBracket))
                        {
                            EnterDepth();
                            try
                            {
                                var indexExpr = ParseOr();
                                Expect(TokenKind.RBracket, "Expected ']' to close index expression.");
                                steps.Add(new PathStep(null, indexExpr));
                            }
                            finally
                            {
                                ExitDepth();
                            }
                        }
                        else
                        {
                            break;
                        }
                    }
                    return new PathExpr(tok.Text, steps);

                default:
                    throw new ExpressionException($"Unexpected token '{tok.Text}' at position {tok.Position}.");
            }
        }

        private static LiteralExpr ParseNumberLiteral(Token tok)
        {
            if (tok.Text.Contains('.'))
            {
                if (tok.Text.EndsWith('.') ||
                    !double.TryParse(tok.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dbl) ||
                    double.IsNaN(dbl) || double.IsInfinity(dbl))
                {
                    throw new ExpressionException($"Invalid floating-point literal '{tok.Text}' at position {tok.Position}.");
                }
                return new LiteralExpr(WorkflowValue.FromDouble(dbl));
            }

            if (!long.TryParse(tok.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var l))
                throw new ExpressionException($"Integer literal '{tok.Text}' is out of range at position {tok.Position}.");

            return new LiteralExpr(WorkflowValue.FromInt(l));
        }

        private bool Match(TokenKind kind)
        {
            if (Current.Kind != kind) return false;
            _pos++;
            return true;
        }

        private Token Consume() => _tokens[_pos++];

        private Token Expect(TokenKind kind, string message)
        {
            if (Current.Kind != kind)
                throw new ExpressionException($"{message} Got '{Current.Text}' at position {Current.Position}.");
            return Consume();
        }
    }
}
