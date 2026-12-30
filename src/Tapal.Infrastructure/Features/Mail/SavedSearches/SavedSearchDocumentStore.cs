using Tapal.Application.Features.Mail.SavedSearches;
using System.Text.Json.Serialization.Metadata;
using Tapal.App.Services;
using Tapal.Data.Store.Documents;

namespace Tapal.Infrastructure.Features.Mail.SavedSearches;

/// <summary>The saved-search feature binding of the single encrypted document adapter.</summary>
public sealed class SavedSearchDocumentStore : PrivateJsonDocumentStore<SavedSearchDocument>
{
    public SavedSearchDocumentStore(
        EncryptedPrivateJsonStorage storage,
        JsonTypeInfo<SavedSearchDocument> jsonTypeInfo)
        : base(storage, jsonTypeInfo, SavedSearchService.ValidateRawDocument)
    {
    }
}
