using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record LocalModelRuntimeSummary(
    bool HasInstalledModels,
    string RuntimeStatus,
    string FallbackStatus,
    string DownloadGuidance,
    IReadOnlyList<LocalModelDescriptor> Models);

public sealed record LocalModelDescriptor(
    string Name,
    string Path,
    long SizeBytes,
    string Format,
    string Health,
    string MemoryEstimate,
    bool IsImported);

public sealed record LocalModelImportResult(
    bool Succeeded,
    string Message,
    LocalModelDescriptor? Model);

internal sealed record LocalModelRegistryDocument(
    int SchemaVersion,
    IReadOnlyList<string> ImportedPaths);

public sealed class LocalModelRuntimeService
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".gguf",
            ".onnx",
            ".safetensors",
            ".bin",
            ".pt",
            ".pth",
            ".model"
        };

    private readonly string modelDirectory;
    private readonly string registryPath;
    private readonly EncryptedPrivateJsonFileStore registryStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public LocalModelRuntimeService(IPlatformServices platformServices)
    {
        modelDirectory = Path.Combine(platformServices.Paths.DataDirectory, "models");
        registryPath = Path.Combine(platformServices.Paths.ConfigDirectory, "local-models.json");
        registryStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            registryPath,
            "tapal.local-model-registry.key.v1",
            "tapal.local-model-registry.v1");
    }

    public string ModelDirectory => modelDirectory;

    public string RegistryPath => registryPath;

    public async Task<LocalModelRuntimeSummary> DiscoverAsync(CancellationToken cancellationToken)
    {
        var importedPaths = await ReadImportedPathsAsync(cancellationToken);
        var candidates = EnumerateModelFiles(modelDirectory)
            .Select(path => ToDescriptor(path, isImported: false))
            .Concat(importedPaths.SelectMany(path => EnumerateImportedPath(path).Select(modelPath => ToDescriptor(modelPath, isImported: true))))
            .GroupBy(model => model.Path, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(model => model.IsImported).First())
            .OrderBy(model => model.Health == "Ready" ? 0 : 1)
            .ThenBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var readyCount = candidates.Count(model => model.Health == "Ready");
        var status = readyCount == 0
            ? "No local model runtime installed. Tapal is using deterministic local rules."
            : $"{readyCount} local model reference(s) cataloged on this device. Current Assistant workflows still use deterministic local rules until a local runtime is enabled.";

        return new LocalModelRuntimeSummary(
            HasInstalledModels: readyCount > 0,
            RuntimeStatus: status,
            FallbackStatus: "Active engine: deterministic local rules. Model references are never uploaded and do not change mail until a local runtime is explicitly enabled.",
            DownloadGuidance: $"Use this only if you already keep model weights on this Mac. Place GGUF, ONNX, safetensors, PyTorch, or compatible model files in {modelDirectory}, or add an existing local path reference.",
            Models: candidates);
    }

    public async Task<LocalModelImportResult> ImportAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new LocalModelImportResult(false, "Enter a local model file or directory path to add a reference.", null);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new LocalModelImportResult(false, "Model reference not added: path is not a valid local file or directory.", null);
        }

        var descriptor = Directory.Exists(fullPath)
            ? EnumerateModelFiles(fullPath).Select(modelPath => ToDescriptor(modelPath, isImported: true)).FirstOrDefault()
            : ToDescriptor(fullPath, isImported: true);
        if (descriptor is null)
        {
            return new LocalModelImportResult(false, "Model reference not added: directory contains no supported model files.", null);
        }

        if (descriptor.Health != "Ready")
        {
            return new LocalModelImportResult(false, $"Model reference not added: {descriptor.Health}.", descriptor);
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var importedPaths = (await ReadImportedPathsAsync(cancellationToken)).ToList();
            if (!importedPaths.Contains(fullPath, StringComparer.Ordinal))
            {
                importedPaths.Add(fullPath);
                await WriteImportedPathsAsync(importedPaths, cancellationToken);
            }
        }
        finally
        {
            mutationGate.Release();
        }

        return new LocalModelImportResult(
            true,
            $"Added local model reference: {descriptor.Name}. Current Assistant workflows still use deterministic local rules.",
            descriptor);
    }

    private async Task<IReadOnlyList<string>> ReadImportedPathsAsync(CancellationToken cancellationToken)
    {
        var document = await registryStore.LoadAsync<LocalModelRegistryDocument>(
            AppJsonSerializer.TypeInfo<LocalModelRegistryDocument>(JsonOptions),
            IsValidRegistry,
            cancellationToken);
        return document?.ImportedPaths
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
    }

    private async Task WriteImportedPathsAsync(
        IReadOnlyList<string> importedPaths,
        CancellationToken cancellationToken)
    {
        var document = new LocalModelRegistryDocument(
            CurrentSchemaVersion,
            importedPaths.Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray());
        await registryStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<LocalModelRegistryDocument>(JsonOptions),
            cancellationToken);
    }

    private static bool IsValidRegistry(LocalModelRegistryDocument document) =>
        document.SchemaVersion == CurrentSchemaVersion &&
        document.ImportedPaths is not null &&
        document.ImportedPaths.Count <= 1_024 &&
        document.ImportedPaths.All(path => !string.IsNullOrWhiteSpace(path));

    private static IEnumerable<string> EnumerateModelFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(path => SupportedExtensions.Contains(Path.GetExtension(path)))
                .ToArray();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static IEnumerable<string> EnumerateImportedPath(string path)
    {
        if (Directory.Exists(path))
        {
            return EnumerateModelFiles(path);
        }

        return [path];
    }

    private static LocalModelDescriptor ToDescriptor(string path, bool isImported)
    {
        if (!File.Exists(path))
        {
            return new LocalModelDescriptor(
                Name: Path.GetFileName(path),
                Path: path,
                SizeBytes: 0,
                Format: ExtensionLabel(path),
                Health: "File not found",
                MemoryEstimate: "Unavailable",
                IsImported: isImported);
        }

        var info = new FileInfo(path);
        var extension = Path.GetExtension(path);
        var health = SupportedExtensions.Contains(extension)
            ? "Ready"
            : "Unsupported model format";
        return new LocalModelDescriptor(
            Name: info.Name,
            Path: info.FullName,
            SizeBytes: info.Length,
            Format: ExtensionLabel(path),
            Health: health,
            MemoryEstimate: health == "Ready" ? EstimateMemory(info.Length) : "Unavailable",
            IsImported: isImported);
    }

    private static string ExtensionLabel(string path)
    {
        var extension = Path.GetExtension(path);
        return string.IsNullOrWhiteSpace(extension)
            ? "unknown"
            : extension.TrimStart('.').ToUpperInvariant();
    }

    private static string EstimateMemory(long sizeBytes)
    {
        var estimatedBytes = Math.Max(sizeBytes * 2, 512L * 1024L * 1024L);
        return estimatedBytes >= 1024L * 1024L * 1024L
            ? $"{estimatedBytes / (1024d * 1024d * 1024d):0.0} GB estimated RAM"
            : $"{estimatedBytes / (1024d * 1024d):0} MB estimated RAM";
    }
}
