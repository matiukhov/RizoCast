using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace RizoCast.Source.Host;

/// <summary>
/// Per-machine data-namespace segment (ADR-0066). The host nests its data dir under
/// <c>data/&lt;id&gt;/</c> so config + <c>hardware-map.json</c> + logs are scoped to the machine
/// that produced them. Copying the bundle to another machine yields a DIFFERENT id → host finds
/// nothing → clean first-run instead of trusting a foreign hardware map whose encoder element
/// strings (<c>nv*</c>/<c>qsv*</c>/<c>mf*</c>) wouldn't match this machine's GPUs and would
/// fail-fast only at <c>runtime/start</c>. Best-effort isolation, NOT a security boundary.
/// </summary>
internal static class MachineIdentity
{
    /// <summary>
    /// Returns a filesystem-safe per-machine id. Primary source is the Windows install GUID
    /// (<c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>) — generated at OS install, stable
    /// across reboots and driver changes, distinct per OS install. Falls back to
    /// <see cref="Environment.MachineName"/> when the registry value is unreadable (non-Windows,
    /// locked-down ACL, …). A missing value never throws: the binding degrades to "less unique", it
    /// does not break startup.
    /// </summary>
    public static string DataNamespace()
    {
        var raw = ReadMachineGuid() ?? Environment.MachineName;
        return Sanitize(raw);
    }

    /// <summary>
    /// Reads the install GUID from the registry, or <c>null</c> when not on Windows or the value is
    /// unreadable. Failures are swallowed (returns null) — this is a best-effort namespace input,
    /// never a hard dependency.
    /// </summary>
    private static string? ReadMachineGuid()
    {
        // Guard satisfies CA1416 (the registry API is Windows-only on the base net10.0 TFM) and
        // covers the dev case of building/running on a non-Windows box.
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Hive present but unreadable (ACL/policy) — fall back to the machine name. Non-fatal.
            return null;
        }
    }

    /// <summary>
    /// Collapses anything that is not a safe path-segment character to <c>_</c>. The MachineGuid is
    /// already <c>[0-9a-f-]</c>, but the machine-name fallback may carry spaces or illegal characters.
    /// An empty result (pathological) maps to a fixed sentinel so the data dir is always nameable.
    /// </summary>
    private static string Sanitize(string value)
    {
        var chars = value.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            var ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_';
            if (!ok)
            {
                chars[i] = '_';
            }
        }

        var sanitized = new string(chars);
        return string.IsNullOrEmpty(sanitized) ? "unknown-machine" : sanitized;
    }
}
