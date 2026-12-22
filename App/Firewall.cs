using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.ComponentModel;

namespace PodBridge.App;

/// <summary>
/// HomePods send their timing packets to this PC, so Windows Firewall must allow inbound UDP
/// for this program. Windows usually asks on first run; this covers the case where it did not.
/// </summary>
public static class Firewall
{
    public static string ExePath => Environment.ProcessPath ?? "";

    public static Task<bool> HasRuleAsync() => Task.Run(() =>
    {
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type == null) return true;
            dynamic policy = Activator.CreateInstance(type)!;
            foreach (dynamic rule in policy.Rules)
            {
                string? app = rule.ApplicationName as string;
                if (app != null && string.Equals(app, ExePath, StringComparison.OrdinalIgnoreCase)
                    && rule.Direction == 1 && rule.Action == 1 && rule.Enabled)
                    return true;
            }
            return false;
        }
        catch (Exception)
        {
            return true;   // cannot tell; do not nag
        }
    });

    /// <summary>Adds one program-scoped inbound UDP rule for the local subnet. Shows a UAC prompt.</summary>
    public static async Task<bool> AddRuleAsync()
    {
        string exe = ExePath.Replace("'", "''");
        string command = "New-NetFirewallRule -DisplayName 'PodBridge (HomePod audio, UDP in)' -Direction Inbound " +
                         $"-Action Allow -Protocol UDP -Program '{exe}' -Profile Any -RemoteAddress LocalSubnet | Out-Null";
        try
        {
            return await Task.Run(() =>
            {
                var start = new ProcessStartInfo("powershell.exe")
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add(command);
                using var process = Process.Start(start);
                process?.WaitForExit();
                return process?.ExitCode == 0;
            });
        }
        catch (Win32Exception)
        {
            return false;   // UAC prompt declined
        }
    }
}
