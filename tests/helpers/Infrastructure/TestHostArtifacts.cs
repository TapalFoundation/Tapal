// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;

namespace Tapal.Tests.Shared;

internal enum TestHostArtifact { ReplayCrashHost, DesktopApp }

/// <summary>Finds the one evaluated project output supplied by the matching integration build.</summary>
/// <remarks>Location data only; no native/provider/source admission or runtime build is performed.</remarks>
internal static class TestHostArtifacts
{
    internal static string Require(TestHostArtifact artifact)
    {
        var name = artifact switch
        {
            TestHostArtifact.ReplayCrashHost => "tapal-test-artifact-replay.path",
            TestHostArtifact.DesktopApp => "tapal-test-artifact-desktop.path",
            _ => throw new ArgumentOutOfRangeException(nameof(artifact))
        };
        var sidecar = Path.Combine(AppContext.BaseDirectory, name);
        try
        {
            var info = new FileInfo(sidecar);
            if (!info.Exists || info.Length is <= 0 or > 32768)
                throw Unavailable(artifact, sidecar);
            using var reader = new StreamReader(sidecar, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var path = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(path) || reader.ReadLine() is not null ||
                !Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw Unavailable(artifact, sidecar);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Cannot read the evaluated {artifact} test artifact at {sidecar}. Rebuild the matching integration project before a no-build run.", error);
        }
    }

    private static InvalidOperationException Unavailable(TestHostArtifact artifact, string sidecar) =>
        new($"The evaluated {artifact} test artifact is absent or unusable at {sidecar}. Build the matching integration project/configuration/RID/scope first; stale output folders are not searched.");
}
