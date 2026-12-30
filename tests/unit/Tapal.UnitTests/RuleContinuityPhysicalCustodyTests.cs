using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class RuleContinuityPhysicalCustodyTests
{
    [Fact]
    public async Task NativeMarkerPhysicalPrerequisite_rejects_foreign_lease_and_self_close_and_joins_marker_before_exclusion_release()
    {
        var root = CreatePrivateTempDirectory("tapal-unit-native-marker-prereq-");
        try
        {
            var binding = CreateValidBinding();
            var foreignRules = Path.Combine(root, "foreign-rules");
            CreatePrivateSubdirectory(foreignRules);

            await using (var foreignLease = new UnknownForeignNativeLease(binding))
            {
                Assert.Throws<InvalidOperationException>(() =>
                    new RuleContinuityMarkerFileSession(foreignRules, foreignLease));
                Assert.Empty(Directory.GetFileSystemEntries(foreignRules));
            }

            var events = new List<string>();
            var store = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            var lease1 = new TestNativeLease(binding, store, trustedFreshIssuer: null, events: events);
            var lease2 = new TestNativeLease(binding, store, trustedFreshIssuer: null, events: null);
            RuleContinuityMarkerFileSession? marker1 = null;
            RuleContinuityMarkerFileSession? marker2 = null;

            try
            {
                var rules1 = Path.Combine(root, "rules-1");
                var rules2 = Path.Combine(root, "rules-2");
                CreatePrivateSubdirectory(rules1);
                CreatePrivateSubdirectory(rules2);

                marker1 = new RuleContinuityMarkerFileSession(rules1, lease1);
                marker2 = new RuleContinuityMarkerFileSession(rules2, lease2);

                Assert.True(marker1.HasActualNativeOwner(lease1));
                Assert.False(marker1.HasActualNativeOwner(lease2));
                Assert.Throws<InvalidOperationException>(() =>
                    lease2.RetainActualMarkerPhysicalPrerequisite(marker1));
                Assert.Throws<InvalidOperationException>(() =>
                    lease1.RetainActualMarkerPhysicalPrerequisite(marker2));

                lease1.OnReleaseCallback = _ =>
                {
                    var cached = marker1.ActualCachedPhysicalRetirement;
                    events.Add(cached is { IsCompleted: true }
                        ? "MarkerCachedRetirementCompletedBeforeReleaseExclusion"
                        : "MarkerCachedRetirementNotCompletedBeforeReleaseExclusion");
                    return ValueTask.CompletedTask;
                };

                await lease1.RunRetainedAsync(async () =>
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => lease1.DisposeAsync().AsTask());
                    await Assert.ThrowsAsync<InvalidOperationException>(() => lease1.ClosePhysicalAsync());
                    Assert.True(lease1.IsCurrentlyOwned);
                    return true;
                }, CancellationToken.None);

                Assert.True(lease1.IsCurrentlyOwned);
                await lease1.DisposeAsync();
                Assert.False(lease1.IsCurrentlyOwned);

                Assert.Contains("MarkerCachedRetirementCompletedBeforeReleaseExclusion", events);
                var markerVerifiedIndex = events.IndexOf("MarkerCachedRetirementCompletedBeforeReleaseExclusion");
                var releaseStartIndex = events.IndexOf("ReleaseExclusion:Start");
                var releaseEndIndex = events.IndexOf("ReleaseExclusion:End");
                Assert.True(releaseStartIndex >= 0);
                Assert.True(markerVerifiedIndex >= releaseStartIndex);
                Assert.True(releaseEndIndex > markerVerifiedIndex);
            }
            finally
            {
                if (marker1 is not null)
                    await marker1.DisposeAsync();
                if (marker2 is not null)
                    await marker2.DisposeAsync();
                await lease1.DisposeAsync();
                await lease2.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task NativeMarkerPhysicalPrerequisite_coordinator_joins_active_marker_source_inspection_before_native_exclusion_release()
    {
        var root = CreatePrivateTempDirectory("tapal-unit-native-marker-inflight-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;

            var store = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            var events = new List<string>();
            var enrolled = await EnrollFreshProfileAsync(root, store, ct);

            using var enteredMarkerCallback = new ManualResetEventSlim(false);
            using var allowMarkerFinish = new ManualResetEventSlim(false);
            var markerGateEntered = 0;
            var backing = new TestBacking(store, events: events);
            var coordinator = new RuleOriginalContinuityStoreCoordinator(
                enrolled.Binding, backing, enrolled.PrivateRulesRoot);
            var issuer = new TestSourceReadOwnerIssuer();
            coordinator.BindSourceReadOwnerIssuer(issuer);

            var inspectionLease = await coordinator.AcquireSourceInspectionAsync(
                new TestSourceReadContext(issuer, enrolled.Binding, enrolled.PrivateRulesRoot, () =>
                {
                    if (events.Contains("Read:MarkerKey") &&
                        Interlocked.CompareExchange(ref markerGateEntered, 1, 0) == 0)
                    {
                        enteredMarkerCallback.Set();
                        Assert.True(allowMarkerFinish.Wait(TimeSpan.FromSeconds(10)));
                    }

                    return true;
                }),
                ct);

            var readTask = Task.Run(() => inspectionLease.ReadSourceDomainsAsync(ct), ct);
            Assert.True(enteredMarkerCallback.Wait(TimeSpan.FromSeconds(10)));
            Assert.DoesNotContain("ReleaseExclusion:Start", events);

            var disposeLeaseTask = Task.Run(async () => await inspectionLease.DisposeAsync(), ct);
            await Task.Delay(50, ct);
            Assert.False(disposeLeaseTask.IsCompleted);
            Assert.DoesNotContain("ReleaseExclusion:Start", events);

            allowMarkerFinish.Set();
            var facts = await readTask;
            await Assert.ThrowsAsync<InvalidOperationException>(() => disposeLeaseTask);
            await inspectionLease.JoinPhysicalRetirementAsync();
            Assert.Contains("ReleaseExclusion:End", events);
            await Assert.ThrowsAsync<InvalidOperationException>(() => facts.DisposeAsync().AsTask());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task NativeReceiptBufferCustody_isolates_receipts_refuses_foreign_and_displaced_copies_and_retires_before_exclusion()
    {
        var root = CreatePrivateTempDirectory("tapal-unit-native-receipt-custody-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;

            var enrolled = await EnrollFreshProfileAsync(root, new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>(), ct);
            var binding = enrolled.Binding;

            var events = new List<string>();
            var sharedBackingStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>(enrolled.NativeStore);
            var lease1 = new TestNativeLease(binding, sharedBackingStore, trustedFreshIssuer: null, events: events);
            var lease2 = new TestNativeLease(binding, sharedBackingStore, trustedFreshIssuer: null, events: null);
            try
            {
                var readResult1 = await lease1.ReadExistingAsync(RuleContinuityNativeItem.Anchor, ct);
                var receipt1 = Assert.IsType<RuleContinuityNativeItemReceipt>(readResult1.Receipt);
                Assert.True(lease1.OwnsReceipt(receipt1));
                Assert.False(lease2.OwnsReceipt(receipt1));

                var copy1 = lease1.CopyExistingBytes(receipt1);
                var originalSnapshot = (byte[])copy1.Clone();
                Assert.Equal(sharedBackingStore[RuleContinuityNativeItem.Anchor], copy1);
                copy1[0] ^= 0xFF;
                Assert.Equal(originalSnapshot, lease1.CopyExistingBytes(receipt1));

                Assert.Throws<InvalidOperationException>(() => lease2.CopyExistingBytes(receipt1));

                var keyReadResult = await lease1.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey, ct);
                var keyReceipt = Assert.IsType<RuleContinuityNativeItemReceipt>(keyReadResult.Receipt);
                var keyBytes = lease1.CopyExistingBytes(keyReceipt);
                Assert.Equal(32, keyBytes.Length);

                Assert.True(RuleContinuityAnchorCodec.TryDecode(
                    Encoding.UTF8.GetString(originalSnapshot), out var decodedAnchor));
                Assert.NotNull(decodedAnchor);

                var updatedAnchorData = decodedAnchor! with
                {
                    Sequence = decodedAnchor.Sequence + 1,
                    JournalHeadFloor = decodedAnchor.JournalHeadFloor + 1
                };
                Assert.True(RuleContinuityAnchorCodec.TryEncode(updatedAnchorData, out var updatedEncoded));
                var updatedBytes = updatedEncoded!.CopyUtf8Bytes();

                var replaceResult = await lease1.ReplaceExistingAsync(receipt1, updatedBytes, ct);
                var receipt2 = Assert.IsType<RuleContinuityNativeItemReceipt>(replaceResult.Receipt);
                Assert.Equal(RuleContinuityNativeWriteState.Accepted, replaceResult.NativeWriteState);
                Assert.False(lease1.OwnsReceipt(receipt1));
                Assert.True(lease1.OwnsReceipt(receipt2));
                Assert.Throws<InvalidOperationException>(() => lease1.CopyExistingBytes(receipt1));
                Assert.Equal(updatedBytes, lease1.CopyExistingBytes(receipt2));

                lease1.ReadInterceptor = _ => throw new IOException("Simulated native read failure.");
                var failedRead = await lease1.ReadExistingAsync(RuleContinuityNativeItem.Anchor, ct);
                Assert.NotNull(failedRead.Failure);
                Assert.Null(failedRead.Receipt);
                lease1.ReadInterceptor = null;

                await Assert.ThrowsAsync<IOException>(() => lease1.DisposeAsync().AsTask());
                await lease1.ClosePhysicalAsync();
                Assert.False(lease1.IsCurrentlyOwned);
                Assert.False(lease1.OwnsReceipt(receipt2));
                Assert.Throws<InvalidOperationException>(() => lease1.CopyExistingBytes(receipt2));

                var postCloseRead = await lease1.ReadExistingAsync(RuleContinuityNativeItem.Anchor, ct);
                Assert.Equal(RuleContinuityAuthorityHeldReason.OwnershipUnavailable, postCloseRead.HeldReason);
                Assert.Null(postCloseRead.Receipt);
                Assert.Equal(1, events.Count(e => e == "ReleaseExclusion:End"));

                await Assert.ThrowsAsync<IOException>(() => lease1.DisposeAsync().AsTask());
                Assert.Equal(1, events.Count(e => e == "ReleaseExclusion:End"));
            }
            finally
            {
                try { await lease1.DisposeAsync(); } catch (IOException) { }
                await lease2.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task SourceInspection_ancestor_self_wait_catches_nested_A_to_B_to_A_and_anchor_helper_handles_valid_and_corrupt_anchors()
    {
        var root = CreatePrivateTempDirectory("tapal-unit-source-inspection-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;

            var store = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            var enrolled = await EnrollFreshProfileAsync(root, store, ct);

            var events = new List<string>();
            var backing = new TestBacking(store, events: events);
            var coordinator = new RuleOriginalContinuityStoreCoordinator(
                enrolled.Binding, backing, enrolled.PrivateRulesRoot);
            var nestedCoordinator = new RuleOriginalContinuityStoreCoordinator(
                enrolled.Binding, backing, enrolled.PrivateRulesRoot);

            var issuer = new TestSourceReadOwnerIssuer();
            coordinator.BindSourceReadOwnerIssuer(issuer);
            nestedCoordinator.BindSourceReadOwnerIssuer(issuer);

            var leaseSelfWaitVerified = false;
            RuleOriginalSourceInspectionLease? leaseForSelfWait = null;
            var context = new TestSourceReadContext(issuer, enrolled.Binding, enrolled.PrivateRulesRoot, () =>
            {
                if (events.Contains("Read:MarkerKey") && !leaseSelfWaitVerified && leaseForSelfWait is { } activeLease)
                {
                    leaseSelfWaitVerified = true;
                    Assert.Throws<InvalidOperationException>(() => activeLease.DisposeAsync().AsTask().GetAwaiter().GetResult());
                    Assert.Throws<InvalidOperationException>(() => activeLease.JoinPhysicalRetirementAsync().GetAwaiter().GetResult());
                }
                return true;
            });
            var lease = await coordinator.AcquireSourceInspectionAsync(context, ct);
            leaseForSelfWait = lease;
            Assert.True(coordinator.OwnsSourceInspectionLease(lease));

            var facts = await lease.ReadSourceDomainsAsync(ct);
            Assert.True(leaseSelfWaitVerified);
            await lease.DisposeAsync();
            Assert.Contains("ReleaseExclusion:End", events);
            Assert.True(coordinator.OwnsSourceInspectionFacts(facts));
            Assert.Null(lease.FirstFailure);
            Assert.Null(facts.FirstFailure);

            RuleOriginalSourceContinuityObservation? observed = null;
            await facts.RunRetainedUseAsync(async obs =>
            {
                observed = obs;

                await Assert.ThrowsAsync<InvalidOperationException>(() => facts.DisposeAsync().AsTask());
                await Assert.ThrowsAsync<InvalidOperationException>(() => facts.JoinBufferRetirementAsync());

                // Nested A -> B -> A transition: enter independent inner inspection/consumer B
                // while outer frame A stays active and attempt to close/join A's owners from B.
                await Task.Yield();
                var nestedContext = new TestSourceReadContext(issuer, enrolled.Binding, enrolled.PrivateRulesRoot);
                var nestedLease = await nestedCoordinator.AcquireSourceInspectionAsync(nestedContext, ct);
                RuleOriginalSourceContinuityFacts? nestedFacts = null;
                try
                {
                    nestedFacts = await nestedLease.ReadSourceDomainsAsync(ct);
                    await nestedLease.DisposeAsync();
                    await nestedFacts.RunRetainedUseAsync(async _ =>
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(() => facts.DisposeAsync().AsTask());
                        await Assert.ThrowsAsync<InvalidOperationException>(() => facts.JoinBufferRetirementAsync());
                        await Assert.ThrowsAsync<InvalidOperationException>(() => nestedFacts.DisposeAsync().AsTask());
                        await Assert.ThrowsAsync<InvalidOperationException>(() => nestedFacts.JoinBufferRetirementAsync());
                        return true;
                    }, ct);
                }
                finally
                {
                    if (nestedFacts is not null)
                        await nestedFacts.DisposeAsync();
                    await nestedLease.DisposeAsync();
                }

                return true;
            }, ct);

            Assert.NotNull(observed);
            Assert.Equal(RuleOriginalSourceDomainReadState.Observed, observed!.KeyReadState);
            Assert.Equal(RuleOriginalSourceDomainReadState.Observed, observed.MarkerFileReadState);
            Assert.Equal(RuleOriginalSourceDomainReadState.Observed, observed.MarkerAuthenticationState);
            Assert.Equal(RuleOriginalSourceDomainReadState.Observed, observed.AnchorReadState);
            Assert.NotNull(observed.Anchor);
            Assert.Equal(RuleOriginalSourceInspectionFault.None, observed.FirstFault);
            Assert.True(observed.PhysicalOwnersRetirementAttempted);
            Assert.False(observed.PhysicalOwnerRetirementFailed);

            await facts.DisposeAsync();

            // Corrupt anchor bytes after CopyExistingBytes: anchor helper debt must still zero/join cleanly.
            var corruptEvents = new List<string>();
            store[RuleContinuityNativeItem.Anchor] = Encoding.UTF8.GetBytes("corrupt-anchor-payload-for-helper-debt-test");
            var corruptBacking = new TestBacking(store, events: corruptEvents);
            var corruptCoordinator = new RuleOriginalContinuityStoreCoordinator(
                enrolled.Binding, corruptBacking, enrolled.PrivateRulesRoot);
            corruptCoordinator.BindSourceReadOwnerIssuer(issuer);

            var corruptContext = new TestSourceReadContext(issuer, enrolled.Binding, enrolled.PrivateRulesRoot);
            var corruptLease = await corruptCoordinator.AcquireSourceInspectionAsync(corruptContext, ct);
            var corruptFacts = await corruptLease.ReadSourceDomainsAsync(ct);
            await Assert.ThrowsAsync<InvalidDataException>(() => corruptLease.DisposeAsync().AsTask());
            await Assert.ThrowsAsync<InvalidDataException>(() => corruptLease.JoinPhysicalRetirementAsync());

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                corruptFacts.RunRetainedUseAsync(_ => Task.FromResult(true), ct));

            await Assert.ThrowsAsync<InvalidDataException>(() => corruptFacts.DisposeAsync().AsTask());
            await corruptFacts.JoinBufferRetirementAsync();
            Assert.Contains("ReleaseExclusion:End", corruptEvents);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private sealed record EnrolledTestFixture(
        RuleContinuityProfileBinding Binding,
        string PrivateRulesRoot,
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> NativeStore);

    private static async Task<EnrolledTestFixture> EnrollFreshProfileAsync(
        string root,
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        CancellationToken ct)
    {
        var profilesRoot = Path.Combine(root, "profiles-v1");
        CreatePrivateSubdirectory(profilesRoot);
        var secretsDir = Path.Combine(root, "secrets");
        CreatePrivateSubdirectory(secretsDir);
        var secrets = new FileDevelopmentSecretStore(secretsDir);
        var installationId = "11111111111111111111111111111111";

        await using var creator = new RuleFreshProfileCreator(profilesRoot, installationId, secrets);
        await using var creation = await creator.CreateDistinctAsync(ct);
        var backing = new TestBacking(store, trustedFreshIssuer: creator);
        var session = new RuleFreshProfileEnrollmentSession(creator, backing);
        var result = await session.EnrollAsync(creation, ct);
        Assert.True(
            result.Disposition == RuleFreshProfileEnrollmentDisposition.ReadyWrittenAndReadBack,
            $"Unexpected enrollment disposition={result.Disposition}, HeldReason={result.HeldReason}, FailureType={result.FailureType}, Failure={result.Failure}");
        result.RequireCompletedRoutingFacts();

        return new EnrolledTestFixture(creation.Binding, creation.PrivateRulesRoot, store);
    }

    private static RuleContinuityProfileBinding CreateValidBinding() =>
        new(
            "11111111111111111111111111111111",
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "22222222222222222222222222222222");

    private static string CreatePrivateTempDirectory(string prefix)
    {
        var raw = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(raw, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return ResolveDirectoryRealPath(raw);
    }

    private static void CreatePrivateSubdirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string ResolveDirectoryRealPath(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return Path.GetFullPath(directoryPath);

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
    }

    private static void DeleteDirectorySafe(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class TestSourceReadOwnerIssuer : IRuleOriginalSourceReadOwnerIssuer
    {
        public bool OwnsSourceReadContext(RuleOriginalSourceReadContext context) =>
            context is TestSourceReadContext && ReferenceEquals(context.Issuer, this);
    }

    private sealed class TestSourceReadContext(
        IRuleOriginalSourceReadOwnerIssuer issuer,
        RuleContinuityProfileBinding binding,
        string privateRulesRoot,
        Func<bool>? isOwnedHook = null)
        : RuleOriginalSourceReadContext(issuer, binding, privateRulesRoot)
    {
        public override bool IsCurrentlyOwned => isOwnedHook?.Invoke() ?? true;
    }

    private sealed class UnknownForeignNativeLease(RuleContinuityProfileBinding binding)
        : RuleContinuityNativeLease(binding)
    {
        public override bool IsCurrentlyOwned => true;

        public override Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken) =>
            actualProducer();

        public override Task<RuleContinuityNativeOperationResult> ReadExistingAsync(
            RuleContinuityNativeItem item, CancellationToken cancellationToken) =>
            Task.FromResult(new RuleContinuityNativeOperationResult(
                RuleContinuityNativeOperation.ExistingRead,
                RuleContinuityNativeWriteState.NotAttempted,
                RuleContinuityAuthorityHeldReason.Unsupported,
                null,
                new InvalidOperationException("Foreign native lease.")));

        public override Task<RuleContinuityNativeOperationResult> AddFreshIfAbsentAsync(
            RuleContinuityNativeItem item,
            ReadOnlyMemory<byte> candidate,
            IRuleFreshProfileCreationReceipt actualCreation,
            CancellationToken cancellationToken) =>
            Task.FromResult(new RuleContinuityNativeOperationResult(
                RuleContinuityNativeOperation.AddFreshIfAbsent,
                RuleContinuityNativeWriteState.Refused,
                RuleContinuityAuthorityHeldReason.Unsupported,
                null,
                new InvalidOperationException("Foreign native lease.")));

        public override Task<RuleContinuityNativeOperationResult> ReplaceExistingAsync(
            RuleContinuityNativeItemReceipt expected,
            ReadOnlyMemory<byte> candidate,
            CancellationToken cancellationToken) =>
            Task.FromResult(new RuleContinuityNativeOperationResult(
                RuleContinuityNativeOperation.ReplaceExisting,
                RuleContinuityNativeWriteState.Refused,
                RuleContinuityAuthorityHeldReason.Unsupported,
                null,
                new InvalidOperationException("Foreign native lease.")));

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestBacking(
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer = null,
        List<string>? events = null)
        : IRuleContinuityNativeBacking
    {
        public Task<RuleContinuityNativeLease> AcquireAsync(
            RuleContinuityProfileBinding expectedBinding,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<RuleContinuityNativeLease>(
                new TestNativeLease(expectedBinding, store, trustedFreshIssuer, events));
        }
    }

    private sealed class TestNativeLease(
        RuleContinuityProfileBinding binding,
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer,
        List<string>? events)
        : RuleContinuityNativeLeaseOwner(binding, trustedFreshIssuer)
    {
        private int exclusionHeld = 1;

        public Func<RuleContinuityNativeItem, byte[]?>? ReadInterceptor { get; set; }
        public Func<RuleContinuityNativeCallFacts, ValueTask>? OnReleaseCallback { get; set; }

        protected override bool ExclusionIsHeld => Volatile.Read(ref exclusionHeld) != 0;

        protected override void ValidateExclusion()
        {
            if (!ExclusionIsHeld)
                throw new InvalidOperationException("Test native exclusion is released.");
        }

        protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
        {
            events?.Add($"Read:{item}");
            if (ReadInterceptor is { } interceptor)
                return interceptor(item);

            return store.TryGetValue(item, out var existing) ? (byte[])existing.Clone() : null;
        }

        protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            events?.Add($"Add:{item}");
            var added = store.TryAdd(item, (byte[])candidate.Clone());
            facts.WriteState = added ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
            return added;
        }

        protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            events?.Add($"Replace:{item}");
            store[item] = (byte[])candidate.Clone();
            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
        }

        protected override async ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
        {
            events?.Add("ReleaseExclusion:Start");
            try
            {
                if (OnReleaseCallback is { } callback)
                    await callback(facts).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref exclusionHeld, 0);
                events?.Add("ReleaseExclusion:End");
            }
        }
    }
}
