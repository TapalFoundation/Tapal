namespace Tapal.Data.Store;

/// <summary>
/// One retained SQL contact pointer, not a canonical cache path or a file
/// ownership witness. Its source row stays under encrypted database custody;
/// returned raw text is private in-process data and must not be logged or
/// presented as deletion authority.
/// </summary>
public sealed record AccountRemovalPhotoPointerPreimageEntry(
    string ContactId,
    string RawPhotoUri);

/// <summary>
/// A diagnostic page position bound to the requested SQL operation. It is
/// caller-supplied and therefore cannot establish completeness or authority.
/// </summary>
public sealed record AccountRemovalPhotoPointerPreimageCursor(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    string AccountIncarnationId,
    string AfterContactId);

/// <summary>
/// A finite page from the immutable 0082 SQL preimage for one reviewed removal
/// operation. Counts describe the complete preimage, not this page. A caller
/// must start with a null cursor and consume every page before comparing it to
/// a separately established cache inventory. Neither a page nor its cursor
/// authorizes photo-byte deletion or account-removal completion.
/// </summary>
public sealed record AccountRemovalPhotoPointerPreimagePage(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    string AccountIncarnationId,
    long ContactCount,
    long PointerCount,
    long PointerBytes,
    IReadOnlyList<AccountRemovalPhotoPointerPreimageEntry> Entries,
    AccountRemovalPhotoPointerPreimageCursor? NextCursor);

/// <summary>
/// Optional SELECT-only recovery input after the store's ordinary lease and
/// initialization, which may create lock state or apply pending migrations.
/// The request must carry the reviewed account identity, including a canonical
/// nonempty incarnation ID. Historical operations without the 0082 preimage
/// or reviewed incarnation remain held.
/// </summary>
public interface IAccountRemovalPhotoPointerPreimageStore
{
    Task<AccountRemovalPhotoPointerPreimagePage> ReadAccountRemovalPhotoPointerPreimagePageAsync(
        AccountRemovalSqlIntentStart request,
        AccountRemovalPhotoPointerPreimageCursor? cursor,
        int limit,
        CancellationToken cancellationToken);
}
