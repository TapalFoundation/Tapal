// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum RemoteContentDisclosureSurface
{
    Reader = 0,
    Composer = 1,
    Reply = 2,
    Forward = 3,
    Settings = 4
}

public sealed record RemoteContentDataPathDisclosure(
    RemoteContentDisclosureSurface Surface,
    bool RemoteContentBlockedByDefault,
    bool ImpliesTapalProxy,
    bool ClaimsUniversalTrackerProtection,
    string FetchAndNetworkPathSummary,
    string CacheAndIdentifierSummary,
    string AllowOnceVsAllowSenderScope,
    string EditingAndAvatarSummary);

/// <summary>
/// Authoritative data-path disclosure catalog for remote/embedded images and external avatars
/// across Reader, Composer, Reply, Forward, and Settings surfaces.
/// </summary>
public sealed class TapalRemoteContentDisclosureCatalog
{
    public RemoteContentDataPathDisclosure GetDisclosure(
        RemoteContentDisclosureSurface surface,
        bool blockRemoteContent,
        bool allowRemoteOnceForCurrentMessage,
        bool allowRemoteForTrustedSender)
    {
        var willFetchDirect = !blockRemoteContent || allowRemoteOnceForCurrentMessage || allowRemoteForTrustedSender;

        var networkPath = willFetchDirect
            ? "Third-party remote images are requested directly from the remote host over HTTPS; Tapal does not route or proxy traffic through a Tapal server."
            : "Remote image URLs remain blocked on this device; no third-party network connection is opened.";

        var cacheNote = willFetchDirect
            ? "When permitted, remote servers can observe your IP address and client User-Agent, and decoded assets stay in memory/temp cache only for the permitted scope."
            : "Blocked messages keep external tracking URLs inert without creating remote fetch cache entries or leaking device identifiers.";

        const string scopeText =
            "Allow once applies solely to the currently open message view. Allow sender saves a device-local encrypted trust preference for that normalized sender address.";

        var surfaceNote = surface switch
        {
            RemoteContentDisclosureSurface.Reader =>
                "Reader renders local sender-initial badges or explicitly fetched provider contact photos when available; no third-party avatar service is contacted without consent.",
            RemoteContentDisclosureSurface.Composer =>
                "Composer displays truthful local/provider-only contact avatars and warns before inline external image URLs leave your draft.",
            RemoteContentDisclosureSurface.Reply =>
                "Replying keeps quoted external images stripped or inert unless you explicitly choose to load or inline them.",
            RemoteContentDisclosureSurface.Forward =>
                "Forwarding discloses any external image references carried in quoted markup; loading them performs direct third-party fetches without Tapal proxying.",
            RemoteContentDisclosureSurface.Settings =>
                "Settings control device-local default blocking and trusted-sender exceptions; direct requests bypass no network intermediaries because no Tapal proxy exists.",
            _ => string.Empty
        };

        return new RemoteContentDataPathDisclosure(
            surface,
            RemoteContentBlockedByDefault: blockRemoteContent,
            ImpliesTapalProxy: false,
            ClaimsUniversalTrackerProtection: false,
            networkPath,
            cacheNote,
            scopeText,
            surfaceNote);
    }
}
