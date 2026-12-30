using Tapal.Core.Domain;

namespace Tapal.App.Services;

/// <summary>
/// The original local draft save intent, retained before dispatch. This is not
/// a publication acknowledgement or authority to republish/replace an intent.
/// </summary>
public sealed record PreparedComposerDraft(QueuedMailOperation Operation, string DraftFolderId);
