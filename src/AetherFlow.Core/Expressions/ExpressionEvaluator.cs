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
    IGameGateway Game,
    WorkflowValue? Before = null,
    IReadOnlyDictionary<string, WorkflowValue>? LastNodeOutputs = null,
    WorkflowValue? CurrentItem = null,
    long? CurrentIndex = null,
    WorkflowValue? Trigger = null,
    TimeProvider? Time = null);

public sealed class ExpressionException(string message) : Exception(message);

/// <summary>
/// Zero-dependency pure-C# Pratt parser with bounded cached ASTs.
/// Runs completely off FFXIV's main thread.
/// </summary>
public sealed class ExpressionEvaluator
{
    public const int MaxCacheEntries = 2048;
    public const int MaxParseDepth = 128;
    public const int MaxExpressionLength = 16_384;
    public const int MaxTokenCount = 2_048;
    public const int MaxAstNodes = 2_048;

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

    internal static bool TryExtractSingleTemplateExpression(string? template, out string innerExpression)
    {
        innerExpression = string.Empty;
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return false;

        List<TemplateSegment> segments;
        try
        {
            segments = ScanTemplate(template);
        }
        catch (ExpressionException)
        {
            return false;
        }

        string? single = null;
        var exprCount = 0;
        foreach (var seg in segments)
        {
            if (seg.IsExpression)
            {
                exprCount++;
                single = seg.Text;
            }
            else if (seg.IsEscapedOpen || !string.IsNullOrWhiteSpace(seg.Text))
            {
                return false;
            }
        }

        if (exprCount == 1 && !string.IsNullOrWhiteSpace(single))
        {
            innerExpression = single;
            return true;
        }

        return false;
    }

    internal static bool TryResolveStaticItemId(
        string? expression,
        IReadOnlyDictionary<string, WorkflowVariable>? variables,
        out long itemId)
    {
        itemId = 0;
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        try
        {
            var ast = new Parser(expression).Parse();
            return TryResolveStaticInt(ast, variables, out itemId);
        }
        catch (ExpressionException)
        {
            return false;
        }
    }

    internal static void ExtractInventoryItemIds(
        string? expression,
        IReadOnlyDictionary<string, WorkflowVariable>? variables,
        Action<long> onItemId)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        try
        {
            var ast = new Parser(expression).Parse();
            WalkForInventoryCalls(ast, variables, onItemId);
        }
        catch (ExpressionException)
        {
            // Ignore malformed draft expressions during live editing auto-discovery.
        }
    }

    internal static void ExtractInventoryItemIdsFromTemplate(
        string? template,
        IReadOnlyDictionary<string, WorkflowVariable>? variables,
        Action<long> onItemId)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return;

        try
        {
            var segments = ScanTemplate(template);
            foreach (var seg in segments)
            {
                if (seg.IsExpression)
                    ExtractInventoryItemIds(seg.Text, variables, onItemId);
            }
        }
        catch (ExpressionException)
        {
            // Ignore malformed draft templates during live editing auto-discovery.
        }
    }

    /// <summary>
    /// Extracts all workflow variable names referenced by an expression (including <c>vars.foo</c>,
    /// <c>$vars.foo</c>, <c>vars["foo"]</c>, and bare variable fallbacks, while ignoring explicit
    /// workflow roots, reserved Game State namespaces, and function call names).
    /// </summary>
    public static IReadOnlySet<string> ExtractReferencedVariables(string? expression)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        ExtractReferencedVariables(expression, result);
        return result;
    }

    /// <summary>
    /// Extracts all workflow variable names referenced inside <c>{{ ... }}</c> template blocks.
    /// </summary>
    public static IReadOnlySet<string> ExtractReferencedVariablesFromTemplate(string? template)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        ExtractReferencedVariablesFromTemplate(template, result);
        return result;
    }

    internal static void ExtractReferencedVariables(string? expression, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        try
        {
            var ast = new Parser(expression).Parse();
            WalkForVariables(ast, target);
        }
        catch (ExpressionException)
        {
            // Ignore malformed draft expressions during static analysis.
        }
    }

    internal static void ExtractReferencedVariablesFromTemplate(string? template, HashSet<string> target)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return;

        try
        {
            var segments = ScanTemplate(template);
            foreach (var seg in segments)
            {
                if (seg.IsExpression)
                    ExtractReferencedVariables(seg.Text, target);
            }
        }
        catch (ExpressionException)
        {
            // Ignore malformed draft templates during static analysis.
        }
    }

    internal static void ExtractExtensionNamespaces(string? expression, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        try
        {
            var ast = new Parser(expression).Parse();
            WalkForExtensionNamespaces(ast, target);
        }
        catch (ExpressionException)
        {
            // Ignore malformed draft expressions during static analysis.
        }
    }

    internal static void ExtractExtensionNamespacesFromTemplate(string? template, HashSet<string> target)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return;

        try
        {
            var segments = ScanTemplate(template);
            foreach (var seg in segments)
            {
                if (seg.IsExpression)
                    ExtractExtensionNamespaces(seg.Text, target);
            }
        }
        catch (ExpressionException)
        {
            // Ignore malformed draft templates during static analysis.
        }
    }

    private static void WalkForExtensionNamespaces(ExprNode node, HashSet<string> target)
    {
        switch (node)
        {
            case IdentifierExpr or MemberExpr or IndexExpr:
                var (root, steps) = UnwindAccessChain(node);
                for (var i = 0; i < steps.Count; i++)
                {
                    if (steps[i].IndexExpr is not null)
                        WalkForExtensionNamespaces(steps[i].IndexExpr!, target);
                }

                if (root is IdentifierExpr id)
                {
                    if (string.Equals(id.Name, "ext", StringComparison.OrdinalIgnoreCase) && steps.Count >= 1)
                    {
                        var ns = steps[0].PropertyName;
                        if (ns is null && steps[0].IndexExpr is LiteralExpr { Value.Kind: WorkflowValueKind.String } nsLit)
                            ns = nsLit.Value.StringValue;

                        if (!string.IsNullOrWhiteSpace(ns))
                            target.Add(ns.Trim());
                    }
                }
                else
                {
                    WalkForExtensionNamespaces(root, target);
                }
                break;

            case InvokeExpr invoke:
                for (var i = 0; i < invoke.Args.Count; i++)
                    WalkForExtensionNamespaces(invoke.Args[i], target);

                if (invoke.Target is MemberExpr or IndexExpr)
                {
                    var (callRoot, callSteps) = UnwindAccessChain(invoke.Target);
                    for (var i = 0; i < callSteps.Count; i++)
                    {
                        if (callSteps[i].IndexExpr is not null)
                            WalkForExtensionNamespaces(callSteps[i].IndexExpr!, target);
                    }
                    if (callRoot is not IdentifierExpr)
                        WalkForExtensionNamespaces(callRoot, target);
                }
                else if (invoke.Target is not IdentifierExpr)
                {
                    WalkForExtensionNamespaces(invoke.Target, target);
                }
                break;

            case UnaryExpr unary:
                WalkForExtensionNamespaces(unary.Operand, target);
                break;

            case BinaryExpr binary:
                WalkForExtensionNamespaces(binary.Left, target);
                WalkForExtensionNamespaces(binary.Right, target);
                break;

            case TernaryExpr ternary:
                WalkForExtensionNamespaces(ternary.Condition, target);
                WalkForExtensionNamespaces(ternary.WhenTrue, target);
                WalkForExtensionNamespaces(ternary.WhenFalse, target);
                break;
        }
    }

    private static void WalkForVariables(ExprNode node, HashSet<string> target)
    {
        switch (node)
        {
            case IdentifierExpr or MemberExpr or IndexExpr:
                var (root, steps) = UnwindAccessChain(node);
                for (var i = 0; i < steps.Count; i++)
                {
                    if (steps[i].IndexExpr is not null)
                        WalkForVariables(steps[i].IndexExpr!, target);
                }

                if (root is IdentifierExpr id)
                {
                    if (string.Equals(id.Name, "vars", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(id.Name, "$vars", StringComparison.OrdinalIgnoreCase))
                    {
                        if (steps.Count >= 1)
                        {
                            var key = steps[0].PropertyName;
                            if (key is null && steps[0].IndexExpr is LiteralExpr { Value.Kind: WorkflowValueKind.String } keyLit)
                                key = keyLit.Value.StringValue;

                            if (!string.IsNullOrWhiteSpace(key))
                                target.Add(key.Trim());
                        }
                    }
                    else if (!ExpressionCatalog.IsExplicitWorkflowRoot(id.Name) &&
                             !ExpressionCatalog.IsReservedNamespace(id.Name))
                    {
                        target.Add(id.Name);
                    }
                }
                else
                {
                    WalkForVariables(root, target);
                }
                break;

            case InvokeExpr invoke:
                for (var i = 0; i < invoke.Args.Count; i++)
                    WalkForVariables(invoke.Args[i], target);

                // Do not treat callee function/namespace names as bare variables, but still walk
                // any dynamic index expressions or nested calls inside the target chain.
                if (invoke.Target is MemberExpr or IndexExpr)
                {
                    var (callRoot, callSteps) = UnwindAccessChain(invoke.Target);
                    for (var i = 0; i < callSteps.Count; i++)
                    {
                        if (callSteps[i].IndexExpr is not null)
                            WalkForVariables(callSteps[i].IndexExpr!, target);
                    }
                    if (callRoot is not IdentifierExpr)
                        WalkForVariables(callRoot, target);
                }
                else if (invoke.Target is not IdentifierExpr)
                {
                    WalkForVariables(invoke.Target, target);
                }
                break;

            case UnaryExpr unary:
                WalkForVariables(unary.Operand, target);
                break;

            case BinaryExpr binary:
                WalkForVariables(binary.Left, target);
                WalkForVariables(binary.Right, target);
                break;

            case TernaryExpr ternary:
                WalkForVariables(ternary.Condition, target);
                WalkForVariables(ternary.WhenTrue, target);
                WalkForVariables(ternary.WhenFalse, target);
                break;
        }
    }

    private static void WalkForInventoryCalls(
        ExprNode node,
        IReadOnlyDictionary<string, WorkflowVariable>? variables,
        Action<long> onItemId)
    {
        switch (node)
        {
            case InvokeExpr invoke:
                if (TryExtractDottedName(invoke.Target, out var segs) && IsInventoryCall(segs) && invoke.Args.Count >= 1)
                {
                    if (TryResolveStaticInt(invoke.Args[0], variables, out var id))
                        onItemId(id);
                }

                WalkForInventoryCalls(invoke.Target, variables, onItemId);
                for (var i = 0; i < invoke.Args.Count; i++)
                    WalkForInventoryCalls(invoke.Args[i], variables, onItemId);
                break;

            case UnaryExpr unary:
                WalkForInventoryCalls(unary.Operand, variables, onItemId);
                break;

            case BinaryExpr binary:
                WalkForInventoryCalls(binary.Left, variables, onItemId);
                WalkForInventoryCalls(binary.Right, variables, onItemId);
                break;

            case TernaryExpr ternary:
                WalkForInventoryCalls(ternary.Condition, variables, onItemId);
                WalkForInventoryCalls(ternary.WhenTrue, variables, onItemId);
                WalkForInventoryCalls(ternary.WhenFalse, variables, onItemId);
                break;

            case MemberExpr member:
                WalkForInventoryCalls(member.Target, variables, onItemId);
                break;

            case IndexExpr idx:
                WalkForInventoryCalls(idx.Target, variables, onItemId);
                WalkForInventoryCalls(idx.Index, variables, onItemId);
                break;
        }
    }

    /// <summary>
    /// Returns true when the expression invokes any micro-dispatched IGameGateway function
    /// (itemCount / inventory.*), allowing triggers to enforce a safer poll floor when not served from WatchedItems.
    /// </summary>
    public static bool UsesGatewayDispatch(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        try
        {
            var ast = new Parser(expression).Parse();
            return AstContainsGatewayDispatch(ast);
        }
        catch (ExpressionException)
        {
            return false;
        }
    }

    private static bool AstContainsGatewayDispatch(ExprNode node) => node switch
    {
        InvokeExpr invoke =>
            (TryExtractDottedName(invoke.Target, out var segs) && IsInventoryCall(segs))
            || AstContainsGatewayDispatch(invoke.Target)
            || invoke.Args.Any(AstContainsGatewayDispatch),
        UnaryExpr unary => AstContainsGatewayDispatch(unary.Operand),
        BinaryExpr binary => AstContainsGatewayDispatch(binary.Left) || AstContainsGatewayDispatch(binary.Right),
        TernaryExpr ternary => AstContainsGatewayDispatch(ternary.Condition)
            || AstContainsGatewayDispatch(ternary.WhenTrue)
            || AstContainsGatewayDispatch(ternary.WhenFalse),
        MemberExpr member => AstContainsGatewayDispatch(member.Target),
        IndexExpr idx => AstContainsGatewayDispatch(idx.Target) || AstContainsGatewayDispatch(idx.Index),
        _ => false
    };

    private static bool IsInventoryCall(IReadOnlyList<string> segments)
    {
        if (segments.Count == 1)
            return string.Equals(segments[0], "itemCount", StringComparison.OrdinalIgnoreCase);

        if (segments.Count == 2 && string.Equals(segments[0], "inventory", StringComparison.OrdinalIgnoreCase))
        {
            return segments[1].ToLowerInvariant() is "count" or "nq" or "hq" or "has";
        }

        return false;
    }

    private static bool TryResolveStaticInt(
        ExprNode node,
        IReadOnlyDictionary<string, WorkflowVariable>? variables,
        out long value)
    {
        value = 0;
        switch (node)
        {
            case LiteralExpr lit:
                return TryExtractStaticIntFromValue(lit.Value, out value);

            case UnaryExpr unary when unary.Op == TokenKind.Plus:
                return TryResolveStaticInt(unary.Operand, variables, out value);

            case IdentifierExpr or MemberExpr or IndexExpr:
                if (variables is null)
                    return false;

                var (root, steps) = UnwindAccessChain(node);
                if (root is not IdentifierExpr id)
                    return false;

                if (steps.Count == 1 &&
                    (string.Equals(id.Name, "vars", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(id.Name, "$vars", StringComparison.OrdinalIgnoreCase)))
                {
                    var key = steps[0].PropertyName;
                    if (key is null && steps[0].IndexExpr is LiteralExpr { Value.Kind: WorkflowValueKind.String } keyLit)
                        key = keyLit.Value.StringValue;

                    if (key is not null && variables.TryGetValue(key, out var varDef))
                        return TryExtractStaticIntFromValue(varDef.Default, out value);
                    return false;
                }

                if (steps.Count == 0 &&
                    !ExpressionCatalog.IsExplicitWorkflowRoot(id.Name) &&
                    !ExpressionCatalog.IsReservedNamespace(id.Name) &&
                    variables.TryGetValue(id.Name, out var bareDef))
                {
                    return TryExtractStaticIntFromValue(bareDef.Default, out value);
                }

                return false;

            default:
                return false;
        }
    }

    private static bool TryExtractStaticIntFromValue(WorkflowValue val, out long result)
    {
        result = 0;
        switch (val.Kind)
        {
            case WorkflowValueKind.Int:
                result = val.IntValue;
                return true;

            case WorkflowValueKind.Double:
                if (double.IsFinite(val.DoubleValue) &&
                    Math.Abs(val.DoubleValue - Math.Truncate(val.DoubleValue)) < 1e-9)
                {
                    result = (long)val.DoubleValue;
                    return true;
                }
                return false;

            case WorkflowValueKind.String:
                return !string.IsNullOrWhiteSpace(val.StringValue) &&
                       long.TryParse(val.StringValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

            default:
                return false;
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
        AndAnd, OrOr,
        Question, QuestionQuestion, Colon
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position);

    private sealed class Lexer(string src)
    {
        private int _pos;

        public List<Token> Tokenize()
        {
            if (src.Length > MaxExpressionLength)
                throw new ExpressionException($"Expression exceeds maximum length of {MaxExpressionLength} characters.");

            var tokens = new List<Token>();
            while (true)
            {
                SkipWhitespace();
                if (_pos >= src.Length)
                {
                    tokens.Add(new Token(TokenKind.Eof, string.Empty, _pos));
                    return tokens;
                }

                if (tokens.Count >= MaxTokenCount)
                    throw new ExpressionException($"Expression exceeds maximum token count of {MaxTokenCount}.");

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
                case '?' when next == '?': _pos++; return new Token(TokenKind.QuestionQuestion, "??", start);
                case '?': return new Token(TokenKind.Question, "?", start);
                case ':': return new Token(TokenKind.Colon, ":", start);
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
        public abstract int Height { get; }

        public abstract ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct);
    }

    private sealed class LiteralExpr(WorkflowValue value) : ExprNode
    {
        public override int Height => 0;
        public WorkflowValue Value => value;

        public override ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct) => ValueTask.FromResult(value);
    }

    private readonly record struct PathStep(string? PropertyName, ExprNode? IndexExpr);

    private sealed class IdentifierExpr(string name) : ExprNode
    {
        public override int Height => 0;
        public string Name => name;

        public override ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
            => EvaluateAccessChainAsync(this, ctx, ct);
    }

    private static (ExprNode Root, PathStep[] Steps) AppendAccessStep(ExprNode target, PathStep tail)
    {
        if (target is MemberExpr m)
        {
            var prev = m.Chain.Steps;
            var next = new PathStep[prev.Length + 1];
            Array.Copy(prev, next, prev.Length);
            next[prev.Length] = tail;
            return (m.Chain.Root, next);
        }

        if (target is IndexExpr idx)
        {
            var prev = idx.Chain.Steps;
            var next = new PathStep[prev.Length + 1];
            Array.Copy(prev, next, prev.Length);
            next[prev.Length] = tail;
            return (idx.Chain.Root, next);
        }

        return (target, [tail]);
    }

    private sealed class MemberExpr(ExprNode target, string propertyName) : ExprNode
    {
        public override int Height { get; } = target.Height + 1;
        public ExprNode Target => target;
        public string PropertyName => propertyName;
        public (ExprNode Root, PathStep[] Steps) Chain { get; } = AppendAccessStep(target, new PathStep(propertyName, null));

        public override ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
            => EvaluateAccessChainAsync(Chain.Root, Chain.Steps, ctx, ct);
    }

    private sealed class IndexExpr(ExprNode target, ExprNode index) : ExprNode
    {
        public override int Height { get; } = Math.Max(target.Height, index.Height) + 1;
        public ExprNode Target => target;
        public ExprNode Index => index;
        public (ExprNode Root, PathStep[] Steps) Chain { get; } = AppendAccessStep(target, new PathStep(null, index));

        public override ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
            => EvaluateAccessChainAsync(Chain.Root, Chain.Steps, ctx, ct);
    }

    private static (ExprNode Root, IReadOnlyList<PathStep> Steps) UnwindAccessChain(ExprNode node) => node switch
    {
        MemberExpr m => (m.Chain.Root, m.Chain.Steps),
        IndexExpr idx => (idx.Chain.Root, idx.Chain.Steps),
        _ => (node, [])
    };

    private static string[]? ExtractDottedNameSegments(ExprNode node)
    {
        if (node is IdentifierExpr id)
            return [id.Name];

        if (node is MemberExpr m && m.Chain.Root is IdentifierExpr rootId)
        {
            var steps = m.Chain.Steps;
            for (var i = 0; i < steps.Length; i++)
            {
                if (steps[i].PropertyName is null)
                    return null;
            }

            var segments = new string[steps.Length + 1];
            segments[0] = rootId.Name;
            for (var i = 0; i < steps.Length; i++)
                segments[i + 1] = steps[i].PropertyName!;
            return segments;
        }

        return null;
    }

    private static bool TryExtractDottedName(ExprNode node, out string[] segments)
    {
        var extracted = ExtractDottedNameSegments(node);
        if (extracted is null)
        {
            segments = [];
            return false;
        }

        segments = extracted;
        return true;
    }

    private static ValueTask<WorkflowValue> EvaluateAccessChainAsync(ExprNode node, ExpressionContext ctx, CancellationToken ct)
    {
        var (root, steps) = UnwindAccessChain(node);
        return EvaluateAccessChainAsync(root, steps, ctx, ct);
    }

    private static async ValueTask<WorkflowValue> EvaluateAccessChainAsync(ExprNode root, IReadOnlyList<PathStep> steps, ExpressionContext ctx, CancellationToken ct)
    {

        if (root is IdentifierExpr id)
        {
            var rootName = id.Name;

            // Tier 1: Explicit workflow roots (highest precedence; never shadowed by variables).
            if (ExpressionCatalog.IsExplicitWorkflowRoot(rootName))
            {
                if (string.Equals(rootName, "vars", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rootName, "$vars", StringComparison.OrdinalIgnoreCase))
                {
                    if (steps.Count < 1)
                        return WorkflowValue.Null;

                    var varName = await ResolveStepKeyAsync(steps[0], ctx, ct).ConfigureAwait(false);
                    if (varName is null || !ctx.Variables.TryGetValue(varName, out var varVal))
                        return WorkflowValue.Null;

                    return steps.Count == 1
                        ? varVal
                        : await TraverseJsonAsync(varVal, steps, 1, ctx, ct).ConfigureAwait(false);
                }

                if (string.Equals(rootName, "nodes", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rootName, "$nodes", StringComparison.OrdinalIgnoreCase))
                {
                    if (steps.Count < 1)
                        return WorkflowValue.Null;

                    var nodeId = await ResolveStepKeyAsync(steps[0], ctx, ct).ConfigureAwait(false);
                    if (nodeId is null || !ctx.NodeOutputs.TryGetValue(nodeId, out var outputs))
                        return WorkflowValue.Null;

                    if (steps.Count == 1)
                        return WorkflowValue.FromDictionary(outputs);

                    var outputKey = await ResolveStepKeyAsync(steps[1], ctx, ct).ConfigureAwait(false);
                    if (outputKey is null || !outputs.TryGetValue(outputKey, out var outVal))
                        return WorkflowValue.Null;

                    return steps.Count == 2
                        ? outVal
                        : await TraverseJsonAsync(outVal, steps, 2, ctx, ct).ConfigureAwait(false);
                }

                if (string.Equals(rootName, "$node", StringComparison.OrdinalIgnoreCase))
                {
                    if (steps.Count < 1)
                        return WorkflowValue.Null;

                    var nodeId = await ResolveStepKeyAsync(steps[0], ctx, ct).ConfigureAwait(false);
                    if (nodeId is null || !ctx.NodeOutputs.TryGetValue(nodeId, out var outputs))
                        return WorkflowValue.Null;

                    if (steps.Count == 1)
                    {
                        var wrapper = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                        {
                            ["json"] = WorkflowValue.FromDictionary(outputs)
                        };
                        return WorkflowValue.FromDictionary(wrapper);
                    }

                    var nextKey = await ResolveStepKeyAsync(steps[1], ctx, ct).ConfigureAwait(false);
                    if (string.Equals(nextKey, "json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (steps.Count == 2)
                            return WorkflowValue.FromDictionary(outputs);

                        var outputKey = await ResolveStepKeyAsync(steps[2], ctx, ct).ConfigureAwait(false);
                        if (outputKey is null || !outputs.TryGetValue(outputKey, out var outVal))
                            return WorkflowValue.Null;

                        return steps.Count == 3
                            ? outVal
                            : await TraverseJsonAsync(outVal, steps, 3, ctx, ct).ConfigureAwait(false);
                    }

                    if (nextKey is null || !outputs.TryGetValue(nextKey, out var directVal))
                        return WorkflowValue.Null;

                    return steps.Count == 2
                        ? directVal
                        : await TraverseJsonAsync(directVal, steps, 2, ctx, ct).ConfigureAwait(false);
                }

                if (string.Equals(rootName, "$json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rootName, "$prev", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.LastNodeOutputs is null)
                        return WorkflowValue.Null;

                    if (steps.Count == 0)
                        return WorkflowValue.FromDictionary(ctx.LastNodeOutputs);

                    var firstKey = await ResolveStepKeyAsync(steps[0], ctx, ct).ConfigureAwait(false);
                    if (firstKey is null || !ctx.LastNodeOutputs.TryGetValue(firstKey, out var outVal))
                        return WorkflowValue.Null;

                    return steps.Count == 1
                        ? outVal
                        : await TraverseJsonAsync(outVal, steps, 1, ctx, ct).ConfigureAwait(false);
                }

                if (string.Equals(rootName, "$item", StringComparison.OrdinalIgnoreCase))
                {
                    WorkflowValue itemVal;
                    if (ctx.CurrentItem is { } activeItem)
                        itemVal = activeItem;
                    else if (ctx.Variables.TryGetValue("item", out var varItem))
                        itemVal = varItem;
                    else
                        return WorkflowValue.Null;

                    return steps.Count == 0
                        ? itemVal
                        : await TraverseJsonAsync(itemVal, steps, 0, ctx, ct).ConfigureAwait(false);
                }

                if (string.Equals(rootName, "$index", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.CurrentIndex is { } activeIdx)
                        return WorkflowValue.FromInt(activeIdx);
                    return ctx.Variables.TryGetValue("index", out var varIdx) ? varIdx : WorkflowValue.Null;
                }

                if (string.Equals(rootName, "$before", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.Before is not { } beforeVal || beforeVal.Kind == WorkflowValueKind.Null)
                        return WorkflowValue.Null;

                    return steps.Count == 0
                        ? beforeVal
                        : await TraverseJsonAsync(beforeVal, steps, 0, ctx, ct).ConfigureAwait(false);
                }

                if (string.Equals(rootName, "$trigger", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.Trigger is not { } trigVal || trigVal.Kind == WorkflowValueKind.Null)
                        return WorkflowValue.Null;

                    return steps.Count == 0
                        ? trigVal
                        : await TraverseJsonAsync(trigVal, steps, 0, ctx, ct).ConfigureAwait(false);
                }
                return WorkflowValue.Null;
            }

            // Tier 2: Reserved Game State namespaces (checked before bare variable fallback).
            if (ExpressionCatalog.IsReservedNamespace(rootName))
            {
                if (steps.Count == 0)
                    return WorkflowValue.Null;

                var resolvedKeys = new string[steps.Count];
                for (var i = 0; i < steps.Count; i++)
                {
                    var key = await ResolveStepKeyAsync(steps[i], ctx, ct).ConfigureAwait(false);
                    if (key is null)
                        return WorkflowValue.Null;
                    resolvedKeys[i] = key;
                }

                if (!TryResolveGameStateProperty(rootName, resolvedKeys, ctx.Game.LatestSnapshot, out var propVal, out var consumed))
                    return WorkflowValue.Null;

                return consumed >= steps.Count
                    ? propVal
                    : await TraverseJsonAsync(propVal, steps, consumed, ctx, ct).ConfigureAwait(false);
            }

            // Tier 3: Bare variable fallback.
            if (!ctx.Variables.TryGetValue(rootName, out var bareVal))
                return WorkflowValue.Null;

            return steps.Count == 0
                ? bareVal
                : await TraverseJsonAsync(bareVal, steps, 0, ctx, ct).ConfigureAwait(false);
        }

        // Postfix member/index access on an arbitrary primary expression (e.g. (vars.obj).a[0] or fn().field).
        var targetVal = await root.EvalAsync(ctx, ct).ConfigureAwait(false);
        return steps.Count == 0
            ? targetVal
            : await TraverseJsonAsync(targetVal, steps, 0, ctx, ct).ConfigureAwait(false);
    }

    private static bool TryResolveGameStateProperty(
        string ns,
        IReadOnlyList<string> keys,
        GameStateSnapshot snap,
        out WorkflowValue value,
        out int consumedSteps)
    {
        value = WorkflowValue.Null;
        consumedSteps = 0;
        if (keys.Count == 0)
            return false;

        var first = keys[0].ToLowerInvariant();
        switch (ns.ToLowerInvariant())
        {
            case "character":
                switch (first)
                {
                    case "gil":
                        value = WorkflowValue.FromInt(snap.Gil);
                        consumedSteps = 1;
                        return true;
                    case "isloggedin":
                        value = WorkflowValue.FromBool(snap.IsLoggedIn);
                        consumedSteps = 1;
                        return true;
                    case "isdead":
                        value = WorkflowValue.FromBool(snap.IsDead);
                        consumedSteps = 1;
                        return true;
                    case "isincombat":
                        value = WorkflowValue.FromBool(snap.IsInCombat);
                        consumedSteps = 1;
                        return true;
                    case "ismounted":
                        value = WorkflowValue.FromBool(snap.IsMounted);
                        consumedSteps = 1;
                        return true;
                    case "isoccupied":
                        value = WorkflowValue.FromBool(snap.IsOccupied);
                        consumedSteps = 1;
                        return true;
                    case "isincutscene":
                        value = WorkflowValue.FromBool(snap.IsInCutscene);
                        consumedSteps = 1;
                        return true;
                    case "clientlanguage":
                        value = WorkflowValue.FromString(snap.ClientLanguage ?? "en");
                        consumedSteps = 1;
                        return true;
                    case "pos":
                        if (keys.Count >= 2)
                        {
                            switch (keys[1].ToLowerInvariant())
                            {
                                case "x":
                                    value = WorkflowValue.FromDouble(snap.PlayerPosition.X);
                                    consumedSteps = 2;
                                    return true;
                                case "y":
                                    value = WorkflowValue.FromDouble(snap.PlayerPosition.Y);
                                    consumedSteps = 2;
                                    return true;
                                case "z":
                                    value = WorkflowValue.FromDouble(snap.PlayerPosition.Z);
                                    consumedSteps = 2;
                                    return true;
                                default:
                                    return false;
                            }
                        }

                        var posJson = string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"x\":{snap.PlayerPosition.X},\"y\":{snap.PlayerPosition.Y},\"z\":{snap.PlayerPosition.Z}}}");
                        value = WorkflowValue.FromJson(posJson);
                        consumedSteps = 1;
                        return true;
                    default:
                        return false;
                }

            case "world":
                switch (first)
                {
                    case "territoryid":
                        value = WorkflowValue.FromInt(snap.TerritoryType);
                        consumedSteps = 1;
                        return true;
                    case "isbetweenareas":
                        value = WorkflowValue.FromBool(snap.IsBetweenAreas);
                        consumedSteps = 1;
                        return true;
                    case "isboundbyduty":
                        value = WorkflowValue.FromBool(snap.IsBoundByDuty);
                        consumedSteps = 1;
                        return true;
                    default:
                        return false;
                }

            case "target":
                switch (first)
                {
                    case "dataid":
                        value = WorkflowValue.FromInt(snap.TargetDataId);
                        consumedSteps = 1;
                        return true;
                    case "name":
                        value = WorkflowValue.FromString(snap.TargetName);
                        consumedSteps = 1;
                        return true;
                    case "distance":
                        value = WorkflowValue.FromDouble(snap.TargetDistance);
                        consumedSteps = 1;
                        return true;
                    default:
                        return false;
                }

            case "leves":
                switch (first)
                {
                    case "allowances":
                        value = WorkflowValue.FromInt(snap.LeveAllowances);
                        consumedSteps = 1;
                        return true;
                    case "accepted":
                        value = WorkflowValue.FromInt(snap.AcceptedLeveQuests);
                        consumedSteps = 1;
                        return true;
                    default:
                        return false;
                }

            case "ui":
                if (first == "isdutypopped")
                {
                    value = WorkflowValue.FromBool(snap.IsDutyPopped);
                    consumedSteps = 1;
                    return true;
                }
                return false;

            case "crafting":
                if (first == "iscrafting")
                {
                    value = WorkflowValue.FromBool(snap.ActiveConditions.Contains("Crafting"));
                    consumedSteps = 1;
                    return true;
                }
                return false;

            case "ext":
                if (keys.Count >= 2 && snap.ExtensionValues is not null)
                {
                    if (TryGetCaseInsensitive(snap.ExtensionValues, keys[0], out var extBag) &&
                        extBag is not null &&
                        TryGetCaseInsensitive(extBag, keys[1], out var extVal))
                    {
                        value = extVal;
                        consumedSteps = 2;
                        return true;
                    }
                }
                return false;

            default:
                return false;
        }
    }

    private static bool TryGetCaseInsensitive<TValue>(
        IReadOnlyDictionary<string, TValue> dict,
        string key,
        out TValue value)
    {
        if (dict.TryGetValue(key, out value!))
            return true;

        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }

        value = default!;
        return false;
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
        if (!value.TryGetJsonRoot(out var element))
            return WorkflowValue.Null;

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

    private sealed class UnaryExpr(TokenKind op, ExprNode operand) : ExprNode
    {
        public override int Height { get; } = operand.Height + 1;
        public TokenKind Op => op;
        public ExprNode Operand => operand;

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

    private sealed class TernaryExpr(ExprNode condition, ExprNode whenTrue, ExprNode whenFalse) : ExprNode
    {
        public override int Height { get; } = Math.Max(condition.Height, Math.Max(whenTrue.Height, whenFalse.Height)) + 1;
        public ExprNode Condition => condition;
        public ExprNode WhenTrue => whenTrue;
        public ExprNode WhenFalse => whenFalse;

        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            var cond = await condition.EvalAsync(ctx, ct).ConfigureAwait(false);
            return cond.AsBool()
                ? await whenTrue.EvalAsync(ctx, ct).ConfigureAwait(false)
                : await whenFalse.EvalAsync(ctx, ct).ConfigureAwait(false);
        }
    }

    private sealed class BinaryExpr(TokenKind op, ExprNode left, ExprNode right) : ExprNode
    {
        public override int Height { get; } = Math.Max(left.Height, right.Height) + 1;
        public ExprNode Left => left;
        public ExprNode Right => right;

        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            if (op == TokenKind.QuestionQuestion)
            {
                var l = await left.EvalAsync(ctx, ct).ConfigureAwait(false);
                if (l.Kind != WorkflowValueKind.Null) return l;
                return await right.EvalAsync(ctx, ct).ConfigureAwait(false);
            }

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
                TokenKind.EqEq => WorkflowValue.FromBool(ExpressionDataHelpers.ValuesEqual(lv, rv)),
                TokenKind.BangEq => WorkflowValue.FromBool(!ExpressionDataHelpers.ValuesEqual(lv, rv)),
                TokenKind.Lt => WorkflowValue.FromBool(ExpressionDataHelpers.TryCompare(lv, rv, out var c1) && c1 < 0),
                TokenKind.LtEq => WorkflowValue.FromBool(ExpressionDataHelpers.TryCompare(lv, rv, out var c2) && c2 <= 0),
                TokenKind.Gt => WorkflowValue.FromBool(ExpressionDataHelpers.TryCompare(lv, rv, out var c3) && c3 > 0),
                TokenKind.GtEq => WorkflowValue.FromBool(ExpressionDataHelpers.TryCompare(lv, rv, out var c4) && c4 >= 0),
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
    }

    private sealed class InvokeExpr : ExprNode
    {
        private readonly ExprNode _target;
        private readonly IReadOnlyList<ExprNode> _args;
        private readonly string[]? _calleeSegments;
        private readonly string? _singleLower;
        private readonly string? _fullName;
        private readonly string? _nsLower;
        private readonly string? _memberLower;
        private readonly string[]? _subKeys;

        public InvokeExpr(ExprNode target, IReadOnlyList<ExprNode> args)
        {
            _target = target;
            _args = args;
            Height = ComputeHeight(target, args);
            _calleeSegments = ExtractDottedNameSegments(target);
            if (_calleeSegments is { Length: 1 })
            {
                _singleLower = _calleeSegments[0].ToLowerInvariant();
            }
            else if (_calleeSegments is { Length: >= 2 })
            {
                _fullName = string.Join('.', _calleeSegments);
                _nsLower = _calleeSegments[0].ToLowerInvariant();
                if (_calleeSegments.Length == 2)
                    _memberLower = _calleeSegments[1].ToLowerInvariant();
                _subKeys = _calleeSegments[1..];
            }
        }

        public override int Height { get; }
        public ExprNode Target => _target;
        public IReadOnlyList<ExprNode> Args => _args;

        private static int ComputeHeight(ExprNode target, IReadOnlyList<ExprNode> args)
        {
            var max = target.Height;
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i].Height > max)
                    max = args[i].Height;
            }
            return max + 1;
        }

        public override async ValueTask<WorkflowValue> EvalAsync(ExpressionContext ctx, CancellationToken ct)
        {
            if (_calleeSegments is null)
                throw new ExpressionException("Expression target is not callable.");

            var evalArgs = new WorkflowValue[_args.Count];
            for (var i = 0; i < _args.Count; i++)
                evalArgs[i] = await _args[i].EvalAsync(ctx, ct).ConfigureAwait(false);

            var snap = ctx.Game.LatestSnapshot;

            if (_calleeSegments.Length == 1)
            {
                var name = _calleeSegments[0];
                var lower = _singleLower!;
                if (lower == "$node")
                {
                    if (evalArgs.Length < 1)
                        throw new ExpressionException("$node(nodeId) requires 1 argument.");
                    var nodeId = evalArgs[0].AsString();
                    if (!ctx.NodeOutputs.TryGetValue(nodeId, out var outputs))
                        return WorkflowValue.Null;
                    var wrapper = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                    {
                        ["json"] = WorkflowValue.FromDictionary(outputs)
                    };
                    return WorkflowValue.FromDictionary(wrapper);
                }

                if (ExpressionDataHelpers.TryInvoke(lower, evalArgs, out var helperVal))
                    return helperVal;

                if (string.Equals(lower, "now", StringComparison.Ordinal))
                {
                    if (evalArgs.Length != 0)
                        throw new ExpressionException("now() takes no arguments.");
                    return WorkflowValue.FromInt((ctx.Time ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds());
                }

                return lower switch
                {
                    "itemcount" => await EvalItemCountAsync(evalArgs, ctx, ct, "itemCount").ConfigureAwait(false),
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
                    "distanceto" => EvalDistance(evalArgs, snap, "distanceTo"),
                    "len" => EvalLen(evalArgs),
                    "contains" => WorkflowValue.FromBool(evalArgs.Length >= 2 && evalArgs[0].AsString().Contains(evalArgs[1].AsString(), StringComparison.OrdinalIgnoreCase)),
                    "min" => EvalMin(evalArgs),
                    "max" => EvalMax(evalArgs),
                    _ => throw new ExpressionException($"Unknown function '{name}'.")
                };
            }

            var fullName = _fullName!;
            var ns = _nsLower!;
            if (_calleeSegments.Length == 2)
            {
                switch ((ns, _memberLower!))
                {
                    case ("character", "hascondition"):
                        return WorkflowValue.FromBool(evalArgs.Length >= 1 && snap.ActiveConditions.Contains(evalArgs[0].AsString()));
                    case ("world", "distanceto"):
                        return EvalDistance(evalArgs, snap, "world.distanceTo");
                    case ("inventory", "count"):
                        return await EvalItemCountAsync(evalArgs, ctx, ct, "inventory.count").ConfigureAwait(false);
                    case ("inventory", "nq"):
                        return await EvalInventoryNqAsync(evalArgs, ctx, ct).ConfigureAwait(false);
                    case ("inventory", "hq"):
                        return await EvalInventoryHqAsync(evalArgs, ctx, ct).ConfigureAwait(false);
                    case ("inventory", "has"):
                        return await EvalInventoryHasAsync(evalArgs, ctx, ct).ConfigureAwait(false);
                    case ("ui", "addonvisible"):
                        return WorkflowValue.FromBool(evalArgs.Length >= 1 && snap.VisibleAddons.Contains(evalArgs[0].AsString()));
                }
            }

            // Zero-arg call tolerance for canonical namespaced properties (e.g. character.gil() -> character.gil).
            if (ExpressionCatalog.IsReservedNamespace(ns))
            {
                var subKeys = _subKeys!;
                if (TryResolveGameStateProperty(ns, subKeys, snap, out var propVal, out var consumed) &&
                    consumed == subKeys.Length)
                {
                    if (evalArgs.Length > 0)
                        throw new ExpressionException($"Property '{fullName}' does not accept arguments.");
                    return propVal;
                }
            }

            throw new ExpressionException($"Unknown function '{fullName}'.");
        }

        private static async ValueTask<WorkflowValue> EvalItemCountAsync(
            WorkflowValue[] evalArgs,
            ExpressionContext ctx,
            CancellationToken ct,
            string fnName)
        {
            if (evalArgs.Length < 1)
                throw new ExpressionException($"{fnName}(itemId[, hqOnly]) requires at least 1 argument.");
            var itemId = (uint)Math.Max(0, evalArgs[0].AsInt());
            var hqOnly = evalArgs.Length >= 2 && evalArgs[1].AsBool();
            var count = await ctx.Game.GetItemCountAsync(itemId, hqOnly, ct).ConfigureAwait(false);
            return WorkflowValue.FromInt(count);
        }

        private static async ValueTask<WorkflowValue> EvalInventoryNqAsync(
            WorkflowValue[] evalArgs,
            ExpressionContext ctx,
            CancellationToken ct)
        {
            if (evalArgs.Length < 1)
                throw new ExpressionException("inventory.nq(itemId) requires 1 argument.");
            var itemId = (uint)Math.Max(0, evalArgs[0].AsInt());
            var total = await ctx.Game.GetItemCountAsync(itemId, hqOnly: false, ct).ConfigureAwait(false);
            var hq = await ctx.Game.GetItemCountAsync(itemId, hqOnly: true, ct).ConfigureAwait(false);
            return WorkflowValue.FromInt(Math.Max(0, total - hq));
        }

        private static async ValueTask<WorkflowValue> EvalInventoryHqAsync(
            WorkflowValue[] evalArgs,
            ExpressionContext ctx,
            CancellationToken ct)
        {
            if (evalArgs.Length < 1)
                throw new ExpressionException("inventory.hq(itemId) requires 1 argument.");
            var itemId = (uint)Math.Max(0, evalArgs[0].AsInt());
            var hq = await ctx.Game.GetItemCountAsync(itemId, hqOnly: true, ct).ConfigureAwait(false);
            return WorkflowValue.FromInt(hq);
        }

        private static async ValueTask<WorkflowValue> EvalInventoryHasAsync(
            WorkflowValue[] evalArgs,
            ExpressionContext ctx,
            CancellationToken ct)
        {
            if (evalArgs.Length < 1)
                throw new ExpressionException("inventory.has(itemId[, minQty[, hqOnly]]) requires at least 1 argument.");
            var itemId = (uint)Math.Max(0, evalArgs[0].AsInt());
            var minQty = evalArgs.Length >= 2 ? evalArgs[1].AsInt(1) : 1L;
            var hqOnly = evalArgs.Length >= 3 && evalArgs[2].AsBool();
            var count = await ctx.Game.GetItemCountAsync(itemId, hqOnly, ct).ConfigureAwait(false);
            return WorkflowValue.FromBool(count >= minQty);
        }

        private static WorkflowValue EvalDistance(WorkflowValue[] evalArgs, GameStateSnapshot snap, string fnName)
        {
            if (evalArgs.Length < 3)
                throw new ExpressionException($"{fnName}(x, y, z) requires 3 numeric arguments.");
            var target = new Vec3((float)evalArgs[0].AsDouble(), (float)evalArgs[1].AsDouble(), (float)evalArgs[2].AsDouble());
            return WorkflowValue.FromDouble(snap.PlayerPosition.DistanceTo(target));
        }

        private static WorkflowValue EvalLen(WorkflowValue[] evalArgs)
        {
            if (evalArgs.Length < 1)
                return WorkflowValue.FromInt(0);

            var arg = evalArgs[0];
            if (arg.TryGetJsonRoot(out var root))
            {
                if (root.ValueKind == JsonValueKind.Array)
                    return WorkflowValue.FromInt(root.GetArrayLength());
                if (root.ValueKind == JsonValueKind.Object)
                    return WorkflowValue.FromInt(root.EnumerateObject().Count());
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
        private int _astNodes;

        private Token Current => _tokens[_pos];

        public ExprNode Parse()
        {
            var expr = ParseTernary();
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

        private T TrackNode<T>(T node) where T : ExprNode
        {
            if (node.Height > MaxParseDepth)
                throw new ExpressionException($"Expression exceeds maximum nesting depth of {MaxParseDepth}.");
            if (++_astNodes > MaxAstNodes)
                throw new ExpressionException($"Expression exceeds maximum AST node count of {MaxAstNodes}.");
            return node;
        }

        private ExprNode ParseTernary()
        {
            var cond = ParseNullCoalesce();
            if (!Match(TokenKind.Question))
                return cond;

            EnterDepth();
            try
            {
                var whenTrue = ParseTernary();
                Expect(TokenKind.Colon, "Expected ':' in ternary expression.");
                var whenFalse = ParseTernary();
                return TrackNode(new TernaryExpr(cond, whenTrue, whenFalse));
            }
            finally
            {
                ExitDepth();
            }
        }

        private ExprNode ParseNullCoalesce()
        {
            var left = ParseOr();
            if (!Match(TokenKind.QuestionQuestion))
                return left;

            EnterDepth();
            try
            {
                var right = ParseNullCoalesce();
                return TrackNode(new BinaryExpr(TokenKind.QuestionQuestion, left, right));
            }
            finally
            {
                ExitDepth();
            }
        }

        private ExprNode ParseOr()
        {
            var left = ParseAnd();
            while (Match(TokenKind.OrOr))
                left = TrackNode(new BinaryExpr(TokenKind.OrOr, left, ParseAnd()));
            return left;
        }

        private ExprNode ParseAnd()
        {
            var left = ParseEquality();
            while (Match(TokenKind.AndAnd))
                left = TrackNode(new BinaryExpr(TokenKind.AndAnd, left, ParseEquality()));
            return left;
        }

        private ExprNode ParseEquality()
        {
            var left = ParseComparison();
            while (Current.Kind is TokenKind.EqEq or TokenKind.BangEq)
            {
                var op = Consume().Kind;
                left = TrackNode(new BinaryExpr(op, left, ParseComparison()));
            }
            return left;
        }

        private ExprNode ParseComparison()
        {
            var left = ParseTerm();
            while (Current.Kind is TokenKind.Lt or TokenKind.LtEq or TokenKind.Gt or TokenKind.GtEq)
            {
                var op = Consume().Kind;
                left = TrackNode(new BinaryExpr(op, left, ParseTerm()));
            }
            return left;
        }

        private ExprNode ParseTerm()
        {
            var left = ParseFactor();
            while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                var op = Consume().Kind;
                left = TrackNode(new BinaryExpr(op, left, ParseFactor()));
            }
            return left;
        }

        private ExprNode ParseFactor()
        {
            var left = ParseUnary();
            while (Current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                var op = Consume().Kind;
                left = TrackNode(new BinaryExpr(op, left, ParseUnary()));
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
                    return TrackNode(new UnaryExpr(op, ParseUnary()));
                }
                finally
                {
                    ExitDepth();
                }
            }
            return ParsePostfix();
        }

        private ExprNode ParsePostfix()
        {
            var expr = ParsePrimary();
            while (true)
            {
                if (Match(TokenKind.Dot))
                {
                    if (Current.Kind == TokenKind.Identifier)
                    {
                        expr = TrackNode(new MemberExpr(expr, Consume().Text));
                    }
                    else if (Current.Kind == TokenKind.Number)
                    {
                        var numTok = Consume();
                        var parts = numTok.Text.Split('.');
                        if (parts.All(static p => p.Length > 0 && p.All(char.IsDigit)))
                        {
                            foreach (var part in parts)
                                expr = TrackNode(new MemberExpr(expr, part));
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
                        var indexExpr = ParseTernary();
                        Expect(TokenKind.RBracket, "Expected ']' to close index expression.");
                        expr = TrackNode(new IndexExpr(expr, indexExpr));
                    }
                    finally
                    {
                        ExitDepth();
                    }
                }
                else if (Match(TokenKind.LParen))
                {
                    EnterDepth();
                    try
                    {
                        var args = new List<ExprNode>();
                        if (Current.Kind != TokenKind.RParen)
                        {
                            do
                            {
                                args.Add(ParseTernary());
                            } while (Match(TokenKind.Comma));
                        }
                        Expect(TokenKind.RParen, "Expected ')' after call arguments.");
                        expr = TrackNode(new InvokeExpr(expr, args));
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

            return expr;
        }

        private ExprNode ParsePrimary()
        {
            var tok = Current;
            switch (tok.Kind)
            {
                case TokenKind.Number:
                    Consume();
                    return TrackNode(ParseNumberLiteral(tok));

                case TokenKind.String:
                    Consume();
                    return TrackNode(new LiteralExpr(WorkflowValue.FromString(tok.Text)));

                case TokenKind.True:
                    Consume();
                    return TrackNode(new LiteralExpr(WorkflowValue.FromBool(true)));

                case TokenKind.False:
                    Consume();
                    return TrackNode(new LiteralExpr(WorkflowValue.FromBool(false)));

                case TokenKind.Null:
                    Consume();
                    return TrackNode(new LiteralExpr(WorkflowValue.Null));

                case TokenKind.LParen:
                    EnterDepth();
                    try
                    {
                        Consume();
                        var inner = ParseTernary();
                        Expect(TokenKind.RParen, "Expected ')' to close grouped expression.");
                        return inner;
                    }
                    finally
                    {
                        ExitDepth();
                    }

                case TokenKind.Identifier:
                    Consume();
                    return TrackNode(new IdentifierExpr(tok.Text));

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
