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
    bool IsImported,
    string RegistrationPath,
    string? Sha256,
    DateTimeOffset? VerifiedAtUtc,
    bool CanVerify,
    bool CanForget);

public sealed record LocalModelImportResult(
    bool Succeeded,
    string Message,
    LocalModelDescriptor? Model);

public sealed record LocalModelOperationResult(
    bool Succeeded,
    string Message);

internal sealed record LocalModelRegistryDocument(
    int SchemaVersion,
    IReadOnlyList<string>? ImportedPaths = null,
    IReadOnlyList<LocalModelRegistryEntry>? Models = null);

internal sealed record LocalModelRegistryEntry(
    string RegistrationPath,
    string ModelPath,
    string Sha256,
    long SizeBytes,
    long LastWriteTimeUtcTicks,
    DateTimeOffset VerifiedAtUtc,
    bool IsImported);

public sealed class LocalModelRuntimeService
{
    public const int LegacySchemaVersion = 1;
    public const int CurrentSchemaVersion = 2;
    public const int MaxRegistryEntries = 1_024;
    private readonly string modelDirectory;
    private readonly string registryPath;
    private readonly EncryptedPrivateJsonFileStore registryStore;

    public LocalModelRuntimeService(IPlatformServices platformServices)
    {
        modelDirectory = Path.Combine(platformServices.Paths.DataDirectory, "models");
        registryPath = Path.Combine(platformServices.Paths.ConfigDirectory, "local-models.json");
        registryStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            registryPath,
            "tapal.local-model-registry.key.v1",
            "tapal.local-model-registry.v1",
            actualProfileOwner: this);
    }

    public string ModelDirectory => modelDirectory;

    public string RegistryPath => registryPath;

    public Task<LocalModelRuntimeSummary> DiscoverAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => DiscoverAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private Task<LocalModelRuntimeSummary> DiscoverAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<LocalModelRuntimeSummary>(cancellationToken);

        // This reports App capability only; it does not observe saved references or files.
        return Task.FromResult(new LocalModelRuntimeSummary(
            HasInstalledModels: false,
            RuntimeStatus: "OS-provided and private Server model assistance is not integrated in this App. OS/device readiness and Server session readiness are unknown.",
            FallbackStatus: "Mail and deterministic local tools remain available. These tools do not run a neural model; saved privacy and approval settings still apply.",
            DownloadGuidance: "Tapal does not import, download, verify or run model files. Existing private model references remain unresolved historical metadata; future model routes require reviewed adapters and consent.",
            Models: Array.Empty<LocalModelDescriptor>()));
    }

    public Task<LocalModelImportResult> ImportAsync(
        string path,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ImportAsyncProfileDocumentCore2(path, cancellationToken), cancellationToken);

    private Task<LocalModelImportResult> ImportAsyncProfileDocumentCore2(
        string path,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<LocalModelImportResult>(cancellationToken);

        return Task.FromResult(new LocalModelImportResult(false,
            "Model-file import is retired. Existing references and user files were left unchanged; OS/private Server model adapters are not integrated.", null));
    }

    public Task<LocalModelOperationResult> VerifyAsync(
        string registrationPath,
        string modelPath,
        bool isImported,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => VerifyAsyncProfileDocumentCore3(registrationPath, modelPath, isImported, cancellationToken), cancellationToken);

    private Task<LocalModelOperationResult> VerifyAsyncProfileDocumentCore3(
        string registrationPath,
        string modelPath,
        bool isImported,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<LocalModelOperationResult>(cancellationToken);

        return Task.FromResult(new LocalModelOperationResult(false,
            "Model-file verification is retired. No path or fingerprint was inspected; existing references and user files were left unchanged."));
    }

    public Task<LocalModelOperationResult> ForgetAsync(
        string registrationPath,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ForgetAsyncProfileDocumentCore4(registrationPath, cancellationToken), cancellationToken);

    private Task<LocalModelOperationResult> ForgetAsyncProfileDocumentCore4(
        string registrationPath,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<LocalModelOperationResult>(cancellationToken);

        return Task.FromResult(new LocalModelOperationResult(false,
            "Model-reference removal is retired. Existing private metadata and user files were left unchanged."));
    }
}
