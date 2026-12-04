namespace TemplateName.SharedKernel;

/// <summary>Category of an expected failure; the web layer maps each value to an HTTP status.</summary>
public enum ErrorType
{
    Validation,
    NotFound,
    Conflict,
    Unauthorized,
    Forbidden,
    Failure,

    /// <summary>A dependency the request needs (an external service) cannot be reached right now; the caller may retry later.</summary>
    Unavailable,

    /// <summary>The caller's precondition (an <c>If-Match</c> version) no longer holds: the resource changed since they read it.</summary>
    PreconditionFailed,

    /// <summary>The request body is larger than the limit the operation accepts.</summary>
    PayloadTooLarge,

    /// <summary>The request body is of a media type the operation does not accept.</summary>
    UnsupportedMediaType,
}
