namespace Tapal.App.ViewModels;

public sealed partial class McpClientViewModel
{
    private MainWindowViewModel? mcpOwner;
    private bool hasBoundMcpOwner;
    private string? authorizedProperty;
    private long propertyAttempt;

    internal void BindMcpOwner(MainWindowViewModel owner, bool bound)
    {
        owner.AssertOwnedMcpRowMutation();
        if (mcpOwner is not null && !ReferenceEquals(mcpOwner, owner))
            throw new InvalidOperationException("A helper row cannot change view-model ownership.");
        mcpOwner = owner;
        hasBoundMcpOwner = bound;
    }

    public string OneTimeToken
    {
        get => oneTimeToken;
        set => SetOwnedRowProperty(ref oneTimeToken, value, nameof(OneTimeToken), nameof(HasOneTimeToken));
    }

    public bool IsRevoked
    {
        get => isRevoked;
        set => SetOwnedRowProperty(ref isRevoked, value, nameof(IsRevoked), nameof(StatusLabel));
    }

    private void SetOwnedRowProperty<T>(ref T storage, T value, string propertyName, string derivedProperty)
    {
        mcpOwner?.AssertOwnedMcpRowMutation();
        var allowed = string.Equals(authorizedProperty, propertyName, StringComparison.Ordinal);
        authorizedProperty = null; // consume before callback reentry
        if (hasBoundMcpOwner && !allowed)
            throw new InvalidOperationException("Only the helper presentation owner may mutate its bound row.");
        if (EqualityComparer<T>.Default.Equals(storage, value)) return;
        var attempt = checked(++propertyAttempt);
        mcpOwner?.RecordOwnedMcpRowMutation();
        OnPropertyChanging(propertyName);
        EnsureContinuation(attempt);
        storage = value;
        OnPropertyChanged(propertyName);
        EnsureContinuation(attempt);
        OnPropertyChanged(derivedProperty);
        EnsureContinuation(attempt);
    }

    private void EnsureContinuation(long attempt)
    {
        if (attempt != propertyAttempt || mcpOwner is { CanContinueOwnedMcpRowMutation: false })
            throw new McpClientPresentationHeldException();
    }

    internal void MarkRevokedOwned(MainWindowViewModel owner) =>
        MutateOwned(owner, nameof(IsRevoked), () => IsRevoked = true);

    internal void SetOneTimeTokenOwned(MainWindowViewModel owner, string value) =>
        MutateOwned(owner, nameof(OneTimeToken), () => OneTimeToken = value);

    private void MutateOwned(MainWindowViewModel owner, string propertyName, Action action)
    {
        if (!ReferenceEquals(mcpOwner, owner))
            throw new InvalidOperationException("Use the row's exact helper presentation owner.");
        owner.AssertOwnedMcpRowMutation();
        authorizedProperty = propertyName;
        try { action(); }
        finally { authorizedProperty = null; }
    }

    internal long ForgetOwnedOneTimeToken(MainWindowViewModel owner)
    {
        if (!ReferenceEquals(mcpOwner, owner))
            throw new InvalidOperationException("Use the row's exact helper presentation owner.");
        owner.AssertOwnedMcpRetirement();
        propertyAttempt = checked(propertyAttempt + 1);
        oneTimeToken = string.Empty;
        return propertyAttempt;
    }

    internal void NotifyForgottenOneTimeToken(MainWindowViewModel owner, long attempt)
    {
        if (!ReferenceEquals(mcpOwner, owner))
            throw new InvalidOperationException("Use the row's exact helper presentation owner.");
        owner.AssertOwnedMcpRowMutation();
        EnsureContinuation(attempt);
        if (!string.IsNullOrEmpty(oneTimeToken)) throw new McpClientPresentationHeldException();
        OnPropertyChanged(nameof(OneTimeToken));
        EnsureContinuation(attempt);
        OnPropertyChanged(nameof(HasOneTimeToken));
        EnsureContinuation(attempt);
    }

    internal bool OwnsExactOneTimeToken(MainWindowViewModel owner, string expectedToken)
    {
        if (!ReferenceEquals(mcpOwner, owner))
            throw new InvalidOperationException("Use the row's exact helper presentation owner.");
        owner.AssertOwnedMcpRetirement();
        return ReferenceEquals(oneTimeToken, expectedToken);
    }
}
