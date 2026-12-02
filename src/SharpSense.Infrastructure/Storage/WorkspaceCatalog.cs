using Serilog;
using SharpSense.Application.Indexing;
using System.IO.Abstractions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SharpSense.Infrastructure.Storage;

/// <summary>
/// Reads and maintains named workspaces under the SharpSense home directory.
/// Listing and resolving never create directories, databases, or configuration files.
/// </summary>
internal sealed partial class WorkspaceCatalog : IWorkspaceCatalog
{
    private static readonly ILogger _logger = Log.ForContext<WorkspaceCatalog>();
    private readonly IFileSystem _fileSystem;
    private readonly Lock _deserializationGate = new();

    private readonly ISerializer _serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithEnumNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();

    private readonly IDeserializer _deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithEnumNamingConvention(CamelCaseNamingConvention.Instance)
        .WithDuplicateKeyChecking()
        .Build();

    public WorkspaceCatalog(IFileSystem fileSystem, string? homeDirectory = null)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        HomeDirectory = SharpSenseHome.Resolve(fileSystem, homeDirectory);
    }

    public string HomeDirectory { get; }

    private string WorkspacesDirectory => _fileSystem.Path.Combine(HomeDirectory, "workspaces");

    public Guid? GetDefaultWorkspaceId()
    {
        var path = _fileSystem.Path.Combine(HomeDirectory, "default-workspace");
        if (!_fileSystem.File.Exists(path))
        {
            return null;
        }

        using var stream = _fileSystem.FileStream.New(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        if (!Guid.TryParse(
                reader.ReadToEnd()
                    .Trim(),
                out var id) ||
            id == Guid.Empty)
        {
            throw new InvalidOperationException(
                $"Default workspace selection '{path}' is invalid. Run 'sharpsense workspace use <name-or-id>' to replace it, or pass --workspace explicitly.");
        }

        return id;
    }

    public WorkspaceSelection Use(string nameOrId)
    {
        using var catalogLock = AcquireWriteLock();
        var selection = ResolveExplicit(List(), nameOrId);
        WriteAtomically(
            _fileSystem.Path.Combine(
                HomeDirectory,
                "default-workspace"),
            selection.Definition.Id.ToString("D"));

        return selection;
    }

    public IDisposable AcquireUseLease(WorkspaceSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var id = selection.Definition.Id;
        var directory = _fileSystem.Path.Combine(WorkspacesDirectory, id.ToString("D"));
        var configurationPath = _fileSystem.Path.Combine(directory, "workspace.yaml");
        if (!PathsEqual(directory, selection.DirectoryPath) ||
            !PathsEqual(configurationPath, selection.ConfigurationPath))
        {
            throw new WorkspaceDefinitionChangedException(
                "Workspace registration changed or belongs to another SharpSense home. Resolve the workspace again.");
        }

        var lease = WorkspaceUseLease.Acquire(_fileSystem, WorkspacesDirectory, id, exclusive: false);
        if (_fileSystem.File.Exists(configurationPath))
        {
            return lease;
        }

        lease.Dispose();
        throw WorkspaceNotFound(id);
    }

    public IDisposable AcquireIndexLease(WorkspaceSelection selection)
    {
        var useLease = AcquireUseLease(selection);
        var lease = WorkspaceIndexLease.Acquire(
            _fileSystem,
            selection.DirectoryPath,
            selection.Definition.Name,
            useLease);
        try
        {
            var current = Read(selection.ConfigurationPath, selection.Definition.Id).Definition;
            var selected = selection.Definition;
            if (current.Version != selected.Version ||
                current.Id != selected.Id ||
                !string.Equals(current.Name, selected.Name, StringComparison.Ordinal) ||
                !PathsEqual(current.WorkspaceRoot, selected.WorkspaceRoot) ||
                !current.Sources.SequenceEqual(selected.Sources))
            {
                throw new WorkspaceDefinitionChangedException(
                    $"Workspace '{selected.Name}' changed after this command selected it. Restart indexing or watching to use the current sources.");
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public IReadOnlyList<WorkspaceSelection> List()
    {
        var workspacesDirectory = WorkspacesDirectory;
        if (!_fileSystem.Directory.Exists(workspacesDirectory))
        {
            return [];
        }

        var selections = new List<WorkspaceSelection>();
        foreach (var directory in _fileSystem.Directory.EnumerateDirectories(workspacesDirectory))
        {
            var directoryName = _fileSystem.Path.GetFileName(directory);
            if (!Guid.TryParseExact(directoryName, "D", out var id))
            {
                continue;
            }

            var configurationPath = _fileSystem.Path.Combine(directory, "workspace.yaml");
            if (_fileSystem.File.Exists(configurationPath))
            {
                var (selection, failureType) = TryReadSelection(configurationPath, id);
                if (selection is not null)
                {
                    selections.Add(selection);
                }
                else if (failureType is not null)
                {
                    // Malformed YAML can include private source content in its exception.
                    // Report only the affected registration and safe failure category.
                    _logger.Warning(
                        "Skipping unavailable workspace configuration {ConfigurationPath} ({FailureType}). Resolve workspace ID {WorkspaceId} for details.",
                        configurationPath,
                        failureType,
                        id);
                }
            }
        }

        return selections
            .OrderBy(static selection => selection.Definition.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private (WorkspaceSelection? Selection, string? FailureType) TryReadSelection(string configurationPath, Guid id)
    {
        try
        {
            return (Read(configurationPath, id), null);
        }
        catch (Exception exception) when (exception is InvalidOperationException or
                                              IOException or
                                              UnauthorizedAccessException)
        {
            return (null, (exception.InnerException ?? exception).GetType().Name);
        }
    }

    public WorkspaceSelection Resolve(string? nameOrId)
    {
        if (nameOrId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(nameOrId);

            return Guid.TryParse(nameOrId.Trim(), out var id)
                ? ResolveById(id)
                : ResolveExplicit(List(), nameOrId);
        }

        if (GetDefaultWorkspaceId() is { } defaultId)
        {
            try
            {
                return ResolveById(defaultId);
            }
            catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Default workspace '{defaultId}' is unavailable. Run 'sharpsense workspace use <name-or-id>' to choose another, or pass --workspace explicitly.");
            }
        }

        throw new InvalidOperationException(
            "No workspace is selected. Pass '--workspace <name-or-id>' or run 'sharpsense workspace use <name-or-id>' to save a CLI default.");
    }

    public WorkspaceSelection ResolveFromDirectory(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        var directory = RepositoryWorkspace.NormalizeRootPath(workingDirectory, _fileSystem);
        var matches = List()
            .Where(selection => selection.Workspace.IsSameOrSubPath(directory))
            .ToArray();

        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException(
                $"No workspace matches '{directory}'. Run 'sharpsense workspace create', or select an existing workspace with '--workspace <name-or-id>'."),
            _ => throw new InvalidOperationException(
                $"Multiple workspaces match '{directory}': {string.Join(
                    ", ",
                    matches.Select(static selection => selection.Definition.Name))}. Select one with '--workspace <name-or-id>'.")
        };
    }

    public WorkspaceSelection ResolveById(Guid id)
    {
        var configurationPath = _fileSystem.Path.Combine(
            WorkspacesDirectory,
            id.ToString("D"),
            "workspace.yaml");
        if (!_fileSystem.File.Exists(configurationPath))
        {
            throw WorkspaceNotFound(id);
        }

        return Read(configurationPath, id);
    }

    private static KeyNotFoundException WorkspaceNotFound(Guid id) =>
        new($"Workspace '{id:D}' was not found. Run 'sharpsense workspace list' to see registered workspaces.");

    public WorkspaceSelection Create(
        string name,
        string workspaceRoot,
        IEnumerable<WorkspaceSource> sources)
    {
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(sources);

        if (!_fileSystem.Path.IsPathRooted(workspaceRoot))
        {
            throw new ArgumentException("Workspace root must be an absolute directory path.", nameof(workspaceRoot));
        }

        if (!_fileSystem.Directory.Exists(workspaceRoot))
        {
            throw new DirectoryNotFoundException($"Workspace directory '{workspaceRoot}' was not found.");
        }

        var definition = new WorkspaceDefinition
        {
            Id = Guid.NewGuid(),
            Name = name.Trim(),
            WorkspaceRoot = workspaceRoot,
            Sources = sources.ToArray()
        };

        NormalizeDefinition(definition, requireExistingSources: true, sourceBasePath: workspaceRoot);

        using var catalogLock = AcquireWriteLock();
        EnsureNameAvailable(definition.Name);
        Write(definition);

        return CreateSelection(definition);
    }

    public WorkspaceSelection AddSources(string nameOrId, IEnumerable<WorkspaceSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        using var catalogLock = AcquireWriteLock();
        var selection = ResolveExplicit(List(), nameOrId);
        using var indexLease = AcquireIndexLease(selection);
        selection.Definition.Sources = selection.Definition.Sources.Concat(sources)
            .ToArray();
        NormalizeDefinition(selection.Definition, requireExistingSources: true);
        Write(selection.Definition);

        return CreateSelection(selection.Definition);
    }

    public WorkspaceSelection Rename(string nameOrId, string name)
    {
        ValidateName(name);
        using var catalogLock = AcquireWriteLock();
        var existing = List();
        var selection = ResolveExplicit(existing, nameOrId);
        using var indexLease = AcquireIndexLease(selection);
        EnsureNameAvailable(
            name.Trim(),
            existing
                .Where(item => item.Definition.Id != selection.Definition.Id)
                .ToArray());
        selection.Definition.Name = name.Trim();
        Write(selection.Definition);

        return CreateSelection(selection.Definition);
    }

    public WorkspaceSelection Update(
        string nameOrId,
        string name,
        IEnumerable<WorkspaceSource> sources)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(sources);
        using var catalogLock = AcquireWriteLock();
        var existing = List();
        var selection = ResolveExplicit(existing, nameOrId);
        using var indexLease = AcquireIndexLease(selection);
        EnsureNameAvailable(
            name.Trim(),
            existing
                .Where(item => item.Definition.Id != selection.Definition.Id)
                .ToArray());
        selection.Definition.Name = name.Trim();
        selection.Definition.Sources = sources.ToArray();
        NormalizeDefinition(selection.Definition, requireExistingSources: true);
        Write(selection.Definition);

        return CreateSelection(selection.Definition);
    }

    public WorkspaceSourceRemoval RemoveSources(string nameOrId, IEnumerable<WorkspaceSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        using var catalogLock = AcquireWriteLock();
        var selection = ResolveExplicit(List(), nameOrId);
        using var indexLease = AcquireIndexLease(selection);
        var requested = NormalizeSources(selection.Definition.WorkspaceRoot, sources, requireExistingSources: false);
        var existing = selection.Definition.Sources;
        var removed = existing
            .Where(source => requested.Any(candidate => SameSource(source, candidate)))
            .ToArray();
        var unmatched = requested
            .Where(source => !existing.Any(candidate => SameSource(source, candidate)))
            .ToArray();

        if (removed.Length > 0)
        {
            selection.Definition.Sources = existing
                .Where(source => !removed.Contains(source))
                .ToArray();
            Write(selection.Definition);
        }

        return new WorkspaceSourceRemoval(CreateSelection(selection.Definition), removed, unmatched);
    }

    public WorkspaceSelection Merge(string name, IEnumerable<string> workspaceNames)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(workspaceNames);
        using var catalogLock = AcquireWriteLock();
        var existing = List();
        var selections = workspaceNames
            .Select(selector => ResolveExplicit(existing, selector))
            .DistinctBy(static selection => selection.Definition.Id)
            .ToArray();
        if (selections.Length < 2)
        {
            throw new ArgumentException("Select at least two workspaces to merge.", nameof(workspaceNames));
        }

        var workspaceRoot = selections[0].Definition.WorkspaceRoot;
        if (selections.Any(selection => !PathsEqual(selection.Workspace.RootPath, workspaceRoot)))
        {
            throw new InvalidOperationException(
                "Workspaces can only be merged when they have the same workspace root.");
        }

        EnsureNameAvailable(name.Trim(), existing);
        var definition = new WorkspaceDefinition
        {
            Id = Guid.NewGuid(),
            Name = name.Trim(),
            WorkspaceRoot = workspaceRoot,
            Sources = selections
                .SelectMany(static selection => selection.Definition.Sources)
                .ToArray()
        };

        NormalizeDefinition(definition, requireExistingSources: false);
        Write(definition);

        return CreateSelection(definition);
    }
}
