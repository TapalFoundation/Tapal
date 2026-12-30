using System.Text;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class DesktopSecretReadTests
{
    [Theory]
    [InlineData(false, -25300)]
    [InlineData(true, 1168)]
    public async Task Read_returns_null_only_for_the_platform_item_not_found(bool windows, int status)
    {
        var store = CreateStore(windows, () => new DesktopSecretLookupResult(status, null));

        Assert.Null(await store.ReadAsync("private-key", CancellationToken.None));
    }

    [Theory]
    [InlineData(false, -25291)] // Keychain unavailable.
    [InlineData(false, -25293)] // Authentication failed.
    [InlineData(false, -25294)] // Missing keychain is not a missing item.
    [InlineData(false, -25308)] // Interaction not allowed (for example, locked).
    [InlineData(false, -128)] // User cancelled native interaction.
    [InlineData(false, -36)] // I/O error.
    [InlineData(false, 1168)] // Windows' missing code must not apply to macOS.
    [InlineData(true, 5)] // Access denied.
    [InlineData(true, 1312)] // No such logon session.
    [InlineData(true, 1004)] // Invalid flags.
    [InlineData(true, -25300)] // macOS's missing code must not apply to Windows.
    [InlineData(true, 0)] // A failed native call without an error still has no payload.
    public async Task Read_failure_is_not_reported_as_missing_and_does_not_expose_identity(
        bool windows, int status)
    {
        var store = CreateStore(windows, () => new DesktopSecretLookupResult(status, null));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ReadAsync("private-key", CancellationToken.None));

        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), exception.Message);
        Assert.DoesNotContain("private-key", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-service", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "synthetic café 🔑")]
    [InlineData(true, "synthetic café 🔑")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    public async Task Read_decodes_native_success_and_clears_the_owned_copy(bool windows, string secret)
    {
        var bytes = (windows ? Encoding.Unicode : Encoding.UTF8).GetBytes(secret);
        var calls = 0;
        var store = CreateStore(windows, () =>
        {
            calls++;
            return new DesktopSecretLookupResult(0, bytes);
        });

        Assert.Equal(secret, await store.ReadAsync("private-key", CancellationToken.None));
        Assert.Equal(1, calls);
        Assert.All(bytes, value => Assert.Equal((byte)0, value));
    }

    [Theory]
    [InlineData(false, -25300)]
    [InlineData(false, -25291)]
    [InlineData(true, 1168)]
    [InlineData(true, 5)]
    public async Task Read_clears_any_owned_buffer_even_when_lookup_reports_absence_or_failure(
        bool windows, int status)
    {
        var bytes = Encoding.UTF8.GetBytes("synthetic partial result");
        var store = CreateStore(windows, () => new DesktopSecretLookupResult(status, bytes));

        if (status is -25300 or 1168)
        {
            Assert.Null(await store.ReadAsync("private-key", CancellationToken.None));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.ReadAsync("private-key", CancellationToken.None));
        }

        Assert.All(bytes, value => Assert.Equal((byte)0, value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_read_never_invokes_the_native_lookup(bool windows)
    {
        var calls = 0;
        var store = CreateStore(windows, () =>
        {
            calls++;
            throw new InvalidOperationException("Lookup must not execute.");
        });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.ReadAsync("private-key", cancellation.Token));
        Assert.Equal(0, calls);
    }

    private static ISecretStore CreateStore(bool windows, Func<DesktopSecretLookupResult> lookup)
    {
        if (windows)
        {
            return new WindowsCredentialManagerSecretStore("private-service", target =>
            {
                Assert.Equal("private-service/private-key", target);
                return lookup();
            });
        }

        return new MacOSKeychainSecretStore("private-service", (service, name) =>
        {
            Assert.Equal("private-service", service);
            Assert.Equal("private-key", name);
            return lookup();
        });
    }
}
