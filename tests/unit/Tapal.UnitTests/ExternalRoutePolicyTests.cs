// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class ExternalRoutePolicyTests
{
    [Theory]
    [InlineData(ExternalRouteCategory.LinkReputation)]
    [InlineData(ExternalRouteCategory.ContactsEnrichment)]
    [InlineData(ExternalRouteCategory.LargeFileCloudHandoff)]
    [InlineData(ExternalRouteCategory.AppConnector)]
    [InlineData(ExternalRouteCategory.NonMatrixCalling)]
    public void All_q1_route_categories_are_disabled_by_default_with_no_vendor_url(ExternalRouteCategory category)
    {
        var config = ExternalRouteEndpointConfig.DisabledDefault(category);

        Assert.False(config.IsEnabled);
        Assert.Null(config.EndpointUrl);
        Assert.Null(config.DisplayLabel);

        var decision = ExternalRoutePolicy.Evaluate(config, explicitUserInvocation: true);
        Assert.False(decision.IsAllowed);
        Assert.Equal(ExternalRouteDecisionKind.DisabledByDefault, decision.Kind);
    }

    [Fact]
    public void Enabled_route_still_fails_closed_without_explicit_user_invocation()
    {
        var config = new ExternalRouteEndpointConfig(
            ExternalRouteCategory.AppConnector,
            IsEnabled: true,
            EndpointUrl: "https://routes.example.org/connect",
            DisplayLabel: "Self-hosted connector");

        var decision = ExternalRoutePolicy.Evaluate(config, explicitUserInvocation: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ExternalRouteDecisionKind.RequiresExplicitUserInvocation, decision.Kind);
    }

    [Theory]
    [InlineData("http://routes.example.org/connect")]
    [InlineData("https://user:pass@routes.example.org/connect")]
    [InlineData("https://routes.example.org/has space")]
    [InlineData("https://routes.example.org/\nnewline")]
    [InlineData("/relative/path")]
    public void Rejects_insecure_credentialed_control_or_non_https_endpoints(string candidate)
    {
        var config = new ExternalRouteEndpointConfig(
            ExternalRouteCategory.LinkReputation,
            IsEnabled: true,
            EndpointUrl: candidate);

        var decision = ExternalRoutePolicy.Evaluate(config, explicitUserInvocation: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ExternalRouteDecisionKind.InvalidOrInsecureEndpoint, decision.Kind);
    }

    [Fact]
    public void Rejects_oversized_or_missing_endpoints()
    {
        var missing = new ExternalRouteEndpointConfig(ExternalRouteCategory.ContactsEnrichment, true, "   ");
        Assert.Equal(
            ExternalRouteDecisionKind.MissingEndpoint,
            ExternalRoutePolicy.Evaluate(missing, explicitUserInvocation: true).Kind);

        var oversizedUrl = "https://routes.example.org/" + new string('a', ExternalRoutePolicy.MaximumEndpointCharacters);
        var oversized = new ExternalRouteEndpointConfig(ExternalRouteCategory.LargeFileCloudHandoff, true, oversizedUrl);
        Assert.Equal(
            ExternalRouteDecisionKind.InvalidOrInsecureEndpoint,
            ExternalRoutePolicy.Evaluate(oversized, explicitUserInvocation: true).Kind);
    }

    [Fact]
    public void Admits_valid_user_configured_https_route_when_explicitly_invoked()
    {
        var config = new ExternalRouteEndpointConfig(
            ExternalRouteCategory.NonMatrixCalling,
            IsEnabled: true,
            EndpointUrl: "https://calls.example.org/room",
            DisplayLabel: "Private Call Bridge");

        var decision = ExternalRoutePolicy.Evaluate(config, explicitUserInvocation: true);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ExternalRouteDecisionKind.Allowed, decision.Kind);
        Assert.Equal("https://calls.example.org/room", decision.ResolvedEndpoint?.ToString());
    }
}
