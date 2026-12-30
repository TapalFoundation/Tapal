namespace Tapal.UnitTests;

public sealed class TrimCompatibilityContractTests
{
    [Fact]
    public void Global_warning_gate_does_not_exempt_trim_or_native_packaging_diagnostics()
    {
        var repositoryRoot = FindRepositoryRoot();
        var buildProperties = File.ReadAllText(Path.Combine(repositoryRoot, "Directory.Build.props"));

        Assert.DoesNotContain("IL2026", buildProperties, StringComparison.Ordinal);
        Assert.DoesNotContain("IL2045", buildProperties, StringComparison.Ordinal);
        Assert.DoesNotContain("IL2104", buildProperties, StringComparison.Ordinal);
        Assert.DoesNotContain("XA0141", buildProperties, StringComparison.Ordinal);
    }

    [Fact]
    public void Ios_release_excludes_developer_assemblies_and_preserves_only_runtime_reflection_dependencies()
    {
        var repositoryRoot = FindRepositoryRoot();
        var iosProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj"));
        var appleWorkflow = File.ReadAllText(
            Path.Combine(repositoryRoot, ".github/workflows/apple-ci.yml"));
        var diagnosticGate = File.ReadAllText(
            Path.Combine(repositoryRoot, "scripts/check-ios-trim-diagnostics.sh"));

        Assert.Contains(
            "Name=\"PreserveReflectionDependentAssemblies\"",
            iosProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "AfterTargets=\"_ComputeManagedAssemblyToLink\"",
            iosProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "<TrimmerRootAssembly Include=\"System.Net.Http.Json\" />",
            iosProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "'%(ManagedAssemblyToLink.Filename)' == 'Avalonia.DesignerSupport'",
            iosProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "'%(ManagedAssemblyToLink.Filename)' == 'Avalonia.Diagnostics'",
            iosProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "'%(ManagedAssemblyToLink.Filename)' == 'BouncyCastle.Cryptography'",
            iosProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "'%(ManagedAssemblyToLink.Filename)' == 'Microsoft.Data.Sqlite'",
            iosProject,
            StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(iosProject, "Remove=\"@(ManagedAssemblyToLink)\""));
        Assert.Equal(2, CountOccurrences(iosProject, "TrimMode=\"copy\""));
        Assert.DoesNotContain("<ManagedAssemblyToLink\n        Include=", iosProject, StringComparison.Ordinal);
        Assert.Contains(
            "<WarningsNotAsErrors>$(WarningsNotAsErrors);IL2104</WarningsNotAsErrors>",
            iosProject,
            StringComparison.Ordinal);
        Assert.DoesNotContain("SuppressTrimAnalysisWarnings", iosProject, StringComparison.Ordinal);
        Assert.DoesNotContain("<NoWarn>", iosProject, StringComparison.Ordinal);
        Assert.Contains(
            "bash scripts/check-ios-trim-diagnostics.sh \"$log\"",
            appleWorkflow,
            StringComparison.Ordinal);
        Assert.Contains("BouncyCastle.Cryptography", diagnosticGate, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Data.Sqlite", diagnosticGate, StringComparison.Ordinal);
        Assert.Contains("the build emitted an unapproved linker diagnostic", diagnosticGate, StringComparison.Ordinal);
    }

    [Fact]
    public void OAuth_build_configuration_rejects_values_that_cannot_be_safe_CSharp_literals()
    {
        var repositoryRoot = FindRepositoryRoot();
        var oauthProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Providers.OAuth/Tapal.Providers.OAuth.csproj"));

        Assert.Equal(3, CountOccurrences(oauthProject, "^[A-Za-z0-9._-]+$"));
        Assert.Contains("TapalGmailOAuthClientId contains unsupported characters.", oauthProject, StringComparison.Ordinal);
        Assert.Contains("TapalMicrosoftOAuthClientId contains unsupported characters.", oauthProject, StringComparison.Ordinal);
        Assert.Contains("TapalMicrosoftOAuthTenant contains unsupported characters.", oauthProject, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string value, string searchValue)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(searchValue, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += searchValue.Length;
        }

        return count;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Tapal repository root was not found.");
    }
}
