namespace AetherFlow.Core.Model;

public enum ValidationSeverity
{
    Warning,
    Error
}

public sealed record ValidationIssue(
    ValidationSeverity Severity,
    string Code,
    string Message,
    string? NodeId = null,
    string? EdgeId = null,
    string? ParamKey = null);
