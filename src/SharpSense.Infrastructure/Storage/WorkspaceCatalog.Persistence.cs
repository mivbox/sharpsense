using SharpSense.Application.Indexing;
using YamlDotNet.Core;

namespace SharpSense.Infrastructure.Storage;

internal sealed partial class WorkspaceCatalog
{
    private WorkspaceSelection Read(string configurationPath, Guid expectedId)
    {
        try
        {
            // Allow atomic replacement while a concurrent request reads the preceding snapshot, including on Windows.
            using var stream = _fileSystem.FileStream.New(
                configurationPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            WorkspaceYamlDefinition document;
            lock (_deserializationGate)
            {
                document = _deserializer.Deserialize<WorkspaceYamlDefinition>(reader) ??
                    throw new InvalidOperationException("Workspace configuration is empty.");
            }

            if (document.RepositoryRoot is { } legacyRoot &&
                document.WorkspaceRoot is { } workspaceRoot &&
                (!_fileSystem.Path.IsPathRooted(legacyRoot) ||
                    !_fileSystem.Path.IsPathRooted(workspaceRoot) ||
                    !PathsEqual(
                        RepositoryWorkspace.NormalizeRootPath(legacyRoot, _fileSystem),
                        RepositoryWorkspace.NormalizeRootPath(workspaceRoot, _fileSystem))))
            {
                throw new InvalidOperationException(
                    "Workspace workspaceRoot and legacy repositoryRoot must identify the same absolute directory.");
            }

            var definition = new WorkspaceDefinition
            {
                Version = document.Version,
                Id = document.Id,
                Name = document.Name,
                WorkspaceRoot = document.WorkspaceRoot ?? document.RepositoryRoot ?? string.Empty,
                Sources = document.Sources
            };
            if (definition.Id != expectedId)
            {
                throw new InvalidOperationException("Workspace ID must match its storage directory.");
            }

            NormalizeDefinition(definition, requireExistingSources: false);

            return CreateSelection(definition);
        }
        catch (Exception exception) when (exception is YamlException or
                                              ArgumentException or
                                              InvalidOperationException or
                                              IOException or
                                              UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Workspace configuration '{configurationPath}' is invalid: {exception.Message}",
                exception);
        }
    }

    private WorkspaceSelection CreateSelection(WorkspaceDefinition definition)
    {
        var directory = _fileSystem.Path.Combine(HomeDirectory, "workspaces", definition.Id.ToString("D"));
        var databasePath = _fileSystem.Path.Combine(directory, "index.db");

        return new WorkspaceSelection(
            definition,
            directory,
            _fileSystem.Path.Combine(directory, "workspace.yaml"),
            new RepositoryWorkspace(definition.WorkspaceRoot, databasePath, _fileSystem, definition));
    }

    private void NormalizeDefinition(
        WorkspaceDefinition definition,
        bool requireExistingSources,
        string? sourceBasePath = null)
    {
        if (definition.Version != 1)
        {
            throw new InvalidOperationException(
                $"Workspace version '{definition.Version}' is unsupported; expected version 1.");
        }

        if (definition.Id == Guid.Empty)
        {
            throw new InvalidOperationException("Workspace ID must be a non-empty GUID.");
        }

        ValidateName(definition.Name);
        definition.Name = definition.Name.Trim();
        if (!_fileSystem.Path.IsPathRooted(definition.WorkspaceRoot))
        {
            throw new InvalidOperationException("Workspace workspaceRoot must be an absolute path.");
        }

        definition.WorkspaceRoot = RepositoryWorkspace.NormalizeRootPath(definition.WorkspaceRoot, _fileSystem);
        definition.Sources = NormalizeSources(
            definition.WorkspaceRoot,
            definition.Sources ?? [],
            requireExistingSources,
            sourceBasePath);
    }

    private WorkspaceSource[] NormalizeSources(
        string workspaceRoot,
        IEnumerable<WorkspaceSource> sources,
        bool requireExistingSources,
        string? sourceBasePath = null)
    {
        var workspace = new RepositoryWorkspace(
            workspaceRoot,
            _fileSystem.Path.Combine(
                HomeDirectory,
                "unused.db"),
            _fileSystem);
        var normalized = new List<WorkspaceSource>();
        foreach (var source in sources)
        {
            if (source is null || !Enum.IsDefined(source.Kind))
            {
                throw new ArgumentException(
                    "Workspace source kind must be cSharp, typeScript, or markdown.",
                    nameof(sources));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(source.Path);
            var path = source.Path.Trim()
                .Replace('\\', '/');
            if (path.Contains('\0') ||
                path.Split('/')
                    .Contains("..", StringComparer.Ordinal))
            {
                throw new ArgumentException(
                    $"Workspace source '{path}' must stay inside the workspace root.",
                    nameof(sources));
            }

            var fullPath = _fileSystem.Path.IsPathRooted(path)
                ? _fileSystem.Path.GetFullPath(path)
                : _fileSystem.Path.GetFullPath(_fileSystem.Path.Combine(sourceBasePath ?? workspaceRoot, path));
            if (!workspace.TryToRepositoryRelativePath(fullPath, out var relativePath))
            {
                throw new ArgumentException(
                    $"Workspace source '{path}' must stay inside the workspace root.",
                    nameof(sources));
            }

            relativePath = string.IsNullOrWhiteSpace(relativePath) ? "." : relativePath;
            ValidateSourceTarget(source.Kind, fullPath, requireExistingSources);
            var normalizedSource = new WorkspaceSource(source.Kind, relativePath);
            if (!normalized.Any(existing => SameSource(existing, normalizedSource)))
            {
                normalized.Add(normalizedSource);
            }
        }

        return normalized.ToArray();
    }

    private void ValidateSourceTarget(
        WorkspaceSourceKind kind,
        string fullPath,
        bool requireExistingSources)
    {
        var extension = _fileSystem.Path.GetExtension(fullPath);
        if (kind == WorkspaceSourceKind.CSharp &&
            !new[] { ".csproj", ".sln", ".slnx" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"C# source '{fullPath}' must be a .csproj, .sln, or .slnx file.");
        }

        if (requireExistingSources &&
            ((kind == WorkspaceSourceKind.CSharp && !_fileSystem.File.Exists(fullPath)) ||
                (kind == WorkspaceSourceKind.TypeScript &&
                    !_fileSystem.File.Exists(fullPath) &&
                    !_fileSystem.Directory.Exists(fullPath))))
        {
            throw new FileNotFoundException(
                $"Workspace source '{fullPath}' was not found.",
                fullPath);
        }

        if (kind == WorkspaceSourceKind.TypeScript &&
            _fileSystem.File.Exists(fullPath) &&
            (!string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase) ||
                !_fileSystem.Path.GetFileName(fullPath)
                    .StartsWith("tsconfig", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"TypeScript source '{fullPath}' must be a directory or a tsconfig JSON file.");
        }
    }

    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var trimmed = name.Trim();
        if (trimmed.Length > 100 ||
            trimmed.Any(char.IsControl) ||
            trimmed.IndexOfAny(['/', '\\']) >= 0 ||
            trimmed is "." or ".." ||
            Guid.TryParse(trimmed, out _))
        {
            throw new ArgumentException(
                "Workspace name must be at most 100 characters, contain no path separators or control characters, and not be a GUID.",
                nameof(name));
        }
    }

    private WorkspaceSelection ResolveExplicit(IReadOnlyList<WorkspaceSelection> selections, string nameOrId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrId);
        var selector = nameOrId.Trim();
        var isId = Guid.TryParse(selector, out var id);
        if (isId)
        {
            return ResolveById(id);
        }

        var matches = selections
            .Where(selection => string.Equals(
                selection.Definition.Name,
                selector,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException(
                $"Workspace '{selector}' was not found. Run 'sharpsense workspace list' to see registered workspaces."),
            _ => throw new InvalidOperationException(
                $"Workspace name '{selector}' is ambiguous. Select a workspace by ID from 'sharpsense workspace list'.")
        };
    }

    private void EnsureNameAvailable(string name, IReadOnlyList<WorkspaceSelection>? selections = null)
    {
        if ((selections ?? List())
            .Any(selection => string.Equals(
                selection.Definition.Name,
                name,
                StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Workspace '{name}' already exists. Choose another name or add sources to the existing workspace.");
        }
    }

    private IDisposable AcquireWriteLock()
    {
        _fileSystem.Directory.CreateDirectory(HomeDirectory);
        try
        {
            return _fileSystem.FileStream.New(
                _fileSystem.Path.Combine(HomeDirectory, ".workspaces.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                "Another process is updating the workspace catalog. Retry this command when it completes.",
                exception);
        }
    }

    private void Write(WorkspaceDefinition definition)
    {
        var selection = CreateSelection(definition);
        _fileSystem.Directory.CreateDirectory(selection.DirectoryPath);
        WriteAtomically(selection.ConfigurationPath, _serializer.Serialize(definition));
    }

    private void WriteAtomically(string destination, string content)
    {
        var temporaryPath = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            _fileSystem.File.WriteAllText(temporaryPath, content);
            _fileSystem.File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            if (_fileSystem.File.Exists(temporaryPath))
            {
                _fileSystem.File.Delete(temporaryPath);
            }
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        left,
        right,
        FileSystemPaths.Comparison);

    private static bool SameSource(WorkspaceSource left, WorkspaceSource right) =>
        left.Kind == right.Kind && PathsEqual(left.Path, right.Path);
}
