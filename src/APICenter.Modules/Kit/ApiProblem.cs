namespace APICenter.Modules.Kit;

public static class ProblemCodes
{
    public const string ValidationFailed = "validation_failed", NotFound = "not_found", MissingScope = "missing_scope",
        NotLinked = "not_linked", Forbidden = "forbidden", StaleVersion = "stale_version", AlreadyDecided = "already_decided",
        InsufficientQuantity = "insufficient_quantity", Duplicate = "duplicate", ModuleUnavailable = "module_unavailable",
        RateLimited = "rate_limited", InternalError = "internal_error", Unauthorized = "unauthorized", MethodNotAllowed = "method_not_allowed", MappingError = "mapping_error";
}

/// <summary>
/// Thrown by handlers and filters. The Api maps it to an RFC 9457 body with correlationId.
/// Messages are generic by design: never put driver text or user data in them.
/// </summary>
public sealed class ApiProblem(int status, string code, string? detail = null,
    IReadOnlyDictionary<string, string[]>? errors = null, int? retryAfterSeconds = null) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Detail { get; } = detail;
    public IReadOnlyDictionary<string, string[]>? Errors { get; } = errors;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;

    public static ApiProblem NotFound() => new(404, ProblemCodes.NotFound);
    public static ApiProblem Forbidden(string code = ProblemCodes.Forbidden) => new(403, code);
    public static ApiProblem Stale() => new(409, ProblemCodes.StaleVersion);
    public static ApiProblem Unavailable(int retryAfter = 30) => new(503, ProblemCodes.ModuleUnavailable, retryAfterSeconds: retryAfter);
    public static ApiProblem Invalid(string field, string message) =>
        new(422, ProblemCodes.ValidationFailed, errors: new Dictionary<string, string[]> { [field] = [message] });

    /// <summary>Status and code for a MySQL error number (see MySqlFailures.Classify).</summary>
    public static ApiProblem FromMySql(int number) => MySqlFailures.Classify(number) switch
    {
        MySqlFailureKind.Unavailable => Unavailable(),
        MySqlFailureKind.LockConflict => Stale(),
        MySqlFailureKind.Duplicate => new ApiProblem(409, ProblemCodes.Duplicate),
        _ => new ApiProblem(500, ProblemCodes.InternalError),
    };
}
