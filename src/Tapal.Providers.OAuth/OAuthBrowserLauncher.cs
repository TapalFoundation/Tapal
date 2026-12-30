using System.Diagnostics;

namespace Tapal.Providers.OAuth;

public interface IOAuthBrowserLauncher
{
    Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken);
}

public sealed class SystemOAuthBrowserLauncher : IOAuthBrowserLauncher
{
    public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        cancellationToken.ThrowIfCancellationRequested();
        if (MobileOAuthAdmission.IsUnavailable)
        {
            throw new OAuthConfigurationException(MobileOAuthAdmission.UnavailableMessage);
        }

        ProcessStartInfo startInfo;
        if (OperatingSystem.IsMacOS())
        {
            startInfo = new ProcessStartInfo("open")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(authorizationUri.AbsoluteUri);
        }
        else if (OperatingSystem.IsWindows())
        {
            startInfo = new ProcessStartInfo(authorizationUri.AbsoluteUri)
            {
                UseShellExecute = true
            };
        }
        else
        {
            startInfo = new ProcessStartInfo("xdg-open")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(authorizationUri.AbsoluteUri);
        }

        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("The secure sign-in browser could not be opened.");
        return Task.CompletedTask;
    }
}
