namespace Tapal.Core.Contracts;

/// <summary>A host decision about whether interactive OAuth may start.</summary>
public readonly record struct OAuthInteractiveCapability(bool IsAvailable, string UnavailableMessage);

public interface IOAuthInteractiveCapability
{
    OAuthInteractiveCapability GetAvailability();
}

/// <summary>Provider failure kinds needed by the application without a provider assembly dependency.</summary>
public enum OAuthFailureKind
{
    Unknown = 0,
    ReconnectRequired = 1,
    TokenEndpointRejected = 2,
    RateLimited = 3
}

public interface IOAuthFailure
{
    OAuthFailureKind Kind { get; }
}
