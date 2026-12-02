namespace SharpSense.Infrastructure.Storage;

/// <summary>Another workspace operation owns a conflicting storage lease.</summary>
public sealed class WorkspaceUseBusyException(string message, IOException innerException)
    : InvalidOperationException(message, innerException);
