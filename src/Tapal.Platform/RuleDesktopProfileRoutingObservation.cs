using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Read-only existing native/key/authenticated-file routing check. It returns
/// no live authority receipt, grants no Apply/replay/Undo/fresh enrollment, and
/// does not reconcile SQL. The established coordinator must separately compare
/// every retained original against actual SQL under its lifecycle. No missing
/// input is created/replaced here; unsupported/foreign/uncertain remains held.
/// </summary>
public static class RuleDesktopProfileRoutingObservation
{
    public static Task RequireExistingAsync(string existingPrivateRulesRoot,
        RuleContinuityProfileBinding binding, string recordedAuthorityGeneration,
        CancellationToken cancellationToken) => RequireExistingOnConfiguredPlatformAsync(existingPrivateRulesRoot,
            binding, recordedAuthorityGeneration, new DesktopRuleContinuityNativeBacking(null), cancellationToken);

    public static async Task RequireExistingOnConfiguredPlatformAsync(string existingPrivateRulesRoot,
        RuleContinuityProfileBinding binding, string recordedAuthorityGeneration,
        IRuleContinuityNativeBacking actualHostNativeBacking, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualHostNativeBacking); cancellationToken.ThrowIfCancellationRequested();
        RuleContinuityNativeLease? native = null; Exception? first = null;
        void Record(Exception error) { first ??= error; }
        try
        {
            native = await actualHostNativeBacking.AcquireAsync(binding, cancellationToken).ConfigureAwait(false);
            // Native exclusion is retained through the actual file/key producer;
            // neither its own close nor Data lifecycle is acquired inside it.
            await native.RunRetainedAsync(async () =>
            {
                RuleContinuityMarkerFileSession? marker = null; byte[]? anchorBytes = null;
                try
                {
                    var anchorRead = await native.ReadExistingAsync(RuleContinuityNativeItem.Anchor, CancellationToken.None).ConfigureAwait(false);
                    if (anchorRead.Failure is not null) ExceptionDispatchInfo.Capture(anchorRead.Failure).Throw();
                    var keyRead = await native.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey, CancellationToken.None).ConfigureAwait(false);
                    if (keyRead.Failure is not null) ExceptionDispatchInfo.Capture(keyRead.Failure).Throw();
                    if (anchorRead.HeldReason is not null || keyRead.HeldReason is not null ||
                        anchorRead.Receipt is not { Kind: RuleContinuityNativeReceiptKind.ExistingRead } anchor ||
                        keyRead.Receipt is not { Kind: RuleContinuityNativeReceiptKind.ExistingRead } key ||
                        !native.OwnsReceipt(anchor) || !native.OwnsReceipt(key)) throw Held();
                    anchorBytes = native.CopyExistingBytes(anchor);
                    if (!RuleContinuityAnchorCodec.TryDecode(anchorBytes, out var data) || data is null) throw Held();
                    if (data.Binding != binding || data.AuthorityGeneration != recordedAuthorityGeneration ||
                        data.Stage is RuleContinuityAnchorStage.EnrollmentPending or RuleContinuityAnchorStage.SupportedRestoreHeld ||
                        data.PublicationPending) throw Held();
                    marker = new(existingPrivateRulesRoot, native);
                    var actual = await marker.ReadExistingAsync(anchor, key, CancellationToken.None).ConfigureAwait(false);
                    if (actual.Failure is not null) ExceptionDispatchInfo.Capture(actual.Failure).Throw();
                    if (actual.HeldReason is not null || actual.Acknowledgement is not { } acknowledgement ||
                        !marker.OwnsAcknowledgement(acknowledgement) || !native.OwnsReceipt(anchor) || !native.OwnsReceipt(key) ||
                        acknowledgement.Binding != binding || acknowledgement.Marker.Header.AuthorityGeneration != recordedAuthorityGeneration)
                        throw Held();
                    return true; // Data-only completed observation; owners retire below.
                }
                catch (Exception error) { Record(error); throw; }
                finally
                {
                    if (marker is not null) try { await marker.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { Record(error); }
                    if (anchorBytes is not null) CryptographicOperations.ZeroMemory(anchorBytes);
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { Record(error); }
        finally { if (native is not null) try { await native.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { Record(error); } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static InvalidOperationException Held() => new("The selected profile continuity remains held; no key, anchor or marker was changed.");
}
