namespace SharpSense.Infrastructure.Indexing.TypeScript;

public sealed class TypeScriptSourceException(
    string filePath,
    string message,
    Exception innerException)
    : Exception(message, innerException)
{
    public string FilePath { get; } = filePath;
}
