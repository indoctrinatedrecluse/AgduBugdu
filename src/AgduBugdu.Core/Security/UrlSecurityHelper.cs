using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgduBugdu.Core.Security;

/// <summary>
/// Validates external URLs and launches the system browser only for safe HTTPS targets.
/// </summary>
public static class UrlSecurityHelper
{
    /// <summary>
    /// Returns true only when <paramref name="url"/> is a well-formed absolute HTTPS URI.
    /// </summary>
    public static bool IsSafeHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Opens an HTTPS URL in the OS default browser without shell injection.
    /// Returns false if validation fails or launch fails.
    /// </summary>
    public static bool TryOpenHttpsUrl(string? url)
    {
        if (!IsSafeHttpsUrl(url))
            return false;

        string normalized = url!.Trim();
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = normalized,
                    UseShellExecute = true
                });
                return true;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var psi = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false };
                psi.ArgumentList.Add(normalized);
                Process.Start(psi);
                return true;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                psi.ArgumentList.Add(normalized);
                Process.Start(psi);
                return true;
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[UrlSecurityHelper] Failed to open URL '{normalized}': {ex.Message}");
        }

        return false;
    }
}
