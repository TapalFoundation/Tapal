using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>
/// The one issuer bound to a mail store for retained rule-document authority.
/// This contract is independent of UI rule types and does not itself mutate mail.
/// </summary>
public interface IRetainedMailRuleDocumentIssuer
{
    IRetainedMailRuleDocumentOperation RetainOperation(IRetainedMailRuleDocumentAdmission admission);
}

/// <summary>
/// Keeps the issuer's document ownership until a conditional store command
/// has settled, including an uncertain commit or cancellation.
/// </summary>
public interface IRetainedMailRuleDocumentOperation : IDisposable
{
    string Generation { get; }
    string Fingerprint { get; }
    IReadOnlyList<AdmittedMailRule> Rules { get; }
    IReadOnlyList<RuleApplyActionProposal> PreviewFutureListAction(MailMessageSummary message,
        MailProviderKind providerKind,IReadOnlyDictionary<string,MailFolder> folders,
        RuleOriginalFutureOrigin origin) => Array.Empty<RuleApplyActionProposal>();
    IReadOnlyList<RuleApplyActionProposal> PreviewSafeActions(
        MailMessageSummary message,
        MailProviderKind providerKind,
        IReadOnlyDictionary<string, MailFolder> foldersById,
        IReadOnlyDictionary<string, MailLabel> labelsById,
        IReadOnlyDictionary<string, string?> activeThunderbirdRuns);
}

public enum AdmittedMailRuleMatchField
{
    From,
    To,
    Subject,
    Preview,
    AnyText,
    ExactFutureListId
}

public enum AdmittedMailRuleActionKind
{
    MarkRead,
    Flag,
    MoveToFolder,
    ApplyLabel
}

/// <summary>
/// An immutable projection of one normalized rule in the complete admitted
/// document. The issuer preserves null versus empty folder scope.
/// </summary>
public sealed record AdmittedMailRule(
    string Id,
    string Name,
    int Order,
    bool IsEnabled,
    AdmittedMailRuleMatchField MatchField,
    string Pattern,
    AdmittedMailRuleActionKind ActionKind,
    string? TargetId,
    string? TargetName,
    string? TargetProviderPath,
    string? TargetAccountId,
    bool StopProcessing,
    string? MatchAccountId,
    IReadOnlyList<string>? MatchFolderIds,
    string? ThunderbirdImportRunFingerprint = null)
{
    // Historical saved-definition data only. These fields cannot restore or
    // grant Thunderbird import custody/creation/effect permission.
    public string? ThunderbirdImportCreationToken { get; init; }
    public bool ThunderbirdImportCustody { get; init; }
    public MailFutureListRoutingScope? FutureListRoutingScope { get; init; }
}

/// <summary>Interface shape is not authority. Only the SAME bound issuer's private, active, one-use object is accepted.</summary>
public interface IRetainedMailFutureRulePublication { }
public enum MailFutureRuleFileObservation { KnownEnabledPublication, KnownDisabledPublication, CurrentRead, LocalStopRead, PreparationBaseRead }
/// <summary>Validated issuer DATA, returned only after checking the real Save/read Task, post admission and callback lifetime.</summary>
public sealed record MailFutureRulePublicationFacts(string ActivationId,long ExpectedRevision,string DatabaseEpoch,
    string BaseGeneration,string BaseFingerprint,MailFutureRuleFileObservation Observation,
    string? CurrentGeneration,string? CurrentFingerprint);
public interface IRetainedMailFutureRulePublicationIssuer : IRetainedMailRuleDocumentIssuer
{
    MailFutureRulePublicationFacts RequireOriginalFutureRulePublication(IRetainedMailFutureRulePublication publication,
        object actualStore,IRetainedMailRuleDocumentOperation? actualPostOperation);
    // Called only by the original transaction's retainCommitted hook AFTER its
    // genuine Commit Task returned, before any account/file/profile retirement.
    void RetainOriginalFutureRoutingCommit(IRetainedMailFutureRulePublication publication,object actualStore,
        MailFutureRoutingMutationResult committed);
    void RetainOriginalFutureRoutingUncertainty(IRetainedMailFutureRulePublication publication,object actualStore);
}
