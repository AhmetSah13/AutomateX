namespace AutomateX.Common;

/// <summary>The requested resource does not exist. Maps to HTTP 404.</summary>
public sealed class NotFoundException(string resource, object key)
    : Exception($"{resource} '{key}' was not found.");

/// <summary>The operation violates a business rule for the current state. Maps to HTTP 409.</summary>
public sealed class ConflictException(string message) : Exception(message);
