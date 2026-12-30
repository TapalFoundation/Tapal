// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class CleaningListIdProtectiveCompatibilityEndTests
{
    [Fact]
    public async Task ListId_same_identifier_different_descriptions_and_case_forms_single_cross_account_group()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            await fixture.SeedAccountsAsync("acct-1", "acct-2");

            await fixture.SeedListMessageAsync(
                "msg-work-list", "acct-1", "acct-1-inbox",
                "updates@example.org", "Weekly update 1",
                "List-ID: \"Weekly Product Updates\" <News.Example.ORG>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-personal-list", "acct-2", "acct-2-inbox",
                "digest@example.org", "Weekly update 2",
                "List-Id: Different Human Label <news.example.org>\r\n");

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var listGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup)
                    .ToArray();
                var singleGroup = Assert.Single(listGroups);
                Assert.StartsWith("list-id:", singleGroup.Id, StringComparison.Ordinal);
                Assert.Equal("List: news.example.org", singleGroup.Title);
                Assert.Equal(2, singleGroup.Count);
                Assert.Equal(2, singleGroup.AccountCount);
                Assert.Contains("msg-work-list", singleGroup.MessageIds);
                Assert.Contains("msg-personal-list", singleGroup.MessageIds);
            });
        });
    }

    [Fact]
    public async Task ListId_folded_spaces_and_tabs_ignored_only_inside_admitted_ascii_dot_atom()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");

            // Valid folded + internal spaces/tabs inside ASCII dot-atom collapse cleanly to one list-id: group.
            await fixture.SeedListMessageAsync(
                "msg-folded-1", "acct-1", "acct-1-inbox",
                "a@example.org", "Folded list 1",
                "List-ID: Updates <news.\r\n\texample.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-folded-2", "acct-1", "acct-1-inbox",
                "b@example.org", "Folded list 2",
                "List-ID: Updates < \tnews . example . org\t >\r\n");

            // Non-admitted non-ASCII values keep distinct legacy list: keys without stripping spaces/tabs.
            await fixture.SeedListMessageAsync(
                "msg-nonascii-1", "acct-1", "acct-1-inbox",
                "c@example.org", "Non-ASCII list 1",
                "List-ID: <caf\u00E9.example.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-nonascii-2", "acct-1", "acct-1-inbox",
                "d@example.org", "Non-ASCII list 2",
                "List-ID: <caf\u00E9 .example.org>\r\n");

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var listGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup)
                    .ToArray();
                Assert.Equal(3, listGroups.Length);

                var normalized = Assert.Single(listGroups, g => g.Id.StartsWith("list-id:", StringComparison.Ordinal));
                Assert.Equal("List: news.example.org", normalized.Title);
                Assert.Equal(2, normalized.Count);
                Assert.Contains("msg-folded-1", normalized.MessageIds);
                Assert.Contains("msg-folded-2", normalized.MessageIds);

                var fallbackGroups = listGroups.Where(g => g.Id.StartsWith("list:", StringComparison.Ordinal)).ToArray();
                Assert.Equal(2, fallbackGroups.Length);
                Assert.All(fallbackGroups, g => Assert.Equal(1, g.Count));
            });
        });
    }

    [Fact]
    public async Task ListId_distinct_punctuation_preserves_groups_and_per_account_facets_and_consent()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");

            await fixture.SeedListMessageAsync(
                "msg-plus-acct1", "acct-1", "acct-1-inbox",
                "team@example.org", "Plus list 1",
                "List-ID: <team+a.example.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-plus-acct2", "acct-2", "acct-2-inbox",
                "team@example.org", "Plus list 2",
                "List-ID: <team+a.example.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-dot-acct1", "acct-1", "acct-1-inbox",
                "team@example.org", "Dot list",
                "List-ID: <team.a.example.org>\r\n");

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var listGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup)
                    .ToArray();
                Assert.Equal(2, listGroups.Length);

                var plusGroup = Assert.Single(listGroups, g => g.Title == "List: team+a.example.org");
                var dotGroup = Assert.Single(listGroups, g => g.Title == "List: team.a.example.org");
                Assert.NotEqual(plusGroup.Id, dotGroup.Id);
                Assert.Equal(2, plusGroup.AccountCount);
                Assert.Equal(1, dotGroup.AccountCount);

                // Saving an account choice for team+a splits ONLY team+a into per-account facets;
                // acct-2 does NOT inherit acct-1's consent/choice, and team.a stays untouched.
                viewModel.SelectedCleaningGroup = plusGroup;
                viewModel.SelectedCleaningPreferenceAccount = Assert.Single(
                    viewModel.CleaningPreferenceAccountOptions,
                    option => option.AccountId == "acct-1");
                await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);

                var plusFacets = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup && g.Title == "List: team+a.example.org")
                    .ToArray();
                Assert.Equal(2, plusFacets.Length);

                var acct1Facet = Assert.Single(plusFacets, g => g.AccountIds.SequenceEqual(["acct-1"]));
                var acct2Facet = Assert.Single(plusFacets, g => g.AccountIds.SequenceEqual(["acct-2"]));
                Assert.True(acct1Facet.HasLearnedDecision);
                Assert.Contains("keep", acct1Facet.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.False(acct2Facet.HasLearnedDecision);
                Assert.Equal(string.Empty, acct2Facet.LearnedDecisionLabel);

                var untouchedDot = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: team.a.example.org");
                Assert.False(untouchedDot.HasLearnedDecision);
            });
        });
    }

    [Fact]
    public async Task ListId_255_octet_admitted_256_non_ascii_and_invalid_dots_refuse_normalization()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");

            var valid255Upper = new string('A', 251) + ".ORG";
            var valid255Lower = new string('a', 251) + ".org";
            Assert.Equal(255, valid255Lower.Length);

            var tooLong256 = new string('b', 252) + ".org";
            Assert.Equal(256, tooLong256.Length);

            await fixture.SeedListMessageAsync("msg-255-upper", "acct-1", "acct-1-inbox", "a@example.org", "255 upper", $"List-ID: <{valid255Upper}>\r\n");
            await fixture.SeedListMessageAsync("msg-255-lower", "acct-1", "acct-1-inbox", "a@example.org", "255 lower", $"List-ID: <{valid255Lower}>\r\n");
            await fixture.SeedListMessageAsync("msg-256", "acct-1", "acct-1-inbox", "b@example.org", "256 octets", $"List-ID: <{tooLong256}>\r\n");
            await fixture.SeedListMessageAsync("msg-nonascii", "acct-1", "acct-1-inbox", "c@example.org", "Non-ASCII", "List-ID: <caf\u00E9.example.org>\r\n");
            await fixture.SeedListMessageAsync("msg-lead-dot", "acct-1", "acct-1-inbox", "d@example.org", "Lead dot", "List-ID: <.lead.example.org>\r\n");
            await fixture.SeedListMessageAsync("msg-trail-dot", "acct-1", "acct-1-inbox", "e@example.org", "Trail dot", "List-ID: <trail.example.org.>\r\n");
            await fixture.SeedListMessageAsync("msg-double-dot", "acct-1", "acct-1-inbox", "f@example.org", "Double dot", "List-ID: <double..example.org>\r\n");
            await fixture.SeedListMessageAsync("msg-no-dot", "acct-1", "acct-1-inbox", "g@example.org", "No dot", "List-ID: <nodotatom>\r\n");

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var listGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup)
                    .ToArray();

                var admitted = Assert.Single(listGroups, g => g.Id.StartsWith("list-id:", StringComparison.Ordinal));
                Assert.Equal(2, admitted.Count);
                Assert.Contains("msg-255-upper", admitted.MessageIds);
                Assert.Contains("msg-255-lower", admitted.MessageIds);

                var refused = listGroups.Where(g => g.Id.StartsWith("list:", StringComparison.Ordinal)).ToArray();
                Assert.Equal(6, refused.Length);
                Assert.All(refused, g => Assert.Equal(1, g.Count));
            });
        });
    }

    [Fact]
    public async Task ListId_bracket_duplicates_order_case_varied_names_trailing_text_retain_fallback_and_folded_single_counts_once()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");

            // Multiple brackets in single header -> fallback list:
            await fixture.SeedListMessageAsync(
                "msg-multi-bracket", "acct-1", "acct-1-inbox", "a@example.org", "Multi bracket",
                "List-ID: <first.example.org> <second.example.org>\r\n");
            // Duplicate List-ID headers in distinct order -> ListIdFieldCount == 2 -> fallback list:, separate groups!
            await fixture.SeedListMessageAsync(
                "msg-dup-ab", "acct-1", "acct-1-inbox", "b@example.org", "Dup AB",
                "List-ID: <one.example.org>\r\nList-ID: <two.example.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-dup-ba", "acct-1", "acct-1-inbox", "b@example.org", "Dup BA",
                "List-ID: <two.example.org>\r\nList-ID: <one.example.org>\r\n");
            // Trailing non-whitespace text after '>' -> fallback list:
            await fixture.SeedListMessageAsync(
                "msg-trailing", "acct-1", "acct-1-inbox", "c@example.org", "Trailing text",
                "List-ID: <trail.example.org> trailing\r\n");
            // Case-varied header names and a single folded header (counted once!) merge into one list-id: group:
            await fixture.SeedListMessageAsync(
                "msg-name-upper", "acct-1", "acct-1-inbox", "d@example.org", "Header name upper",
                "LIST-ID: <daily.example.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-folded-single", "acct-1", "acct-1-inbox", "d@example.org", "Folded single",
                "list-id: Daily Digest\r\n <DAILY.example.org>\r\n");

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var listGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup)
                    .ToArray();

                var daily = Assert.Single(listGroups, g => g.Id.StartsWith("list-id:", StringComparison.Ordinal));
                Assert.Equal("List: daily.example.org", daily.Title);
                Assert.Equal(2, daily.Count);
                Assert.Contains("msg-name-upper", daily.MessageIds);
                Assert.Contains("msg-folded-single", daily.MessageIds);

                var fallbacks = listGroups.Where(g => g.Id.StartsWith("list:", StringComparison.Ordinal)).ToArray();
                Assert.Equal(4, fallbacks.Length);
                Assert.All(fallbacks, g => Assert.Equal(1, g.Count));
            });
        });
    }

    [Fact]
    public async Task ListId_observed_old_keep_applies_only_to_exact_account_facet()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");

            const string rawAcct1ListId = "\"Work Digest\" <Digest.Example.ORG>";
            const string rawAcct2ListId = "\"Personal Digest\" <digest.example.org>";

            await fixture.SeedListMessageAsync(
                "msg-keep-acct1", "acct-1", "acct-1-inbox", "digest@example.org", "Acct1 digest",
                $"List-ID: {rawAcct1ListId}\r\n");
            await fixture.SeedListMessageAsync(
                "msg-keep-acct2", "acct-2", "acct-2-inbox", "digest@example.org", "Acct2 digest",
                $"List-ID: {rawAcct2ListId}\r\n");

            var legacyAcct1Id = LegacyListGroupId(rawAcct1ListId);
            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
            await preferences.SaveAsync(
                "acct-1",
                legacyAcct1Id,
                "List: Digest.Example.ORG",
                CleaningGroupPreferenceKind.Keep,
                null,
                null,
                "Observed legacy Keep for acct-1 only",
                CancellationToken.None);

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var digestFacets = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup && g.Title == "List: digest.example.org")
                    .ToArray();
                Assert.Equal(2, digestFacets.Length);

                var acct1Facet = Assert.Single(digestFacets, g => g.AccountIds.SequenceEqual(["acct-1"]));
                var acct2Facet = Assert.Single(digestFacets, g => g.AccountIds.SequenceEqual(["acct-2"]));

                Assert.True(acct1Facet.HasLearnedDecision);
                Assert.Contains("keep", acct1Facet.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(legacyAcct1Id, acct1Facet.PreferenceRemovalGroupId);

                Assert.False(acct2Facet.HasLearnedDecision);
                Assert.Equal(string.Empty, acct2Facet.LearnedDecisionLabel);
            });
        });
    }

    [Fact]
    public async Task ListId_observed_never_suggest_and_keep_preserve_conservative_precedence()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");

            const string rawAlertsAcct1 = "\"Work Alerts\" <Alerts.Example.ORG>";
            const string rawAlertsAcct2 = "\"Personal Alerts\" <alerts.example.org>";
            const string rawReleasesAcct1 = "\"Work Releases\" <Releases.Example.ORG>";
            const string rawReleasesAcct2 = "\"Personal Releases\" <releases.example.org>";

            await fixture.SeedListMessageAsync("msg-alerts-1", "acct-1", "acct-1-inbox", "alerts@example.org", "Alerts 1", $"List-ID: {rawAlertsAcct1}\r\n");
            await fixture.SeedListMessageAsync("msg-alerts-2", "acct-2", "acct-2-inbox", "alerts@example.org", "Alerts 2", $"List-ID: {rawAlertsAcct2}\r\n");
            await fixture.SeedListMessageAsync("msg-releases-1", "acct-1", "acct-1-inbox", "releases@example.org", "Releases 1", $"List-ID: {rawReleasesAcct1}\r\n");
            await fixture.SeedListMessageAsync("msg-releases-2", "acct-2", "acct-2-inbox", "releases@example.org", "Releases 2", $"List-ID: {rawReleasesAcct2}\r\n");

            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();

            // Case A: NeverSuggest on acct-1 hides ONLY acct-1 facet while acct-2 stays visible.
            var alertsLegacyAcct1 = LegacyListGroupId(rawAlertsAcct1);
            var alertsNormalized = NormalizedListGroupId("alerts.example.org");
            await preferences.SaveAsync(
                "acct-1",
                alertsLegacyAcct1,
                "List: alerts.example.org",
                CleaningGroupPreferenceKind.NeverSuggest,
                null,
                null,
                "Legacy NeverSuggest on acct-1",
                CancellationToken.None);

            // Case B: Legacy NeverSuggest + fresh Keep on same account -> hidden (NeverSuggest wins over Keep).
            await preferences.SaveAsync(
                "acct-1",
                alertsNormalized,
                "List: alerts.example.org",
                CleaningGroupPreferenceKind.Keep,
                null,
                null,
                "Fresh Keep on alerts",
                CancellationToken.None);

            // Case C: Legacy Keep + fresh AlwaysApplyAction on same account -> retains Keep (never promotes to AlwaysApplyAction).
            var releasesLegacyAcct1 = LegacyListGroupId(rawReleasesAcct1);
            var releasesNormalized = NormalizedListGroupId("releases.example.org");
            await preferences.SaveAsync(
                "acct-1",
                releasesLegacyAcct1,
                "List: releases.example.org",
                CleaningGroupPreferenceKind.Keep,
                null,
                null,
                "Legacy Keep on releases",
                CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1",
                releasesNormalized,
                "List: releases.example.org",
                CleaningGroupPreferenceKind.AlwaysApplyAction,
                "archive",
                "Archive",
                "Fresh AlwaysApplyAction on releases",
                CancellationToken.None);

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                // Alerts: acct-1 hidden (NeverSuggest beat fresh Keep), acct-2 visible without decision.
                var alertGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup && g.Title == "List: alerts.example.org")
                    .ToArray();
                var alertsAcct2 = Assert.Single(alertGroups);
                Assert.Equal(["acct-2"], alertsAcct2.AccountIds);
                Assert.False(alertsAcct2.HasLearnedDecision);

                // Releases: acct-1 retains Keep (legacy Keep beat fresh AlwaysApplyAction), acct-2 stays visible without decision.
                var releaseGroups = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup && g.Title == "List: releases.example.org")
                    .ToArray();
                Assert.Equal(2, releaseGroups.Length);

                var releasesAcct1 = Assert.Single(releaseGroups, g => g.AccountIds.SequenceEqual(["acct-1"]));
                Assert.True(releasesAcct1.HasLearnedDecision);
                Assert.Contains("keep", releasesAcct1.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Archive", releasesAcct1.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);

                var releasesAcct2 = Assert.Single(releaseGroups, g => g.AccountIds.SequenceEqual(["acct-2"]));
                Assert.False(releasesAcct2.HasLearnedDecision);
            });
        });
    }

    // END-08
    [Fact]
    public async Task ListId_old_remembered_action_is_not_inherited_and_explicit_approval_remains_required()
    {
        const string rawWeeklyAcct1 = "\"Work Weekly\" <Weekly.Example.ORG>";
        const string rawWeeklyAcct2 = "\"Personal Weekly\" <weekly.example.org>";
        const string rawSoloAcct1 = "\"Solo Digest\" <Solo.Example.ORG>";

        await CleaningListIdFixture.RunAsync(
            async services =>
            {
                await CleaningListIdFixture.SeedAccountsAsync(services, includeStandardFolders: true, "acct-1", "acct-2");
                await CleaningListIdFixture.SeedListMessageAsync(
                    services, "msg-weekly-1", "acct-1", "acct-1-inbox",
                    "weekly@example.org", "Weekly 1", $"List-ID: {rawWeeklyAcct1}\r\n");
                await CleaningListIdFixture.SeedListMessageAsync(
                    services, "msg-weekly-2", "acct-2", "acct-2-inbox",
                    "weekly@example.org", "Weekly 2", $"List-ID: {rawWeeklyAcct2}\r\n");
                await CleaningListIdFixture.SeedListMessageAsync(
                    services, "msg-solo-1", "acct-1", "acct-1-inbox",
                    "solo@example.org", "Solo 1", $"List-ID: {rawSoloAcct1}\r\n");

                var preferences = services.GetRequiredService<CleaningPreferenceService>();
                await preferences.SaveAsync(
                    "acct-1",
                    LegacyListGroupId(rawWeeklyAcct1),
                    "List: Weekly.Example.ORG",
                    CleaningGroupPreferenceKind.AlwaysApplyAction,
                    "archive",
                    "Archive",
                    "Old remembered Archive on legacy Weekly list ID",
                    CancellationToken.None);
                await preferences.SaveAsync(
                    "acct-1",
                    LegacyListGroupId(rawSoloAcct1),
                    "List: Solo.Example.ORG",
                    CleaningGroupPreferenceKind.AlwaysApplyAction,
                    "trash",
                    "Move to Trash",
                    "Old remembered Trash on legacy Solo list ID",
                    CancellationToken.None);
            },
            async fixture =>
            {
                var store = fixture.Store;
                var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
                var viewModel = fixture.ViewModel;

                await fixture.OnActorAsync(async () =>
                {
                    viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                    await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                    var weekly = Assert.Single(
                        viewModel.CleaningGroups,
                        g => g.IsMailingListGroup && g.Title == "List: weekly.example.org");
                    Assert.Equal(NormalizedListGroupId("weekly.example.org"), weekly.Id);
                    Assert.Equal(2, weekly.AccountCount);
                    Assert.False(weekly.HasLearnedDecision);
                    Assert.Equal(string.Empty, weekly.LearnedDecisionLabel);
                    Assert.Equal(weekly.Id, weekly.PreferenceGroupId);
                    Assert.Equal(weekly.Id, weekly.PreferenceRemovalGroupId);

                    var solo = Assert.Single(
                        viewModel.CleaningGroups,
                        g => g.IsMailingListGroup && g.Title == "List: solo.example.org");
                    Assert.Equal(NormalizedListGroupId("solo.example.org"), solo.Id);
                    Assert.False(solo.HasLearnedDecision);
                    Assert.Equal(string.Empty, solo.LearnedDecisionLabel);
                    Assert.Equal(string.Empty, solo.LearnedDecisionDetail);
                    Assert.Equal(solo.Id, solo.PreferenceRemovalGroupId);

                    // Selecting the group/action or even remembering a fresh canonical action
                    // never moves messages without explicit user confirmation.
                    viewModel.SelectedCleaningGroup = solo;
                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        action => action.ActionKey == "trash");
                    await viewModel.RememberCleaningActionCommand.ExecuteAsync(null);

                    var rememberedSolo = Assert.Single(
                        viewModel.CleaningGroups,
                        g => g.IsMailingListGroup && g.Title == "List: solo.example.org");
                    Assert.True(rememberedSolo.HasLearnedDecision);
                    Assert.Contains("Mail actions still need approval", rememberedSolo.LearnedDecisionDetail, StringComparison.Ordinal);
                    Assert.Equal("acct-1-inbox", (await store.ReadMessageAsync("msg-solo-1", CancellationToken.None))!.Summary.FolderId);
                    Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));

                    viewModel.SelectedCleaningGroup = rememberedSolo;
                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        action => action.ActionKey == "trash");
                    await viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);

                    Assert.True(viewModel.IsCleaningActionConfirmationOpen);
                    Assert.Equal("acct-1-inbox", (await store.ReadMessageAsync("msg-solo-1", CancellationToken.None))!.Summary.FolderId);
                    Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));

                    await viewModel.ConfirmCleaningGroupActionCommand.ExecuteAsync(null);

                    Assert.False(viewModel.IsCleaningActionConfirmationOpen);
                    Assert.Equal("acct-1-trash", (await store.ReadMessageAsync("msg-solo-1", CancellationToken.None))!.Summary.FolderId);
                    var queued = Assert.Single(await store.ListQueuedOperationsAsync(10, CancellationToken.None));
                    Assert.Equal("msg-solo-1", queued.MessageId);
                    Assert.Equal(MessageOperationKind.Delete, queued.Kind);
                });

                var loadedPrefs = await preferences.LoadAsync(CancellationToken.None);
                Assert.Contains(loadedPrefs.Preferences, p =>
                    p.AccountId == "acct-1" &&
                    p.GroupId == LegacyListGroupId(rawWeeklyAcct1) &&
                    p.Kind == CleaningGroupPreferenceKind.AlwaysApplyAction);
                Assert.Contains(loadedPrefs.Preferences, p =>
                    p.AccountId == "acct-1" &&
                    p.GroupId == LegacyListGroupId(rawSoloAcct1) &&
                    p.Kind == CleaningGroupPreferenceKind.AlwaysApplyAction);
            });
    }

    // END-09
    [Fact]
    public async Task ListId_protective_observed_alias_beats_fresh_remembered_action_until_exact_protective_choice_is_cleared()
    {
        const string rawKeepAcct1 = "\"Keep Winner\" <KeepWin.Example.ORG>";
        const string rawHideAcct1 = "\"Hide Winner\" <HideWin.Example.ORG>";
        const string rawHideAcct2 = "\"Hide Other\" <hidewin.example.org>";

        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");
            await fixture.SeedListMessageAsync(
                "msg-keepwin-1", "acct-1", "acct-1-inbox",
                "keep@example.org", "Keep win", $"List-ID: {rawKeepAcct1}\r\n");
            await fixture.SeedListMessageAsync(
                "msg-hidewin-1", "acct-1", "acct-1-inbox",
                "hide@example.org", "Hide win 1", $"List-ID: {rawHideAcct1}\r\n");
            await fixture.SeedListMessageAsync(
                "msg-hidewin-2", "acct-2", "acct-2-inbox",
                "hide@example.org", "Hide win 2", $"List-ID: {rawHideAcct2}\r\n");

            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
            var keepLegacyId = LegacyListGroupId(rawKeepAcct1);
            var keepCanonicalId = NormalizedListGroupId("keepwin.example.org");
            var hideLegacyId = LegacyListGroupId(rawHideAcct1);
            var hideCanonicalId = NormalizedListGroupId("hidewin.example.org");

            await preferences.SaveAsync(
                "acct-1", keepLegacyId, "List: KeepWin.Example.ORG",
                CleaningGroupPreferenceKind.Keep, null, null,
                "Legacy Keep on KeepWin", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", keepCanonicalId, "List: keepwin.example.org",
                CleaningGroupPreferenceKind.AlwaysApplyAction, "archive", "Archive",
                "Fresh remembered Archive on KeepWin", CancellationToken.None);

            await preferences.SaveAsync(
                "acct-1", hideLegacyId, "List: HideWin.Example.ORG",
                CleaningGroupPreferenceKind.NeverSuggest, null, null,
                "Legacy NeverSuggest on HideWin", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", hideCanonicalId, "List: hidewin.example.org",
                CleaningGroupPreferenceKind.AlwaysApplyAction, "trash", "Move to Trash",
                "Fresh remembered Trash on HideWin", CancellationToken.None);

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                // KeepWin projects legacy Keep instead of fresh AlwaysApplyAction until legacy Keep is forgotten.
                var keepGroup = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: keepwin.example.org");
                Assert.True(keepGroup.HasLearnedDecision);
                Assert.Contains("keep", keepGroup.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Archive", keepGroup.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(keepLegacyId, keepGroup.PreferenceRemovalGroupId);

                // HideWin hides acct-1 (NeverSuggest wins over fresh AlwaysApplyAction) while acct-2 stays visible.
                var hideFacetAcct2 = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: hidewin.example.org");
                Assert.Equal(["acct-2"], hideFacetAcct2.AccountIds);
                Assert.False(hideFacetAcct2.HasLearnedDecision);

                // Forget ONLY the exact protective Keep choice -> fresh canonical AlwaysApplyAction surfaces.
                viewModel.SelectedCleaningGroup = keepGroup;
                viewModel.SelectedCleaningPreferenceAccount = Assert.Single(
                    viewModel.CleaningPreferenceAccountOptions,
                    option => option.AccountId == "acct-1");
                await viewModel.ForgetSelectedCleaningPreferenceCommand.ExecuteAsync(null);

                var keepNowRemembered = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: keepwin.example.org");
                Assert.True(keepNowRemembered.HasLearnedDecision);
                Assert.Contains("Archive", keepNowRemembered.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(keepCanonicalId, keepNowRemembered.PreferenceRemovalGroupId);

                // Forget ONLY the exact protective NeverSuggest choice from saved choices -> acct-1 reappears with Trash.
                var savedHideProtective = Assert.Single(
                    viewModel.CleaningSavedChoices,
                    choice => choice.AccountId == "acct-1" && choice.GroupId == hideLegacyId);
                await viewModel.ForgetCleaningSavedChoiceCommand.ExecuteAsync(savedHideProtective);

                var hideFacets = viewModel.CleaningGroups
                    .Where(g => g.IsMailingListGroup && g.Title == "List: hidewin.example.org")
                    .ToArray();
                Assert.Equal(2, hideFacets.Length);
                var hideAcct1 = Assert.Single(hideFacets, g => g.AccountIds.SequenceEqual(["acct-1"]));
                Assert.True(hideAcct1.HasLearnedDecision);
                Assert.Contains("Move to Trash", hideAcct1.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(hideCanonicalId, hideAcct1.PreferenceRemovalGroupId);
            });
        });
    }

    // END-10
    [Fact]
    public async Task ListId_unknown_unobserved_old_ids_remain_preserved_without_inferred_rebinding()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");
            await fixture.SeedListMessageAsync(
                "msg-active", "acct-1", "acct-1-inbox",
                "active@example.org", "Active list", "List-ID: <active.example.org>\r\n");

            var unobservedKeepId = LegacyListGroupId("\"Old Keep\" <unobserved-keep.example.org>");
            var unobservedHideId = LegacyListGroupId("\"Old Hide\" <unobserved-hide.example.org>");
            const string unobservedSenderId = "sender:legacy-unobserved-sender";

            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
            await preferences.SaveAsync(
                "acct-1", unobservedKeepId, "Unobserved Keep",
                CleaningGroupPreferenceKind.Keep, null, null,
                "Keep unobserved legacy list", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", unobservedHideId, "Unobserved Hide",
                CleaningGroupPreferenceKind.NeverSuggest, null, null,
                "Hide unobserved legacy list", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-2", unobservedSenderId, "Unobserved Sender",
                CleaningGroupPreferenceKind.AlwaysApplyAction, "archive", "Archive",
                "Remembered unobserved sender", CancellationToken.None);

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var active = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: active.example.org");
                Assert.False(active.HasLearnedDecision);
                Assert.Equal(string.Empty, active.LearnedDecisionLabel);

                // Saving and forgetting on the active group never alters or rebinds unknown old IDs.
                viewModel.SelectedCleaningGroup = active;
                await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);
                await viewModel.ForgetSelectedCleaningPreferenceCommand.ExecuteAsync(null);
            });

            var document = await preferences.LoadAsync(CancellationToken.None);
            Assert.Equal(3, document.Preferences.Count);
            Assert.Contains(document.Preferences, p =>
                p.AccountId == "acct-1" &&
                p.GroupId == unobservedKeepId &&
                p.GroupTitle == "Unobserved Keep" &&
                p.Kind == CleaningGroupPreferenceKind.Keep &&
                p.Note == "Keep unobserved legacy list");
            Assert.Contains(document.Preferences, p =>
                p.AccountId == "acct-1" &&
                p.GroupId == unobservedHideId &&
                p.GroupTitle == "Unobserved Hide" &&
                p.Kind == CleaningGroupPreferenceKind.NeverSuggest &&
                p.Note == "Hide unobserved legacy list");
            Assert.Contains(document.Preferences, p =>
                p.AccountId == "acct-2" &&
                p.GroupId == unobservedSenderId &&
                p.GroupTitle == "Unobserved Sender" &&
                p.Kind == CleaningGroupPreferenceKind.AlwaysApplyAction &&
                p.ActionKey == "archive" &&
                p.ActionLabel == "Archive" &&
                p.Note == "Remembered unobserved sender");

            var preferencePath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "cleaning-preferences.json");
            await AssertEncryptedPrivateFileWithoutPlaintextAsync(
                preferencePath,
                unobservedKeepId,
                unobservedHideId,
                unobservedSenderId,
                "Keep unobserved legacy list",
                "Remembered unobserved sender");
        });
    }

    // END-11
    [Fact]
    public async Task ListId_forget_targets_matched_saved_id_while_fresh_save_targets_canonical_group_id()
    {
        const string rawMonthly = "\"Monthly Digest\" <Monthly.Example.ORG>";

        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");
            await fixture.SeedListMessageAsync(
                "msg-monthly", "acct-1", "acct-1-inbox",
                "monthly@example.org", "Monthly issue", $"List-ID: {rawMonthly}\r\n");

            var legacyId = LegacyListGroupId(rawMonthly);
            var canonicalId = NormalizedListGroupId("monthly.example.org");
            var sentinelId = LegacyListGroupId("\"Other Unrelated\" <other.example.org>");

            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
            await preferences.SaveAsync(
                "acct-1", legacyId, "List: Monthly.Example.ORG",
                CleaningGroupPreferenceKind.Keep, null, null,
                "Legacy matched choice", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", sentinelId, "Unrelated Sentinel",
                CleaningGroupPreferenceKind.Keep, null, null,
                "Sentinel choice", CancellationToken.None);

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var monthly = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: monthly.example.org");
                Assert.Equal(canonicalId, monthly.Id);
                Assert.Equal(canonicalId, monthly.PreferenceGroupId);
                Assert.Equal(legacyId, monthly.PreferenceRemovalGroupId);
                Assert.NotEqual(monthly.PreferenceGroupId, monthly.PreferenceRemovalGroupId);

                viewModel.SelectedCleaningGroup = monthly;
                await viewModel.ForgetSelectedCleaningPreferenceCommand.ExecuteAsync(null);

                var afterForget = await preferences.LoadAsync(CancellationToken.None);
                Assert.DoesNotContain(afterForget.Preferences, p => p.GroupId == legacyId);
                Assert.Contains(afterForget.Preferences, p => p.GroupId == sentinelId);

                var unkept = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: monthly.example.org");
                Assert.False(unkept.HasLearnedDecision);
                Assert.Equal(canonicalId, unkept.PreferenceRemovalGroupId);

                viewModel.SelectedCleaningGroup = unkept;
                await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);

                var afterFreshSave = await preferences.LoadAsync(CancellationToken.None);
                Assert.DoesNotContain(afterFreshSave.Preferences, p => p.GroupId == legacyId);
                var savedCanonical = Assert.Single(afterFreshSave.Preferences, p => p.GroupId == canonicalId);
                Assert.Equal("acct-1", savedCanonical.AccountId);
                Assert.Equal(CleaningGroupPreferenceKind.Keep, savedCanonical.Kind);

                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);
                var refreshed = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: monthly.example.org");
                Assert.Equal(canonicalId, refreshed.PreferenceRemovalGroupId);
            });
        });
    }

    // END-12
    [Fact]
    public async Task ListId_multiple_protective_choices_forget_removes_only_displayed_choice_and_projects_remaining_truthfully()
    {
        const string rawNewsA = "\"Edition Alpha\" <News.Example.ORG>";
        const string rawNewsB = "\"Edition Beta\" <news.example.org>";
        const string rawAlertsA = "\"Alert Alpha\" <Alerts.Example.ORG>";
        const string rawAlertsB = "\"Alert Beta\" <alerts.example.org>";

        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");
            await fixture.SeedListMessageAsync(
                "msg-news-a", "acct-1", "acct-1-inbox",
                "news@example.org", "News A", $"List-ID: {rawNewsA}\r\n");
            await fixture.SeedListMessageAsync(
                "msg-news-b", "acct-1", "acct-1-inbox",
                "news@example.org", "News B", $"List-ID: {rawNewsB}\r\n");
            await fixture.SeedListMessageAsync(
                "msg-alerts-a", "acct-1", "acct-1-inbox",
                "alerts@example.org", "Alerts A", $"List-ID: {rawAlertsA}\r\n");
            await fixture.SeedListMessageAsync(
                "msg-alerts-b", "acct-1", "acct-1-inbox",
                "alerts@example.org", "Alerts B", $"List-ID: {rawAlertsB}\r\n");

            var canonicalNews = NormalizedListGroupId("news.example.org");
            var legacyNewsA = LegacyListGroupId(rawNewsA);
            var legacyNewsB = LegacyListGroupId(rawNewsB);
            string[] orderedNewsLegacy = string.CompareOrdinal(legacyNewsA, legacyNewsB) <= 0
                ? [legacyNewsA, legacyNewsB]
                : [legacyNewsB, legacyNewsA];

            var legacyAlertsA = LegacyListGroupId(rawAlertsA);
            var legacyAlertsB = LegacyListGroupId(rawAlertsB);

            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
            await preferences.SaveAsync(
                "acct-1", canonicalNews, "List: news.example.org",
                CleaningGroupPreferenceKind.Keep, null, null, "Canonical Keep", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", legacyNewsA, "List: News A",
                CleaningGroupPreferenceKind.Keep, null, null, "Legacy Keep A", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", legacyNewsB, "List: News B",
                CleaningGroupPreferenceKind.Keep, null, null, "Legacy Keep B", CancellationToken.None);

            await preferences.SaveAsync(
                "acct-1", legacyAlertsA, "List: Alerts A",
                CleaningGroupPreferenceKind.NeverSuggest, null, null, "Legacy NeverSuggest A", CancellationToken.None);
            await preferences.SaveAsync(
                "acct-1", legacyAlertsB, "List: Alerts B",
                CleaningGroupPreferenceKind.Keep, null, null, "Legacy Keep B", CancellationToken.None);

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                // Alerts is hidden (NeverSuggest wins) while both saved choices are listed.
                Assert.DoesNotContain(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: alerts.example.org");

                // News displays canonical Keep first; forgetting removes ONLY canonicalNews.
                var news1 = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: news.example.org");
                Assert.Equal(canonicalNews, news1.PreferenceRemovalGroupId);
                viewModel.SelectedCleaningGroup = news1;
                await viewModel.ForgetSelectedCleaningPreferenceCommand.ExecuteAsync(null);

                var doc1 = await preferences.LoadAsync(CancellationToken.None);
                Assert.DoesNotContain(doc1.Preferences, p => p.GroupId == canonicalNews);
                Assert.Contains(doc1.Preferences, p => p.GroupId == orderedNewsLegacy[0]);
                Assert.Contains(doc1.Preferences, p => p.GroupId == orderedNewsLegacy[1]);

                // Remaining first legacy Keep is now truthfully projected.
                var news2 = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: news.example.org");
                Assert.True(news2.HasLearnedDecision);
                Assert.Contains("keep", news2.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(orderedNewsLegacy[0], news2.PreferenceRemovalGroupId);
                viewModel.SelectedCleaningGroup = news2;
                await viewModel.ForgetSelectedCleaningPreferenceCommand.ExecuteAsync(null);

                var doc2 = await preferences.LoadAsync(CancellationToken.None);
                Assert.DoesNotContain(doc2.Preferences, p => p.GroupId == orderedNewsLegacy[0]);
                Assert.Contains(doc2.Preferences, p => p.GroupId == orderedNewsLegacy[1]);

                // Remaining second legacy Keep stays projected truthfully until explicitly forgotten.
                var news3 = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: news.example.org");
                Assert.True(news3.HasLearnedDecision);
                Assert.Contains("keep", news3.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(orderedNewsLegacy[1], news3.PreferenceRemovalGroupId);
                viewModel.SelectedCleaningGroup = news3;
                await viewModel.ForgetSelectedCleaningPreferenceCommand.ExecuteAsync(null);

                var news4 = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: news.example.org");
                Assert.False(news4.HasLearnedDecision);

                // Forgetting NeverSuggest removes ONLY legacyAlertsA; Alerts reappears projecting legacyAlertsB Keep.
                var savedHideAlert = Assert.Single(
                    viewModel.CleaningSavedChoices,
                    choice => choice.AccountId == "acct-1" && choice.GroupId == legacyAlertsA);
                await viewModel.ForgetCleaningSavedChoiceCommand.ExecuteAsync(savedHideAlert);

                var doc3 = await preferences.LoadAsync(CancellationToken.None);
                Assert.DoesNotContain(doc3.Preferences, p => p.GroupId == legacyAlertsA);
                Assert.Contains(doc3.Preferences, p => p.GroupId == legacyAlertsB);

                var alertsRestored = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: alerts.example.org");
                Assert.True(alertsRestored.HasLearnedDecision);
                Assert.Contains("keep", alertsRestored.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(legacyAlertsB, alertsRestored.PreferenceRemovalGroupId);
            });
        });
    }

    // END-13
    [Fact]
    public async Task ListId_fresh_canonical_choices_preserve_ordinary_same_account_save_and_remove_behavior()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");
            await fixture.SeedListMessageAsync(
                "msg-club-1", "acct-1", "acct-1-inbox",
                "club@example.org", "Club note 1", "List-ID: <club.example.org>\r\n");
            await fixture.SeedListMessageAsync(
                "msg-club-2", "acct-2", "acct-2-inbox",
                "club@example.org", "Club note 2", "List-ID: <club.example.org>\r\n");

            var canonicalClubId = NormalizedListGroupId("club.example.org");
            var preferences = fixture.Services.GetRequiredService<CleaningPreferenceService>();
            var viewModel = fixture.ViewModel;

            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                var club = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org");
                Assert.Equal(canonicalClubId, club.Id);
                Assert.Equal(2, club.AccountCount);

                // 1. Canonical Keep on acct-1 splits facets and leaves acct-2 unchanged.
                viewModel.SelectedCleaningGroup = club;
                viewModel.SelectedCleaningPreferenceAccount = Assert.Single(
                    viewModel.CleaningPreferenceAccountOptions,
                    o => o.AccountId == "acct-1");
                await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);

                var docAfterKeep = await preferences.LoadAsync(CancellationToken.None);
                var prefKeep = Assert.Single(docAfterKeep.Preferences);
                Assert.Equal("acct-1", prefKeep.AccountId);
                Assert.Equal(canonicalClubId, prefKeep.GroupId);
                Assert.Equal(CleaningGroupPreferenceKind.Keep, prefKeep.Kind);

                // 2. Canonical AlwaysApplyAction replaces Keep for acct-1.
                var acct1Facet = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org" && g.AccountIds.SequenceEqual(["acct-1"]));
                viewModel.SelectedCleaningGroup = acct1Facet;
                viewModel.SelectedCleaningAction = Assert.Single(
                    viewModel.CleaningActionOptions,
                    a => a.ActionKey == "archive");
                await viewModel.RememberCleaningActionCommand.ExecuteAsync(null);

                var docAfterRemember = await preferences.LoadAsync(CancellationToken.None);
                var prefRemember = Assert.Single(docAfterRemember.Preferences);
                Assert.Equal(CleaningGroupPreferenceKind.AlwaysApplyAction, prefRemember.Kind);
                Assert.Equal("archive", prefRemember.ActionKey);
                var updatedFacet = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org" && g.AccountIds.SequenceEqual(["acct-1"]));
                Assert.Contains("Archive", updatedFacet.LearnedDecisionLabel, StringComparison.OrdinalIgnoreCase);

                // 3. Canonical NeverSuggest hides only acct-1 while acct-2 stays visible.
                viewModel.SelectedCleaningGroup = updatedFacet;
                await viewModel.NeverSuggestCleaningGroupCommand.ExecuteAsync(null);

                var onlyAcct2Visible = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org");
                Assert.Equal(["acct-2"], onlyAcct2Visible.AccountIds);
                Assert.False(onlyAcct2Visible.HasLearnedDecision);

                // 4. Forget saved choice removes acct-1 canonical entry and merges group back.
                var savedAcct1 = Assert.Single(
                    viewModel.CleaningSavedChoices,
                    c => c.AccountId == "acct-1" && c.GroupId == canonicalClubId);
                await viewModel.ForgetCleaningSavedChoiceCommand.ExecuteAsync(savedAcct1);

                var merged = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org");
                Assert.Equal(2, merged.AccountCount);
                Assert.False(merged.HasLearnedDecision);

                // 5. ClearSelectedCleaningAccountPreferences removes ONLY the targeted account.
                viewModel.SelectedCleaningGroup = merged;
                viewModel.SelectedCleaningPreferenceAccount = Assert.Single(
                    viewModel.CleaningPreferenceAccountOptions,
                    o => o.AccountId == "acct-1");
                await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);

                var acct2Facet = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org" && g.AccountIds.SequenceEqual(["acct-2"]));
                viewModel.SelectedCleaningGroup = acct2Facet;
                await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);

                var acct1FacetAgain = Assert.Single(
                    viewModel.CleaningGroups,
                    g => g.IsMailingListGroup && g.Title == "List: club.example.org" && g.AccountIds.SequenceEqual(["acct-1"]));
                viewModel.SelectedCleaningGroup = acct1FacetAgain;
                await viewModel.ClearSelectedCleaningAccountPreferencesCommand.ExecuteAsync(null);

                var docAfterAcct1Clear = await preferences.LoadAsync(CancellationToken.None);
                var remainingAcct2 = Assert.Single(docAfterAcct1Clear.Preferences);
                Assert.Equal("acct-2", remainingAcct2.AccountId);
                Assert.Equal(canonicalClubId, remainingAcct2.GroupId);
            });
        });
    }

    // END-14
    [Fact]
    public async Task Mime_header_parser_handles_crlf_cr_lf_continuations_duplicates_and_malformed_lines_in_prefix()
    {
        const string crlfMime =
            "From: a@example.org\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: \"CRLF List\" <crlf.example.org>\r\n" +
            "List-Unsubscribe: <https://crlf.example.org/unsub>\r\n" +
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
            "\r\n" +
            "CRLF body";

        const string lfMime =
            "From: b@example.org\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\n" +
            "List-ID: \"LF List\" <lf.example.org>\n" +
            "List-Unsubscribe: <mailto:unsub@lf.example.org>\n" +
            "Auto-Submitted: auto-generated\n" +
            "\n" +
            "LF body";

        const string crOnlyMime =
            "From: c@example.org\r" +
            "List-ID: \"CR List\"\r" +
            "\t<cr.\r" +
            " example.org>\r" +
            "Precedence: bulk\r" +
            "\r" +
            "CR body";

        const string foldedAndMalformedMime =
            "malformed line without colon\r\n" +
            ":missing-field-name\n" +
            "List-ID: Folded\r\n" +
            " <folded.\n" +
            "\texample.org>\r" +
            "AnotherBrokenLine\r\n" +
            "List-Unsubscribe: <https://folded.example.org/u\r\n" +
            "\t1>\r\n" +
            "Auto-Submitted: auto-replied\r\n" +
            "\r\n" +
            "Body";

        const string duplicateMime =
            "From: d@example.org\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: <one.example.org>\r\n" +
            "List-ID: <two.example.org>\r\n" +
            "List-Unsubscribe: <https://one.example.org/u>\r\n" +
            "List-Unsubscribe: <https://two.example.org/u>\r\n" +
            "\r\n" +
            "Duplicate body";

        var crlfParsed = CleaningMimeHeaderFields.ParseAdvisory(crlfMime);
        Assert.Equal(1, crlfParsed.ListIdFieldCount);
        Assert.Equal("\"CRLF List\" <crlf.example.org>", crlfParsed.ListId);
        Assert.Equal("<https://crlf.example.org/unsub>", crlfParsed.ListUnsubscribe);
        Assert.Equal("List-Unsubscribe=One-Click", crlfParsed.ListUnsubscribePost);

        var lfParsed = CleaningMimeHeaderFields.ParseAdvisory(lfMime);
        Assert.Equal(1, lfParsed.ListIdFieldCount);
        Assert.Equal("\"LF List\" <lf.example.org>", lfParsed.ListId);
        Assert.Equal("<mailto:unsub@lf.example.org>", lfParsed.ListUnsubscribe);
        Assert.Equal("auto-generated", lfParsed.AutoSubmitted);

        var crParsed = CleaningMimeHeaderFields.ParseAdvisory(crOnlyMime);
        Assert.Equal(1, crParsed.ListIdFieldCount);
        Assert.Equal("\"CR List\" <cr. example.org>", crParsed.ListId);
        Assert.Equal("bulk", crParsed.Precedence);

        var foldedMalformedParsed = CleaningMimeHeaderFields.ParseAdvisory(foldedAndMalformedMime);
        Assert.Equal(1, foldedMalformedParsed.ListIdFieldCount);
        Assert.Equal("Folded <folded. example.org>", foldedMalformedParsed.ListId);
        Assert.Equal("<https://folded.example.org/u 1>", foldedMalformedParsed.ListUnsubscribe);
        Assert.Equal("auto-replied", foldedMalformedParsed.AutoSubmitted);

        var dupParsed = CleaningMimeHeaderFields.ParseAdvisory(duplicateMime);
        Assert.Equal(2, dupParsed.ListIdFieldCount);
        Assert.Equal("<one.example.org>, <two.example.org>", dupParsed.ListId);
        Assert.Equal("<https://one.example.org/u>, <https://two.example.org/u>", dupParsed.ListUnsubscribe);

        // Complete protection mode admits CRLF and LF single-field messages,
        // while refusing duplicate List-ID fields and malformed lines.
        using (var crlfDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(crlfMime), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.NotNull(crlfDoc.Projection.CleaningProtectionHeaders);
            Assert.Equal("\"CRLF List\" <crlf.example.org>", crlfDoc.Projection.CleaningProtectionHeaders!.ListId);
        }

        using (var lfDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(lfMime), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.NotNull(lfDoc.Projection.CleaningProtectionHeaders);
            Assert.Equal("\"LF List\" <lf.example.org>", lfDoc.Projection.CleaningProtectionHeaders!.ListId);
        }

        using (var dupDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(duplicateMime), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.Null(dupDoc.Projection.CleaningProtectionHeaders);
        }

        using (var malformedDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes("From: e@example.org\r\nDate: Mon, 14 Dec 2026 12:00:00 +0000\r\n" + foldedAndMalformedMime),
            MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.Null(malformedDoc.Projection.CleaningProtectionHeaders);
        }

        // End-to-end CleaningAssistantService retains all supported-prefix results.
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-crlf", "acct-1", "acct-1-inbox", "a@example.org", "CRLF", crlfMime);
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-lf", "acct-1", "acct-1-inbox", "b@example.org", "LF", lfMime);
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-cr", "acct-1", "acct-1-inbox", "c@example.org", "CR", crOnlyMime);
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-malformed", "acct-1", "acct-1-inbox", "d@example.org", "Folded malformed", foldedAndMalformedMime);
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-dup", "acct-1", "acct-1-inbox", "e@example.org", "Dup", duplicateMime);

            var scanner = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var result = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);
            var listGroups = result.Groups.Where(g => g.Kind == CleaningGroupKind.MailingList).ToArray();

            Assert.Equal(5, listGroups.Length);
            Assert.Contains(listGroups, g => g.Id == NormalizedListGroupId("crlf.example.org") && g.UnsubscribeOptions.Any(o => o.Kind == "One-click"));
            Assert.Contains(listGroups, g => g.Id == NormalizedListGroupId("lf.example.org") && g.UnsubscribeOptions.Any(o => o.Kind == "Mailto"));
            Assert.Contains(listGroups, g => g.Id == NormalizedListGroupId("cr.example.org"));
            Assert.Contains(listGroups, g => g.Id == NormalizedListGroupId("folded.example.org"));
            Assert.Contains(listGroups, g => g.Id.StartsWith("list:", StringComparison.Ordinal) && g.MessageIds.Contains("msg-dup"));
        });
    }

    // END-15
    [Fact]
    public async Task Body_list_headers_are_never_parsed_while_read_raw_mime_materializes_complete_string()
    {
        const string bodyOnlySpoofMime =
            "From: person@example.org\r\n" +
            "To: acct-1@example.com\r\n" +
            "Subject: Forwarded message\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "\r\n" +
            "List-ID: <spoofed-body.example.org>\r\n" +
            "List-Unsubscribe: <https://evil.example.org/spoof>\r\n" +
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
            "Auto-Submitted: auto-generated\r\n" +
            "Precedence: bulk\r\n";

        const string tailMarker = "END_OF_COMPLETE_RAW_MIME_BODY_MARKER_80K";
        var largeBody = new string('B', 75_000) +
            "\r\nList-ID: <spoofed-large-body.example.org>\r\n" +
            "List-Unsubscribe: <https://evil.example.org/large>\r\n" +
            tailMarker;
        var realHeaderLargeBodyMime =
            "From: real@example.org\r\n" +
            "To: acct-1@example.com\r\n" +
            "Subject: Real list with large body\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: <real-header.example.org>\r\n" +
            "\r\n" +
            largeBody;

        // Direct parser assertions across CRLF, LF, and CR blank separators.
        foreach (var sep in new[] { "\r\n\r\n", "\n\n", "\r\r" })
        {
            var spoofWithSep =
                "From: person@example.org" + sep[..(sep.Length / 2)] +
                "Subject: Forward" + sep +
                "List-ID: <spoof.example.org>\r\nList-Unsubscribe: <https://evil.example.org/unsub>\r\n";
            var parsed = CleaningMimeHeaderFields.ParseAdvisory(spoofWithSep);
            Assert.Equal(string.Empty, parsed.ListId);
            Assert.Equal(string.Empty, parsed.ListUnsubscribe);
            Assert.Equal(string.Empty, parsed.ListUnsubscribePost);
            Assert.Equal(string.Empty, parsed.AutoSubmitted);
            Assert.Equal(string.Empty, parsed.Precedence);
            Assert.Equal(0, parsed.ListIdFieldCount);
        }

        // Large >75K body never interferes with valid small header block.
        var parsedLarge = CleaningMimeHeaderFields.ParseAdvisory(realHeaderLargeBodyMime);
        Assert.Equal("<real-header.example.org>", parsedLarge.ListId);
        Assert.Equal(1, parsedLarge.ListIdFieldCount);
        Assert.Equal(string.Empty, parsedLarge.ListUnsubscribe);

        using (var spoofDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(bodyOnlySpoofMime), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.Null(spoofDoc.Projection.CleaningProtectionHeaders);
        }

        using (var largeDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(realHeaderLargeBodyMime), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.NotNull(largeDoc.Projection.CleaningProtectionHeaders);
            Assert.Equal("<real-header.example.org>", largeDoc.Projection.CleaningProtectionHeaders!.ListId);
            Assert.Equal(string.Empty, largeDoc.Projection.CleaningProtectionHeaders.ListUnsubscribe);
        }

        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-spoof", "acct-1", "acct-1-inbox",
                "person@example.org", "Forwarded note", bodyOnlySpoofMime);
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-large", "acct-1", "acct-1-inbox",
                "real@example.org", "Large body note", realHeaderLargeBodyMime);

            var materialized = await fixture.Store.ReadRawMimeAsync("msg-large", CancellationToken.None);
            Assert.NotNull(materialized);
            Assert.True(materialized!.Length > 65_536);
            Assert.Equal(realHeaderLargeBodyMime, materialized);
            Assert.EndsWith(tailMarker, materialized, StringComparison.Ordinal);

            var scanner = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var result = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);
            var listGroup = Assert.Single(result.Groups, g => g.Kind == CleaningGroupKind.MailingList);
            Assert.Equal(NormalizedListGroupId("real-header.example.org"), listGroup.Id);
            Assert.Equal(["msg-large"], listGroup.MessageIds);
            Assert.Empty(listGroup.UnsubscribeOptions);
        });
    }

    // END-16
    [Fact]
    public async Task Header_prefix_65536_boundary_refuses_incomplete_and_oversized_while_blank_separator_excludes_body()
    {
        const int maxHeaderChars = OriginalMailingListCleaningLimits.MaximumCompleteHeaderBytes;
        Assert.Equal(65_536, maxHeaderChars);

        // 1. Exact CR at index 65535 + LF at index 65536 followed by EOF (65,537 chars total) -> refused.
        const string cr65535HeaderPrefix =
            "From: a@example.org\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: <cr65535.example.org>\r\n" +
            "X-Pad: ";
        var cr65535Raw = cr65535HeaderPrefix + new string('p', 65_535 - cr65535HeaderPrefix.Length) + "\r\n";
        Assert.Equal(65_537, cr65535Raw.Length);
        Assert.Equal('\r', cr65535Raw[65_535]);
        Assert.Equal('\n', cr65535Raw[65_536]);

        var cr65535Parsed = CleaningMimeHeaderFields.ParseAdvisory(cr65535Raw);
        Assert.Equal(CleaningMimeHeaderFields.Empty, cr65535Parsed);
        Assert.Equal(0, cr65535Parsed.ListIdFieldCount);

        using (var cr65535Doc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(cr65535Raw), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.Null(cr65535Doc.Projection.CleaningProtectionHeaders);
        }

        // 2. Single oversized line (>65,536 chars without newline in prefix) -> refused.
        var noNewlineOver64K =
            "From: a@example.org\r\nDate: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: <oversized-line.example.org>\r\nX-Long: " + new string('q', 65_600) + "\r\n\r\nBody";
        Assert.Equal(CleaningMimeHeaderFields.Empty, CleaningMimeHeaderFields.ParseAdvisory(noNewlineOver64K));

        // 3. Exact 65,536 header characters ending with CRLF + EOF (no blank line):
        // advisory accepts 65,536-char header prefix; complete mode requires blank separator inside 65,536 bytes;
        // appending a blank separator AFTER index 65535 (at 65536..65537) is refused by both!
        const string exactHeaderPrefix =
            "From: a@example.org\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: <exact65536.example.org>\r\n" +
            "X-Pad: ";
        var exact65536HeaderOnly = exactHeaderPrefix + new string('r', 65_534 - exactHeaderPrefix.Length) + "\r\n";
        Assert.Equal(65_536, exact65536HeaderOnly.Length);
        var exactHeaderOnlyParsed = CleaningMimeHeaderFields.ParseAdvisory(exact65536HeaderOnly);
        Assert.Equal("<exact65536.example.org>", exactHeaderOnlyParsed.ListId);
        Assert.Equal(1, exactHeaderOnlyParsed.ListIdFieldCount);

        using (var incompleteDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(exact65536HeaderOnly), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.Null(incompleteDoc.Projection.CleaningProtectionHeaders);
        }

        var separatorPast65536 = exact65536HeaderOnly + "\r\nList-ID: <spoof.example.org>\r\n";
        Assert.Equal(CleaningMimeHeaderFields.Empty, CleaningMimeHeaderFields.ParseAdvisory(separatorPast65536));
        using (var past64KDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
            Encoding.UTF8.GetBytes(separatorPast65536), MimeImportLimits.LocalFileDefault,
            OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None))
        {
            Assert.Null(past64KDoc.Projection.CleaningProtectionHeaders);
        }

        // 4. Admitted exact 65,536-char header prefix WITH blank separator preserves body exclusion:
        //    (a) CRLF separator ending at index 65535
        //    (b) LF separator at index 65535
        //    (c) CRLF blank separator starting at index 65535 (CR at 65535, LF at 65536)
        const string admittedLead =
            "From: a@example.org\r\n" +
            "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
            "List-ID: <admitted64k.example.org>\r\n" +
            "X-Pad: ";
        var admittedCrlfSeparator =
            admittedLead + new string('s', 65_532 - admittedLead.Length) + "\r\n\r\n" +
            "List-ID: <body-spoof.example.org>\r\nBody after exact 64k CRLF separator";
        var admittedLfSeparator =
            admittedLead + new string('t', 65_534 - admittedLead.Length) + "\n\n" +
            "List-ID: <body-spoof.example.org>\nBody after exact 64k LF separator";
        var admittedSplitSeparator =
            admittedLead + new string('u', 65_534 - admittedLead.Length) + "\n\r\n" +
            "List-ID: <body-spoof.example.org>\r\nBody after blank line at 65535";

        foreach (var candidate in new[] { admittedCrlfSeparator, admittedLfSeparator, admittedSplitSeparator })
        {
            var advisory = CleaningMimeHeaderFields.ParseAdvisory(candidate);
            Assert.Equal("<admitted64k.example.org>", advisory.ListId);
            Assert.Equal(1, advisory.ListIdFieldCount);

            using var completeDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
                Encoding.UTF8.GetBytes(candidate), MimeImportLimits.LocalFileDefault,
                OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None);
            Assert.NotNull(completeDoc.Projection.CleaningProtectionHeaders);
            Assert.Equal("<admitted64k.example.org>", completeDoc.Projection.CleaningProtectionHeaders!.ListId);
        }

        // End-to-end CleaningAssistantService refuses cr65535+EOF and separatorPast65536, admits exact CRLF separator.
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-cr65535", "acct-1", "acct-1-inbox", "a@example.org", "CR65535", cr65535Raw);
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-past64k", "acct-1", "acct-1-inbox", "b@example.org", "Past64K", separatorPast65536);
            await CleaningListIdFixture.SeedRawMessageAsync(fixture.Services, "msg-admitted64k", "acct-1", "acct-1-inbox", "c@example.org", "Admitted64K", admittedCrlfSeparator);

            var scanner = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var result = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);
            var listGroup = Assert.Single(result.Groups, g => g.Kind == CleaningGroupKind.MailingList);
            Assert.Equal(NormalizedListGroupId("admitted64k.example.org"), listGroup.Id);
            Assert.Equal(["msg-admitted64k"], listGroup.MessageIds);
        });
    }

    // END-17
    [Fact]
    public async Task Cleaning_scan_preserves_paging_limits_progress_cancellation_and_raw_source_retirement()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"tapal-clean-paging-end-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(tempRoot, false, false);
            var runStore = new CleaningAssistantRunStore(platform);
            var trackingStore = new TrackingCleaningLocalMailStore(1_150);
            var service = new CleaningAssistantService(trackingStore, runStore);

            // 1. Paging, MaxMessages, MaxRawHeaderReads, and Progress.
            var progressReports = new List<CleaningAssistantScanProgress>();
            var scanResult = await service.ScanAsync(
                new CleaningAssistantScanRequest(
                    MaxMessages: 1_050,
                    PageSize: 500,
                    MaxRawHeaderReads: 520,
                    MaxGroups: 40),
                CancellationToken.None,
                new SynchronousProgress<CleaningAssistantScanProgress>(progressReports.Add));

            Assert.Equal(1_150, scanResult.TotalAvailable);
            Assert.Equal(1_050, scanResult.TotalScanned);
            Assert.Equal(520, scanResult.RawHeadersInspected);
            Assert.Equal(520, trackingStore.RawReadCount);
            Assert.Equal(
                new (int Offset, int Limit)[] { (0, 500), (500, 500), (1_000, 500) },
                trackingStore.SearchPages);
            Assert.Equal(new[] { 500, 1_000, 1_050 }, progressReports.Select(p => p.TotalScanned).ToArray());
            Assert.Equal(1, trackingStore.ReplaceCandidatesCallCount);

            var listGroup = Assert.Single(scanResult.Groups, g => g.Id == NormalizedListGroupId("paged.example.org"));
            Assert.Equal(520, listGroup.Count);

            // PageSize < 100 clamps to 100.
            trackingStore.ResetTracking();
            var clampedResult = await service.ScanAsync(
                new CleaningAssistantScanRequest(MaxMessages: 150, PageSize: 20, MaxRawHeaderReads: 10, MaxGroups: 10),
                CancellationToken.None);
            Assert.Equal(150, clampedResult.TotalScanned);
            Assert.Equal(10, clampedResult.RawHeadersInspected);
            Assert.All(trackingStore.SearchPages, page => Assert.Equal(100, page.Limit));
            Assert.Equal(new (int Offset, int Limit)[] { (0, 100), (100, 100) }, trackingStore.SearchPages);

            // 2. Mid-scan cancellation prevents indexing or run-history persistence.
            var cancelRoot = Path.Combine(tempRoot, "cancel-runs");
            Directory.CreateDirectory(cancelRoot);
            var cancelPlatform = new LocalDevelopmentPlatformServices(cancelRoot, false, false);
            var cancelRunStore = new CleaningAssistantRunStore(cancelPlatform);
            var cancelStore = new TrackingCleaningLocalMailStore(1_150);
            var cancelService = new CleaningAssistantService(cancelStore, cancelRunStore);
            using var cts = new CancellationTokenSource();
            var cancelProgress = new SynchronousProgress<CleaningAssistantScanProgress>(report =>
            {
                if (report.TotalScanned >= 500)
                {
                    cts.Cancel();
                }
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelService.ScanAsync(
                new CleaningAssistantScanRequest(MaxMessages: 1_150, PageSize: 500, MaxRawHeaderReads: 1_150),
                cts.Token,
                cancelProgress));
            Assert.Equal(0, cancelStore.ReplaceCandidatesCallCount);
            Assert.Empty(await cancelRunStore.ListRecentAsync(CancellationToken.None));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
            }
        }

        // 3. Genuine original raw-source retirement across SQLite blob replacement, deletion, and OwnedMimeImportDocument disposal.
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");
            const string rawBefore =
                "From: before@example.org\r\n" +
                "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
                "List-ID: <before.example.org>\r\n\r\nBefore body";
            const string rawAfter =
                "From: after@example.org\r\n" +
                "Date: Mon, 14 Dec 2026 12:00:00 +0000\r\n" +
                "List-ID: <after.example.org>\r\n\r\nAfter body";

            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-retire", "acct-1", "acct-1-inbox",
                "before@example.org", "Retire test", rawBefore);

            var account = Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None));
            var beforeMsg = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync("msg-retire", CancellationToken.None));
            var beforeSnap = Assert.IsType<MailReaderSnapshot>(await fixture.Store.ReadSelectedMessageSnapshotAsync(
                "acct-1", "msg-retire", beforeMsg.Summary.LocalIncarnationToken!, 64 * 1024, CancellationToken.None));
            var oldSource = new SelectedOriginalMessageSource(
                "acct-1", account.AccountIncarnationId!, "msg-retire", beforeMsg.Summary.LocalIncarnationToken!);
            var oldWitness = Assert.IsType<string>(beforeSnap.RawPointerWitness);

            using (var streamOk = new MemoryStream())
            {
                var okResult = await fixture.Store.StreamOriginalSelectedRawMimeAsync(
                    oldSource, oldWitness, streamOk, CancellationToken.None);
                Assert.Equal(SelectedOriginalRawMimeStreamStatus.Complete, okResult.Status);
                Assert.Equal(rawBefore, Encoding.UTF8.GetString(streamOk.ToArray()));
            }

            // Replacing raw MIME retires the old pointer witness.
            await fixture.Store.SaveRawMimeAsync(
                "msg-retire",
                new MemoryStream(Encoding.UTF8.GetBytes(rawAfter)),
                CancellationToken.None);

            using (var staleStream = new MemoryStream())
            {
                var retiredResult = await fixture.Store.StreamOriginalSelectedRawMimeAsync(
                    oldSource, oldWitness, staleStream, CancellationToken.None);
                Assert.Equal(SelectedOriginalRawMimeStreamStatus.SelectionChanged, retiredResult.Status);
                Assert.Equal(0, retiredResult.BytesWritten);
                Assert.Equal(0, staleStream.Length);
            }

            var afterSnap = Assert.IsType<MailReaderSnapshot>(await fixture.Store.ReadSelectedMessageSnapshotAsync(
                "acct-1", "msg-retire", beforeMsg.Summary.LocalIncarnationToken!, 64 * 1024, CancellationToken.None));
            Assert.NotEqual(oldWitness, afterSnap.RawPointerWitness);
            using (var newStream = new MemoryStream())
            {
                var newResult = await fixture.Store.StreamOriginalSelectedRawMimeAsync(
                    oldSource, afterSnap.RawPointerWitness!, newStream, CancellationToken.None);
                Assert.Equal(SelectedOriginalRawMimeStreamStatus.Complete, newResult.Status);
                Assert.Equal(rawAfter, Encoding.UTF8.GetString(newStream.ToArray()));
            }

            // Deleting the message retires both raw MIME and active scan candidates.
            var scanner = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var beforeDeleteScan = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);
            Assert.Contains(beforeDeleteScan.Groups, g => g.Id == NormalizedListGroupId("after.example.org"));

            Assert.Equal(1, await fixture.Store.DeleteMessagesAsync(["msg-retire"], CancellationToken.None));
            Assert.Null(await fixture.Store.ReadRawMimeAsync("msg-retire", CancellationToken.None));
            using (var deletedStream = new MemoryStream())
            {
                var deletedResult = await fixture.Store.StreamOriginalSelectedRawMimeAsync(
                    oldSource, afterSnap.RawPointerWitness!, deletedStream, CancellationToken.None);
                Assert.Equal(SelectedOriginalRawMimeStreamStatus.SelectionChanged, deletedResult.Status);
                Assert.Equal(0, deletedResult.BytesWritten);
            }

            var afterDeleteScan = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);
            Assert.Empty(afterDeleteScan.Groups);

            // OwnedMimeImportDocument retires owned raw buffers upon Dispose().
            var ownedDoc = await ByteMimeParser.ParseWithCleaningProtectionAsync(
                Encoding.UTF8.GetBytes(rawBefore), MimeImportLimits.LocalFileDefault,
                OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters, CancellationToken.None);
            Assert.Equal(Encoding.UTF8.GetByteCount(rawBefore), ownedDoc.RawLength);
            ownedDoc.Dispose();
            Assert.Throws<ObjectDisposedException>(() => _ = ownedDoc.RawLength);
            using var disposedDest = new MemoryStream();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await ownedDoc.CopyRawToAsync(disposedDest, CancellationToken.None));
        });
    }

    // END-18
    [Fact]
    public async Task Missing_empty_and_whitespace_raw_messages_produce_no_list_facts_while_fallbacks_remain()
    {
        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1");

            // Missing raw MIME (null storage key).
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-null-1", "acct-1", "acct-1-inbox",
                "digest@example.org", "Weekly digest 1", null);
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-null-2", "acct-1", "acct-1-inbox",
                "digest@example.org", "Weekly digest 2", null);

            // Empty raw MIME.
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-empty-1", "acct-1", "acct-1-inbox",
                "news@example.org", "Newsletter update 1", string.Empty);
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-empty-2", "acct-1", "acct-1-inbox",
                "news@example.org", "Newsletter update 2", string.Empty);

            // Whitespace-only raw MIME with non-newsletter sender.
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-ws-1", "acct-1", "acct-1-inbox",
                "plain@example.org", "Hello 1", "   \r\n\t \n  ");
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-ws-2", "acct-1", "acct-1-inbox",
                "plain@example.org", "Hello 2", "\r\n  \t\r\n");

            // One genuine list message to verify real list grouping alongside fallbacks.
            await CleaningListIdFixture.SeedListMessageAsync(
                fixture.Services, "msg-real-list", "acct-1", "acct-1-inbox",
                "real@other.org", "Real list issue", "List-ID: <real.other.org>\r\n");

            Assert.Null(await fixture.Store.ReadRawMimeAsync("msg-null-1", CancellationToken.None));
            Assert.Equal(string.Empty, await fixture.Store.ReadRawMimeAsync("msg-empty-1", CancellationToken.None));

            var scanner = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var result = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);

            var onlyList = Assert.Single(result.Groups, g => g.Kind == CleaningGroupKind.MailingList);
            Assert.Equal(NormalizedListGroupId("real.other.org"), onlyList.Id);
            Assert.Equal(["msg-real-list"], onlyList.MessageIds);

            Assert.Contains(result.Groups, g => g.Kind == CleaningGroupKind.Sender && g.Title.Contains("digest@example.org", StringComparison.Ordinal) && g.Count == 2);
            Assert.Contains(result.Groups, g => g.Kind == CleaningGroupKind.Sender && g.Title.Contains("news@example.org", StringComparison.Ordinal) && g.Count == 2);
            Assert.Contains(result.Groups, g => g.Kind == CleaningGroupKind.Sender && g.Title.Contains("plain@example.org", StringComparison.Ordinal) && g.Count == 2);
            Assert.Contains(result.Groups, g => g.Kind == CleaningGroupKind.Domain && g.Title == "Domain: example.org" && g.Count == 4);
            Assert.Contains(result.Groups, g => g.Id == "category:newsletters" && g.Count >= 4);
            Assert.Contains(result.Groups, g => g.Id == "campaign:weekly-digests" && g.Count == 2);
        });
    }

    // END-19
    [Fact]
    public async Task Cleaning_run_history_persists_no_bodies_samples_raw_mime_or_aliases_and_keeps_redaction_schema_and_owner()
    {
        const string secretBody = "CONFIDENTIAL_BODY_SECRET_9911";
        const string secretSubject1 = "CONFIDENTIAL_SUBJECT_ALPHA_9922";
        const string secretSubject2 = "CONFIDENTIAL_SUBJECT_BETA_9933";
        const string rawAlias1 = "\"Secret Raw Alias A\" <Persist.Example.ORG>";
        const string rawAlias2 = "\"Secret Raw Alias B\" <persist.example.org>";
        const string secretUnsubUrl = "https://unsub.example.org/token?secret=TOKEN_9944";

        await CleaningListIdFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAccountsAsync("acct-1", "acct-2");

            var raw1 =
                "From: sender@example.org\r\n" +
                "To: acct-1@example.com\r\n" +
                $"Subject: {secretSubject1}\r\n" +
                $"List-ID: {rawAlias1}\r\n" +
                $"List-Unsubscribe: <{secretUnsubUrl}>\r\n" +
                "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
                "\r\n" +
                secretBody;
            var raw2 =
                "From: sender@example.org\r\n" +
                "To: acct-2@example.com\r\n" +
                $"Subject: {secretSubject2}\r\n" +
                $"List-ID: {rawAlias2}\r\n" +
                $"List-Unsubscribe: <{secretUnsubUrl}>\r\n" +
                "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n" +
                "\r\n" +
                secretBody;

            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-run-1", "acct-1", "acct-1-inbox",
                "sender@example.org", secretSubject1, raw1, bodyText: secretBody);
            await CleaningListIdFixture.SeedRawMessageAsync(
                fixture.Services, "msg-run-2", "acct-2", "acct-2-inbox",
                "sender@example.org", secretSubject2, raw2, bodyText: secretBody);

            var scanner = fixture.Services.GetRequiredService<ICleaningAssistantService>();
            var scanResult = await scanner.ScanAsync(new CleaningAssistantScanRequest(), CancellationToken.None);

            // In-memory scan candidate DOES carry samples, legacy aliases, and unredacted target.
            var liveListGroup = Assert.Single(scanResult.Groups, g => g.Kind == CleaningGroupKind.MailingList);
            Assert.NotEmpty(liveListGroup.Samples);
            Assert.Equal(2, liveListGroup.LegacyPreferenceGroupIds.Count);
            Assert.Contains(liveListGroup.UnsubscribeOptions, o => o.Target == secretUnsubUrl);

            var runStore = fixture.Services.GetRequiredService<CleaningAssistantRunStore>();
            var persistedRun = Assert.Single(await runStore.ListRecentAsync(CancellationToken.None));
            var persistedGroup = Assert.Single(persistedRun.Groups, g => g.Id == liveListGroup.Id);
            var persistedOption = Assert.Single(persistedGroup.UnsubscribeOptions);
            Assert.Equal("[redacted unsubscribe target]", persistedOption.Target);

            var runsPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "cleaning-assistant-runs.json");
            await AssertEncryptedPrivateFileWithoutPlaintextAsync(
                runsPath,
                secretBody,
                secretSubject1,
                secretSubject2,
                rawAlias1,
                rawAlias2,
                secretUnsubUrl,
                "TOKEN_9944",
                liveListGroup.Id,
                liveListGroup.LegacyPreferenceGroupIds[0],
                liveListGroup.LegacyPreferenceGroupIds[1]);

            // Decrypt with the exact original encrypted owner's key and AAD context and verify the inner JSON schema/fields.
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };
            var inspector = new EncryptedPrivateJsonFileStore(
                fixture.Platform,
                runsPath,
                "tapal.cleaning-assistant-runs.key.v1",
                "Tapal.CleaningAssistantRuns.v1");

            string? capturedPayloadText = null;
            var authenticatedDoc = await inspector.LoadAuthenticatedAsync<CleaningAssistantRunDocument>(
                AppJsonSerializer.TypeInfo<CleaningAssistantRunDocument>(jsonOptions),
                doc => doc.SchemaVersion == CleaningAssistantRunStore.CurrentSchemaVersion && doc.Runs is not null,
                CancellationToken.None,
                128 * 1024 * 1024,
                envelopeBytes =>
                {
                    using var env = JsonDocument.Parse(envelopeBytes);
                    Assert.Equal("AES-256-GCM", env.RootElement.GetProperty("algorithm").GetString());
                },
                payloadBytes =>
                {
                    capturedPayloadText = Encoding.UTF8.GetString(payloadBytes.Span);
                    using var payloadDoc = JsonDocument.Parse(payloadBytes);
                    Assert.Equal(CleaningAssistantRunStore.CurrentSchemaVersion, payloadDoc.RootElement.GetProperty("schemaVersion").GetInt32());
                    AssertRunPayloadHasNoForbiddenProperties(payloadDoc.RootElement);
                });

            Assert.NotNull(authenticatedDoc);
            Assert.Equal(CleaningAssistantRunStore.CurrentSchemaVersion, authenticatedDoc!.SchemaVersion);
            Assert.NotNull(capturedPayloadText);
            foreach (var forbidden in new[]
            {
                secretBody,
                secretSubject1,
                secretSubject2,
                "Secret Raw Alias A",
                "Secret Raw Alias B",
                secretUnsubUrl,
                "TOKEN_9944",
                liveListGroup.LegacyPreferenceGroupIds[0],
                liveListGroup.LegacyPreferenceGroupIds[1]
            })
            {
                Assert.DoesNotContain(forbidden, capturedPayloadText!, StringComparison.Ordinal);
            }
            Assert.Contains("[redacted unsubscribe target]", capturedPayloadText!, StringComparison.Ordinal);

            // Wrong context or key fails closed without modifying the file.
            var wrongContextStore = new EncryptedPrivateJsonFileStore(
                fixture.Platform,
                runsPath,
                "tapal.cleaning-assistant-runs.key.v1",
                "Tapal.WrongContext.v1");
            await Assert.ThrowsAsync<InvalidDataException>(() => wrongContextStore.LoadAuthenticatedAsync<CleaningAssistantRunDocument>(
                AppJsonSerializer.TypeInfo<CleaningAssistantRunDocument>(jsonOptions),
                _ => true,
                CancellationToken.None,
                128 * 1024 * 1024,
                _ => { },
                _ => { }));
        });

        // Legacy plaintext run snapshot redacts target on read without re-encrypting raw URL tokens.
        var legacyRoot = Path.Combine(Path.GetTempPath(), $"tapal-clean-run-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(legacyRoot);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(legacyRoot, false, false);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var legacyRunsPath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-assistant-runs.json");
            const string legacyUrl = "https://legacy.example.org/unsub?token=OLD_TOKEN_5566";
            var legacyDoc = new CleaningAssistantRunDocument(
                CleaningAssistantRunStore.CurrentSchemaVersion,
                [
                    new CleaningAssistantRunSnapshot(
                        "scan-legacy",
                        DateTimeOffset.UtcNow,
                        1, 1, 1, 1,
                        [
                            new CleaningAssistantPersistedGroup(
                                "list-id:legacy",
                                CleaningGroupKind.MailingList,
                                "List: legacy.example.org",
                                1, 1, 0, 1, 1, 1,
                                ["acct-1"],
                                CleaningRiskLevel.Low,
                                90,
                                "Unsubscribe and archive",
                                "One-click ready",
                                ["List-ID header"],
                                ["msg-legacy"],
                                [new CleaningUnsubscribeOption("One-click", legacyUrl, "POST", "One-click")])
                        ])
                ]);
            var legacyJson = JsonSerializer.Serialize(legacyDoc, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            });
            await File.WriteAllTextAsync(legacyRunsPath, legacyJson, CancellationToken.None);

            var legacyStore = new CleaningAssistantRunStore(platform);
            var readBack = Assert.Single(await legacyStore.ListRecentAsync(CancellationToken.None));
            var readOption = Assert.Single(Assert.Single(readBack.Groups).UnsubscribeOptions);
            Assert.Equal("[redacted unsubscribe target]", readOption.Target);
            Assert.Equal(legacyJson, await File.ReadAllTextAsync(legacyRunsPath, CancellationToken.None));
        }
        finally
        {
            try
            {
                if (Directory.Exists(legacyRoot))
                {
                    Directory.Delete(legacyRoot, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    // END-20
    [Fact]
    public async Task Cleaning_held_malformed_prefs_legacy_migration_protected_mail_and_mutation_undo_approval_limits()
    {
        // Part A: Held/malformed private preferences & legacy v1 -> v2 migration + backup recovery guard.
        var prefRoot = Path.Combine(Path.GetTempPath(), $"tapal-clean-pref-limits-{Guid.NewGuid():N}");
        Directory.CreateDirectory(prefRoot);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(prefRoot, false, false);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var prefPath = Path.Combine(platform.Paths.ConfigDirectory, "cleaning-preferences.json");
            var backupPath = prefPath + ".v1.encrypted-backup";
            var prefService = new CleaningPreferenceService(platform);

            // Legacy account-less SaveAsync overload fails closed.
            await Assert.ThrowsAsync<InvalidOperationException>(() => prefService.SaveAsync(
                "list:old", "Old List", CleaningGroupPreferenceKind.Keep,
                null, null, "Account-less save", CancellationToken.None));

            // Plaintext schema v1 migrates to encrypted v1-on-disk, surfaces inactive LegacyUnscopedPreferences in v2.
            var v1Doc = new CleaningPreferenceDocument(
                1,
                [
                    new CleaningGroupPreference(
                        "list:v1-unscoped",
                        "Legacy Unscoped List",
                        CleaningGroupPreferenceKind.AlwaysApplyAction,
                        "archive",
                        "Archive",
                        DateTimeOffset.UtcNow,
                        "Unscoped v1 choice",
                        AccountId: null)
                ]);
            var prefJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };
            await File.WriteAllTextAsync(prefPath, JsonSerializer.Serialize(v1Doc, prefJsonOptions), CancellationToken.None);

            var migrated = await prefService.LoadAsync(CancellationToken.None);
            Assert.Equal(CleaningPreferenceService.CurrentSchemaVersion, migrated.SchemaVersion);
            Assert.Empty(migrated.Preferences);
            var inactiveLegacy = Assert.Single(migrated.LegacyUnscopedPreferences!);
            Assert.Equal("list:v1-unscoped", inactiveLegacy.GroupId);
            Assert.Contains("AES-256-GCM", await File.ReadAllTextAsync(prefPath, CancellationToken.None), StringComparison.Ordinal);

            // First mutation writes .v1.encrypted-backup and retains inactive v1 entries in v2.
            await prefService.SaveAsync(
                "acct-1", NormalizedListGroupId("active.example.org"), "List: active.example.org",
                CleaningGroupPreferenceKind.Keep, null, null, "Canonical keep", CancellationToken.None);
            Assert.True(File.Exists(backupPath));
            var afterMutation = await prefService.LoadAsync(CancellationToken.None);
            Assert.Single(afterMutation.Preferences);
            Assert.Single(afterMutation.LegacyUnscopedPreferences!);

            // ClearAsync removes active + legacy preferences and deletes .v1.encrypted-backup.
            await prefService.ClearAsync(CancellationToken.None);
            Assert.False(File.Exists(backupPath));
            var afterClear = await prefService.LoadAsync(CancellationToken.None);
            Assert.Empty(afterClear.Preferences);
            Assert.Empty(afterClear.LegacyUnscopedPreferences!);

            // Mismatched .v1.encrypted-backup refuses v1 -> v2 mutation without altering the v1 file.
            await File.WriteAllTextAsync(prefPath, JsonSerializer.Serialize(v1Doc, prefJsonOptions), CancellationToken.None);
            _ = await prefService.LoadAsync(CancellationToken.None);
            var encryptedV1Bytes = await File.ReadAllBytesAsync(prefPath, CancellationToken.None);
            await File.WriteAllBytesAsync(backupPath, [0x01, 0x02, 0x03], CancellationToken.None);
            await Assert.ThrowsAsync<InvalidDataException>(() => prefService.SaveAsync(
                "acct-1", NormalizedListGroupId("blocked.example.org"), "List: blocked.example.org",
                CleaningGroupPreferenceKind.Keep, null, null, "Should fail", CancellationToken.None));
            Assert.Equal(encryptedV1Bytes, await File.ReadAllBytesAsync(prefPath, CancellationToken.None));
            File.Delete(backupPath);

            // Malformed, tampered, and future-schema documents fail closed on Load, Save, Remove, RemoveAccount, and Clear without overwriting.
            foreach (var badContent in new[]
            {
                "{not-valid-json",
                """{"schemaVersion":99,"preferences":[],"legacyUnscopedPreferences":[]}"""
            })
            {
                await File.WriteAllTextAsync(prefPath, badContent, CancellationToken.None);
                await Assert.ThrowsAsync<InvalidDataException>(() => prefService.LoadAsync(CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => prefService.SaveAsync(
                    "acct-1", "list-id:a", "List: a", CleaningGroupPreferenceKind.Keep, null, null, "n", CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => prefService.RemoveAsync("acct-1", "list-id:a", CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => prefService.RemoveAccountAsync("acct-1", CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => prefService.ClearAsync(CancellationToken.None));
                Assert.Equal(badContent, await File.ReadAllTextAsync(prefPath, CancellationToken.None));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(prefRoot))
                {
                    Directory.Delete(prefRoot, recursive: true);
                }
            }
            catch
            {
            }
        }

        // Part B: ViewModel resilience with held malformed preferences, protected/high-risk mail, read-only archive, approval scope, and Undo limits.
        const string malformedPrefsContent = "{corrupt-cleaning-prefs";
        await CleaningListIdFixture.RunAsync(
            async (IServiceProvider services) =>
            {
                await CleaningListIdFixture.SeedAccountsAsync(services, includeStandardFolders: true, "acct-1");
                await CleaningListIdFixture.SeedReadOnlyLocalArchiveAccountAsync(
                    services, "acct-archive", "Imported Archive", "archive@example.com");

                // Fully protected high-risk list with one-click header -> review-only, no samples, no unsubscribe options.
                await CleaningListIdFixture.SeedRawMessageAsync(
                    services, "msg-prot-only", "acct-1", "acct-1-inbox",
                    "alerts@example.org", "Password reset OTP verification code",
                    "From: alerts@example.org\r\nTo: acct-1@example.com\r\nSubject: Password reset OTP verification code\r\n" +
                    "List-ID: <security-list.example.org>\r\n" +
                    "List-Unsubscribe: <https://security-list.example.org/unsub>\r\n" +
                    "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n\r\nSecurity OTP alert.");

                // Mixed list: 1 eligible + 1 protected "Bank statement" message.
                await CleaningListIdFixture.SeedListMessageAsync(
                    services, "msg-mixed-elig", "acct-1", "acct-1-inbox",
                    "news@example.org", "Weekly summary", "List-ID: <mixed-list.example.org>\r\n");
                await CleaningListIdFixture.SeedListMessageAsync(
                    services, "msg-mixed-prot", "acct-1", "acct-1-inbox",
                    "news@example.org", "Bank statement ready", "List-ID: <mixed-list.example.org>\r\n");

                // Read-only imported archive list message.
                await CleaningListIdFixture.SeedListMessageAsync(
                    services, "msg-ro-archive", "acct-archive", "acct-archive-inbox",
                    "oldnews@example.org", "Imported newsletter", "List-ID: <readonly-list.example.org>\r\n");

                // Ordinary inbox message for verified Archive + Undo path check.
                await CleaningListIdFixture.SeedRawMessageAsync(
                    services, "msg-undo-ok", "acct-1", "acct-1-inbox",
                    "colleague@example.org", "Project status",
                    "From: colleague@example.org\r\nTo: acct-1@example.com\r\nSubject: Project status\r\n\r\nOrdinary note.");

                // Write malformed preferences before InitializeAsync so preference loading holds cleanly.
                var platform = services.GetRequiredService<IPlatformServices>();
                Directory.CreateDirectory(platform.Paths.ConfigDirectory);
                await File.WriteAllTextAsync(
                    Path.Combine(platform.Paths.ConfigDirectory, "cleaning-preferences.json"),
                    malformedPrefsContent,
                    CancellationToken.None);
            },
            async fixture =>
            {
                var store = fixture.Store;
                var prefPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "cleaning-preferences.json");
                var viewModel = fixture.ViewModel;

                await fixture.OnActorAsync(() =>
                {
                    Assert.Contains("held", viewModel.CleaningPreferenceSummary, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(viewModel.CleaningSavedChoices);
                    Assert.Empty(viewModel.CleaningLegacyChoices);

                    viewModel.SelectedMessage = Assert.Single(viewModel.Messages, m => m.Id == "msg-undo-ok");
                    return Task.CompletedTask;
                });

                var settleDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (DateTimeOffset.UtcNow < settleDeadline)
                {
                    if (await fixture.QueryActorAsync(() =>
                        viewModel.MailLoading.IsReady &&
                        string.Equals(viewModel.SelectedMessage?.Id, "msg-undo-ok", StringComparison.Ordinal)))
                    {
                        break;
                    }

                    await Task.Delay(15);
                }

                await fixture.OnActorAsync(async () =>
                {
                    // Verified original Archive + Undo in the mailbox view succeeds cleanly and clears CanUndoMessage.
                    Assert.Equal("msg-undo-ok", viewModel.SelectedMessage?.Id);
                    await viewModel.ArchiveCommand.ExecuteAsync(null);
                    Assert.Equal("acct-1-archive", (await store.ReadMessageAsync("msg-undo-ok", CancellationToken.None))!.Summary.FolderId);
                    Assert.True(viewModel.CanUndoMessage);

                    await viewModel.UndoCommand.ExecuteAsync(null);
                    Assert.Equal("acct-1-inbox", (await store.ReadMessageAsync("msg-undo-ok", CancellationToken.None))!.Summary.FolderId);
                    Assert.False(viewModel.CanUndoMessage);

                    viewModel.OpenCleaningWorkspaceCommand.Execute(null);
                    await viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);

                    Assert.Contains("held", viewModel.CleaningPreferenceSummary, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(malformedPrefsContent, await File.ReadAllTextAsync(prefPath, CancellationToken.None));

                    // Preference commands fail closed without overwriting the held malformed file.
                    var mixed = Assert.Single(
                        viewModel.CleaningGroups,
                        g => g.IsMailingListGroup && g.Title == "List: mixed-list.example.org");
                    viewModel.SelectedCleaningGroup = mixed;
                    await viewModel.KeepCleaningGroupCommand.ExecuteAsync(null);
                    Assert.Equal("Cleaning Assistant preference not saved", viewModel.StatusText);
                    await viewModel.ClearCleaningPreferencesCommand.ExecuteAsync(null);
                    Assert.Equal("Cleaning Assistant preferences not cleared", viewModel.StatusText);
                    Assert.Equal(malformedPrefsContent, await File.ReadAllTextAsync(prefPath, CancellationToken.None));

                    // Protected high-risk list is blocked from action and exposes zero eligible messages / samples / unsubscribe targets.
                    var protectedGroup = Assert.Single(
                        viewModel.CleaningGroups,
                        g => g.IsMailingListGroup && g.Title == "List: security-list.example.org");
                    Assert.True(protectedGroup.IsHighRisk);
                    Assert.Equal(0, protectedGroup.EligibleCount);
                    Assert.Equal(1, protectedGroup.ProtectedCount);
                    Assert.Empty(protectedGroup.EligibleMessageIds);
                    Assert.True(protectedGroup.HasNoSafeSamples);
                    Assert.Empty(protectedGroup.UnsubscribeOptions);

                    viewModel.SelectedCleaningGroup = protectedGroup;
                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        a => a.ActionKey == "trash");
                    await viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
                    Assert.False(viewModel.IsCleaningActionConfirmationOpen);
                    Assert.Equal("Cleaning action blocked for protected mail", viewModel.StatusText);

                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        a => a.ActionKey == "unsubscribe");
                    await viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
                    Assert.False(viewModel.IsCleaningActionConfirmationOpen);
                    Assert.Equal("Cleaning action blocked for protected mail", viewModel.StatusText);
                    Assert.Equal("acct-1-inbox", (await store.ReadMessageAsync("msg-prot-only", CancellationToken.None))!.Summary.FolderId);

                    // Read-only imported archive refuses destructive cleaning mutation without opening confirmation.
                    var readOnlyGroup = Assert.Single(
                        viewModel.CleaningGroups,
                        g => g.IsMailingListGroup && g.Title == "List: readonly-list.example.org");
                    viewModel.SelectedCleaningGroup = readOnlyGroup;
                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        a => a.ActionKey == "trash");
                    await viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
                    Assert.False(viewModel.IsCleaningActionConfirmationOpen);
                    Assert.Contains("read-only", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal("acct-archive-inbox", (await store.ReadMessageAsync("msg-ro-archive", CancellationToken.None))!.Summary.FolderId);

                    // Approval change invalidates pending confirmation and confirms zero mutations.
                    viewModel.SelectedCleaningGroup = mixed;
                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        a => a.ActionKey == "trash");
                    await viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
                    Assert.True(viewModel.IsCleaningActionConfirmationOpen);
                    viewModel.SelectedCleaningAction = Assert.Single(
                        viewModel.CleaningActionOptions,
                        a => a.ActionKey == "archive");
                    Assert.False(viewModel.IsCleaningActionConfirmationOpen);
                    await viewModel.ConfirmCleaningGroupActionCommand.ExecuteAsync(null);
                    Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));

                    // Mixed group Archive moves ONLY the eligible message, keeps the protected Bank message in Inbox,
                    // and refuses unverified ID-only Undo restore.
                    Assert.Equal(2, mixed.Count);
                    Assert.Equal(1, mixed.EligibleCount);
                    Assert.Equal(1, mixed.ProtectedCount);
                    Assert.DoesNotContain(mixed.Samples, s => string.Equals(s.Subject, "Bank statement ready", StringComparison.Ordinal));

                    await viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
                    Assert.Equal("acct-1-archive", (await store.ReadMessageAsync("msg-mixed-elig", CancellationToken.None))!.Summary.FolderId);
                    Assert.Equal("acct-1-inbox", (await store.ReadMessageAsync("msg-mixed-prot", CancellationToken.None))!.Summary.FolderId);

                    Assert.True(viewModel.CanUndoMessage);
                    await viewModel.UndoCommand.ExecuteAsync(null);
                    Assert.Contains("Undo needs review", viewModel.StatusText, StringComparison.Ordinal);
                    Assert.Equal("acct-1-archive", (await store.ReadMessageAsync("msg-mixed-elig", CancellationToken.None))!.Summary.FolderId);
                });
            });
    }

    private static async Task AssertEncryptedPrivateFileWithoutPlaintextAsync(string path, params string[] forbiddenSecrets)
    {
        var rawText = await File.ReadAllTextAsync(path, CancellationToken.None);
        Assert.Contains("AES-256-GCM", rawText, StringComparison.Ordinal);
        foreach (var secret in forbiddenSecrets)
        {
            Assert.DoesNotContain(secret, rawText, StringComparison.Ordinal);
        }
    }

    private static void AssertRunPayloadHasNoForbiddenProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Assert.DoesNotContain(
                        property.Name,
                        new[]
                        {
                            "samples",
                            "plainTextBody",
                            "htmlBody",
                            "bodyPreview",
                            "subject",
                            "rawMime",
                            "legacyPreferenceGroupIds",
                            "accountFacets",
                            "sourceGroupId"
                        },
                        StringComparer.OrdinalIgnoreCase);
                    AssertRunPayloadHasNoForbiddenProperties(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AssertRunPayloadHasNoForbiddenProperties(item);
                }
                break;
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class TrackingCleaningLocalMailStore : ILocalMailStore
    {
        private readonly int messageCount;

        public TrackingCleaningLocalMailStore(int messageCount)
        {
            this.messageCount = messageCount;
        }

        public List<(int Offset, int Limit)> SearchPages { get; } = [];
        public int RawReadCount { get; private set; }
        public int ReplaceCandidatesCallCount { get; private set; }

        public void ResetTracking()
        {
            SearchPages.Clear();
            RawReadCount = 0;
            ReplaceCandidatesCallCount = 0;
        }

        public Task<PageResult<MailMessageSummary>> SearchAsync(
            MailSearchQuery query,
            PageRequest page,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SearchPages.Add((page.Offset, page.Limit));
            var offset = Math.Clamp(page.Offset, 0, messageCount);
            var count = Math.Min(page.Limit, messageCount - offset);
            var items = Enumerable.Range(offset, count)
                .Select(index => new MailMessageSummary(
                    Id: $"paged-msg-{index:D6}",
                    AccountId: "acct-1",
                    FolderId: "acct-1-inbox",
                    From: $"sender-{index % 3}@example.org",
                    To: ["acct-1@example.com"],
                    Cc: [],
                    Subject: $"Paged item {index}",
                    BodyPreview: "Paged message preview.",
                    Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                    IsRead: index % 2 == 0,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"thread-paged-{index}",
                    ProviderMessageId: $"provider-paged-{index}"))
                .ToArray();
            return Task.FromResult(new PageResult<MailMessageSummary>(
                items,
                page.Offset,
                page.Limit,
                messageCount,
                offset + count < messageCount));
        }

        public Task<string?> ReadRawMimeAsync(string messageId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RawReadCount++;
            return Task.FromResult<string?>("List-ID: <paged.example.org>\r\n\r\nPaged body");
        }

        public Task ReplaceCleaningSearchCandidatesAsync(
            IReadOnlyCollection<string> messageIds,
            DateTimeOffset generatedAtUtc,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReplaceCandidatesCallCount++;
            return Task.CompletedTask;
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new StoreHealth(true, true, true, "Tracking cleaning store"));
        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailAccount>>([]);
        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailFolder>>([new MailFolder("acct-1-inbox", "acct-1", "Inbox", WellKnownFolder.Inbox, "INBOX", messageCount, 0)]);
        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? accountId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailLabel>>([]);
        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailLabel>>([]);
        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken cancellationToken) =>
            SearchAsync(new MailSearchQuery(string.Empty, [], null, null, null, null, false, false), page, cancellationToken);
        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string accountId, string folderId, PageRequest page, CancellationToken cancellationToken) =>
            SearchAsync(new MailSearchQuery(string.Empty, [accountId], folderId, null, null, null, false, false), page, cancellationToken);
        public Task<MailMessage?> ReadMessageAsync(string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<MailMessage?>(null);
        public Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new AccountLocalDataSummary(false, 0, 0, 0, 0, 0, 0));
        public Task SetAccountEnabledAsync(string accountId, bool isEnabled, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PrepareAccountLocalArchiveAsync(string accountId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new AccountPersonalInformationDeletionResult(0, 0));
        public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new AccountLocalDataDeletionResult(false, 0, 0, 0, 0, 0, 0, 0));
        public Task UpsertFoldersAsync(IReadOnlyList<MailFolder> folders, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpsertLabelsAsync(IReadOnlyList<MailLabel> labels, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpsertMessageLabelsAsync(string messageId, IReadOnlyList<string> labelIds, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpsertMessageSummariesAsync(IReadOnlyList<MailMessageSummary> messages, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpsertMessageAsync(MailMessage message, string? rawMimeStorageKey, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveRawMimeAsync(string messageId, Stream rawMime, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<AttachmentMetadata> SaveAttachmentAsync(string messageId, string fileName, string contentType, Stream content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<byte[]?> ReadAttachmentAsync(string attachmentId, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task<QueuedMailOperation> EnqueueOperationAsync(QueuedMailOperation operation, CancellationToken cancellationToken) => Task.FromResult(operation);
        public Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);
        public Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(string accountId, int limit, string leaseOwner, DateTimeOffset claimedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);
        public Task<bool> RenewClaimedOperationLeaseAsync(string operationId, string leaseOwner, DateTimeOffset renewedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);
        public Task<int> CountOperationConflictsAsync(string accountId, CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(IReadOnlyCollection<string> operationIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);
        public Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(string accountId, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);
        public Task MarkOperationCompletedAsync(string operationId, DateTimeOffset completedAt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> MarkClaimedOperationCompletedAsync(string operationId, string leaseOwner, DateTimeOffset completedAt, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task MarkOperationFailedAsync(QueuedMailOperation operation, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> MarkClaimedOperationFailedAsync(QueuedMailOperation operation, string leaseOwner, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<bool> MarkClaimedOperationRequiresReviewAsync(string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<bool> MarkClaimedOperationConflictAsync(string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<bool> MarkOperationReconciledAsync(string operationId, DateTimeOffset reconciledAt, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> RetryOperationAfterReviewAsync(string operationId, DateTimeOffset requestedAt, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> CancelOperationAsync(string operationId, DateTimeOffset cancelledAt, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task SaveSyncCheckpointAsync(SyncCheckpoint checkpoint, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<SyncCheckpoint?> ReadSyncCheckpointAsync(string accountId, string folderId, CancellationToken cancellationToken) =>
            Task.FromResult<SyncCheckpoint?>(null);
        public Task UpsertContactsAsync(IReadOnlyList<Contact> contacts, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteContactsAsync(IReadOnlyList<string> contactIds, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<PageResult<Contact>> ListContactsAsync(ContactQuery query, PageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(new PageResult<Contact>([], page.Offset, page.Limit, 0, false));
        public Task<ContactCard?> GetContactCardAsync(string emailAddress, CancellationToken cancellationToken) => Task.FromResult<ContactCard?>(null);
        public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEvent> events, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(CalendarEventQuery query, PageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(new PageResult<CalendarEvent>([], page.Offset, page.Limit, 0, false));
        public Task DeleteCalendarEventAsync(string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static string LegacyListGroupId(string rawHeaderValue)
    {
        var normalized = rawHeaderValue.Trim().ToLowerInvariant();
        return "list:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    private static string NormalizedListGroupId(string normalizedIdentifier) =>
        "list-id:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedIdentifier))).ToLowerInvariant();

    private sealed class CleaningListIdFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly IPlatformServices platform;
        private readonly ServiceProvider services;

        private CleaningListIdFixture(string rootDirectory, IPlatformServices platform, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.platform = platform;
            this.services = services;
            ViewModel = viewModel;
        }

        public string RootDirectory => rootDirectory;
        public IPlatformServices Platform => platform;
        public ServiceProvider Services => services;
        public ILocalMailStore Store => services.GetRequiredService<ILocalMailStore>();
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public Task<T> QueryActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public Task SeedAccountsAsync(params string[] accountIds) =>
            SeedAccountsAsync(services, includeStandardFolders: false, accountIds);

        public static async Task SeedAccountsAsync(
            IServiceProvider services,
            bool includeStandardFolders,
            params string[] accountIds)
        {
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            foreach (var accountId in accountIds)
            {
                await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
                var email = $"{accountId}@example.com";
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: $"Account {accountId}",
                    EmailAddress: email,
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: email,
                    SecretName: $"secret-{accountId}",
                    MaxMessagesPerFolder: 250,
                    DownloadBodies: true)
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);

                await store.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
                var folders = includeStandardFolders
                    ? new[]
                    {
                        new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                        new MailFolder($"{accountId}-sent", issued.AccountId, "Sent", WellKnownFolder.Sent, "Sent", 0, 0),
                        new MailFolder($"{accountId}-drafts", issued.AccountId, "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                        new MailFolder($"{accountId}-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                        new MailFolder($"{accountId}-trash", issued.AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                        new MailFolder($"{accountId}-junk", issued.AccountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                        new MailFolder($"{accountId}-project", issued.AccountId, "Project", WellKnownFolder.Custom, "Project", 0, 0)
                    }
                    : [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)];
                await store.UpsertFoldersAsync(folders, CancellationToken.None);
            }
        }

        public static async Task SeedReadOnlyLocalArchiveAccountAsync(
            IServiceProvider services,
            string accountId,
            string displayName,
            string emailAddress)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.UpsertAccountAsync(
                new MailAccount(accountId, displayName, emailAddress, MailProviderKind.AppleMailImport, IsEnabled: false),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, null, 0, 0),
                    new MailFolder($"{accountId}-trash", accountId, "Trash", WellKnownFolder.Trash, null, 0, 0)
                ],
                CancellationToken.None);
        }

        public Task SeedListMessageAsync(
            string messageId,
            string accountId,
            string folderId,
            string from,
            string subject,
            string listIdHeaderBlock) =>
            SeedListMessageAsync(services, messageId, accountId, folderId, from, subject, listIdHeaderBlock);

        public static Task SeedListMessageAsync(
            IServiceProvider services,
            string messageId,
            string accountId,
            string folderId,
            string from,
            string subject,
            string listIdHeaderBlock)
        {
            var body = $"Body for {subject}";
            var rawMime =
                $"From: {from}\r\n" +
                $"To: {accountId}@example.com\r\n" +
                $"Subject: {subject}\r\n" +
                listIdHeaderBlock +
                "\r\n" +
                body;
            return SeedRawMessageAsync(services, messageId, accountId, folderId, from, subject, rawMime, body);
        }

        public static async Task SeedRawMessageAsync(
            IServiceProvider services,
            string messageId,
            string accountId,
            string folderId,
            string from,
            string subject,
            string? rawMime,
            string? bodyText = null)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var body = bodyText ?? $"Body for {subject}";
            var message = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: messageId,
                    AccountId: accountId,
                    FolderId: folderId,
                    From: from,
                    To: [$"{accountId}@example.com"],
                    Cc: [],
                    Subject: subject,
                    BodyPreview: body,
                    Date: DateTimeOffset.UtcNow.AddMinutes(-5),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"thread-{messageId}",
                    ProviderMessageId: messageId),
                PlainTextBody: body,
                HtmlBody: $"<p>{body}</p>",
                Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, rawMime is null ? null : $"raw/{messageId}.eml", CancellationToken.None);
            if (rawMime is not null)
            {
                await store.SaveRawMimeAsync(
                    messageId,
                    new MemoryStream(Encoding.UTF8.GetBytes(rawMime)),
                    CancellationToken.None);
            }
        }

        public static Task RunAsync(Func<CleaningListIdFixture, Task> body) =>
            RunAsync(null, body);

        public static async Task RunAsync(
            Func<IServiceProvider, Task>? seedBeforeInitialize,
            Func<CleaningListIdFixture, Task> body)
        {
            await using var fixture = await CreateAsync(seedBeforeInitialize);
            await body(fixture);
        }

        private static async Task<CleaningListIdFixture> CreateAsync(
            Func<IServiceProvider, Task>? seedBeforeInitialize)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-clean-listid-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            ServiceProvider services = null!;
            MainWindowViewModel viewModel = null!;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    services = AppCompositionRoot.Build(
                        rootDirectory,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        platformServices: platform,
                        liveUiPresentationActor: true);
                    if (seedBeforeInitialize is not null)
                    {
                        await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
                        await seedBeforeInitialize(services);
                    }
                    viewModel = services.GetRequiredService<MainWindowViewModel>();
                    await viewModel.InitializeAsync();
                    if (viewModel.IsFirstRunOnboardingActive)
                    {
                        await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                    }
                });

                return new CleaningListIdFixture(rootDirectory, platform, services, viewModel);
            }
            catch
            {
                if (viewModel is not null)
                {
                    try { await TestLiveUiDispatcher.InvokeAsync(() => viewModel.DisposeAsync().AsTask()); }
                    catch { }
                }
                if (services is not null)
                {
                    try { await services.DisposeAsync(); }
                    catch { }
                }
                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch { }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
