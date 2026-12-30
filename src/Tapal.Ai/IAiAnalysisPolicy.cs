namespace Tapal.Ai;

/// <summary>Resolves device privacy restrictions at each new analysis admission.</summary>
public interface IAiAnalysisPolicy
{
    Task<AiAnalysisOptions> ApplyAsync(
        AiAnalysisOptions requested,
        CancellationToken cancellationToken);
}
