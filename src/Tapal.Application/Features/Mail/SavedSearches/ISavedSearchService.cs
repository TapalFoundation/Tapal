using Tapal.App.Services;

namespace Tapal.Application.Features.Mail.SavedSearches;

/// <summary>The saved-search operations exposed by the actual UI/profile owner.</summary>
public interface ISavedSearchService
{
    Task<IReadOnlyList<SavedSearchDefinition>> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(
        IReadOnlyList<SavedSearchDefinition> searches,
        CancellationToken cancellationToken);
}
