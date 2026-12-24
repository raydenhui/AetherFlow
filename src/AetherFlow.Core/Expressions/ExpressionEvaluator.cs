using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Expressions;

public sealed record ExpressionContext(
    IReadOnlyDictionary<string, WorkflowValue> Variables,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>> NodeOutputs,
    IGameGateway Game);

public sealed class ExpressionException(string message) : Exception(message);

/// <summary>
/// Zero-dependency pure-C# Pratt parser with cached ASTs.
/// Runs completely off FFXIV's main thread.
/// </summary>
public sealed class ExpressionEvaluator
{
    private readonly ConcurrentDictionary<string, ExprNode> _cache = new(StringComparer.Ordinal);

    public async ValueTask<WorkflowValue> EvaluateAsync(string expression, ExpressionContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return WorkflowValue.Null;

        var ast = _cache.GetOrAdd(expression, static src => new Parser(src).Parse());
        return await ast.EvalAsync(ctx, ct).ConfigureAwait(false);
    }

    public async ValueTask<string> RenderTemplateAsync(string template, ExpressionContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return template;

        var sb = new StringBuilder(template.Length);
        var idx = 0;
        while (idx < template.Length)
        {
            var open = template.IndexOf("{{", idx, StringComparison.Ordinal);
            if (open < 0)
            {
                sb.Append(template, idx, template.Length - idx);
                break;
            }

            sb.Append(template, idx, open - idx);
            var close = template.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
                throw new ExpressionException("Unclosed '{{' template expression.");

            var inner = template.Substring(open + 2, close - open - 2).Trim();
            var evaluated = await EvaluateAsync(inner, ctx, ct).ConfigureAwait(false);
            sb.Append(evaluated.AsString());
            idx = close + 2;
        }

        return sb.ToString();
    }

    public async ValueTask<WorkflowValue> ResolveValueAsync(WorkflowValue raw, ExpressionContext ctx, CancellationToken ct)
    {
        if (raw.Kind != WorkflowValueKind.String || raw.StringValue is null)
            return raw;

        var text = raw.StringValue.Trim();
        if (text.StartsWith("{{", StringComparison.Ordinal) &&
            text.EndsWith("}}", StringComparison.Ordinal) &&
            text.IndexOf("{{", 2, StringComparison.Ordinal) < 0)
        {
            var inner = text[2..^2].Trim();
            return await EvaluateAsync(inner, ctx, ct).ConfigureAwait(false);
        }

        if (raw.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var rendered = await RenderTemplateAsync(raw.StringValue, ctx, ct).ConfigureAwait(false);
            return WorkflowValue.FromString(rendered);
        }

        return raw;
    }

    private enum TokenKind
    {
        Eof, Number, String, Identifier, True, False, Null,
        LParen, RParen, Comma, Dot,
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
                    while (_pos < src.Length && (char.IsDigit(src[_pos]) || src[_pos] == '.')) _pos++;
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
                    while (_pos < src.Length && (char.IsLetterOrDigit(src[_pos]) || src[_pos] is '_' or '-' or '$')) _pos++;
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

    private sealed class PathExpr(IReadOnlyList<string> segments) : ExprNode
    {
        public override ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            if (segments.Count == 0) return ValueTask.FromResult(WorkflowValue.Null);
            var root = segments[0];

            if ((root is "vars" or "$vars") && segments.Count >= 2)
            {
                return ValueTask.FromResult(ctx.Variables.TryGetValue(segments[1], out var val) ? val : WorkflowValue.Null);
            }

            if ((root is "nodes" or "$nodes") && segments.Count >= 3)
            {
                if (ctx.NodeOutputs.TryGetValue(segments[1], out var outputs) &&
                    outputs.TryGetValue(segments[2], out var val))
                    return ValueTask.FromResult(val);
                return ValueTask.FromResult(WorkflowValue.Null);
            }

            if (segments.Count == 1 && ctx.Variables.TryGetValue(root, out var direct))
                return ValueTask.FromResult(direct);

            return ValueTask.FromResult(WorkflowValue.Null);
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
                TokenKind.Minus => val.Kind == WorkflowValueKind.Int
                    ? WorkflowValue.FromInt(-val.IntValue)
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
                TokenKind.Lt => WorkflowValue.FromBool(Compare(lv, rv) < 0),
                TokenKind.LtEq => WorkflowValue.FromBool(Compare(lv, rv) <= 0),
                TokenKind.Gt => WorkflowValue.FromBool(Compare(lv, rv) > 0),
                TokenKind.GtEq => WorkflowValue.FromBool(Compare(lv, rv) >= 0),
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
            if (Math.Abs(denom) < double.Epsilon)
                throw new ExpressionException("Division by zero.");
            return WorkflowValue.FromDouble(l.AsDouble() / denom);
        }

        private static WorkflowValue EvalMod(WorkflowValue l, WorkflowValue r)
        {
            var denom = r.AsInt();
            if (denom == 0)
                throw new ExpressionException("Modulo by zero.");
            return WorkflowValue.FromInt(l.AsInt() % denom);
        }

        private static WorkflowValue EvalNum(WorkflowValue l, WorkflowValue r, Func<long, long, long> intOp, Func<double, double, double> dblOp)
        {
            if (l.Kind == WorkflowValueKind.Int && r.Kind == WorkflowValueKind.Int)
                return WorkflowValue.FromInt(intOp(l.IntValue, r.IntValue));
            return WorkflowValue.FromDouble(dblOp(l.AsDouble(), r.AsDouble()));
        }

        private static bool ValuesEqual(WorkflowValue l, WorkflowValue r)
        {
            if (l.Kind == WorkflowValueKind.Null && r.Kind == WorkflowValueKind.Null) return true;
            if (l.IsNumber && r.IsNumber) return Math.Abs(l.AsDouble() - r.AsDouble()) < 1e-9;
            if (l.Kind == WorkflowValueKind.Bool && r.Kind == WorkflowValueKind.Bool) return l.BoolValue == r.BoolValue;
            return string.Equals(l.AsString(), r.AsString(), StringComparison.Ordinal);
        }

        private static int Compare(WorkflowValue l, WorkflowValue r)
        {
            if (l.IsNumber && r.IsNumber) return l.AsDouble().CompareTo(r.AsDouble());
            return string.Compare(l.AsString(), r.AsString(), StringComparison.Ordinal);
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
                "len" => WorkflowValue.FromInt(evalArgs.Length >= 1 ? evalArgs[0].AsString().Length : 0),
                "contains" => WorkflowValue.FromBool(evalArgs.Length >= 2 && evalArgs[0].AsString().Contains(evalArgs[1].AsString(), StringComparison.OrdinalIgnoreCase)),
                "min" => evalArgs.Length >= 2 ? WorkflowValue.FromDouble(Math.Min(evalArgs[0].AsDouble(), evalArgs[1].AsDouble())) : WorkflowValue.Null,
                "max" => evalArgs.Length >= 2 ? WorkflowValue.FromDouble(Math.Max(evalArgs[0].AsDouble(), evalArgs[1].AsDouble())) : WorkflowValue.Null,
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
    }

    private sealed class Parser(string src)
    {
        private readonly List<Token> _tokens = new Lexer(src).Tokenize();
        private int _pos;

        private Token Current => _tokens[_pos];

        public ExprNode Parse()
        {
            var expr = ParseOr();
            if (Current.Kind != TokenKind.Eof)
                throw new ExpressionException($"Unexpected token '{Current.Text}' at position {Current.Position}.");
            return expr;
        }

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
            if (Current.Kind is TokenKind.Bang or TokenKind.Minus)
            {
                var op = Consume().Kind;
                return new UnaryExpr(op, ParseUnary());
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
                    return tok.Text.Contains('.')
                        ? new LiteralExpr(WorkflowValue.FromDouble(double.Parse(tok.Text, CultureInfo.InvariantCulture)))
                        : new LiteralExpr(WorkflowValue.FromInt(long.Parse(tok.Text, CultureInfo.InvariantCulture)));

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
                    Consume();
                    var inner = ParseOr();
                    Expect(TokenKind.RParen, "Expected ')' to close grouped expression.");
                    return inner;

                case TokenKind.Identifier:
                    Consume();
                    if (Match(TokenKind.LParen))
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

                    var segments = new List<string> { tok.Text };
                    while (Match(TokenKind.Dot))
                    {
                        var seg = Expect(TokenKind.Identifier, "Expected identifier after '.'.");
                        segments.Add(seg.Text);
                    }
                    return new PathExpr(segments);

                default:
                    throw new ExpressionException($"Unexpected token '{tok.Text}' at position {tok.Position}.");
            }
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
