using System.Management;

namespace LedSpeedDisplay.Service;

/// <summary>Enables and disables a network connection by its name (e.g. "Ethernet"). Only called when the key lock changes.</summary>
internal static class NetworkAdapters
{
    /// <summary>Connection names, including ones that are currently disabled.</summary>
    public static List<string> List()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT NetConnectionID FROM Win32_NetworkAdapter WHERE NetConnectionID IS NOT NULL");
        var names = new List<string>();
        foreach (ManagementObject adapter in searcher.Get())
            using (adapter)
                if (adapter["NetConnectionID"] is string name) names.Add(name);
        names.Sort(StringComparer.CurrentCultureIgnoreCase);
        return names;
    }

    /// <summary>Enables or disables the named connection if it isn't already in that state.</summary>
    public static void SetEnabled(string connectionName, bool enabled, ILogger log)
    {
        string escaped = connectionName.Replace("\\", "\\\\").Replace("'", "\\'");
        using var searcher = new ManagementObjectSearcher(
            $"SELECT NetConnectionID, NetEnabled FROM Win32_NetworkAdapter WHERE NetConnectionID = '{escaped}'");
        bool found = false;
        foreach (ManagementObject adapter in searcher.Get())
        {
            using (adapter)
            {
                found = true;
                if (adapter["NetEnabled"] is bool current && current == enabled) continue;
                var result = adapter.InvokeMethod(enabled ? "Enable" : "Disable", null);
                uint code = result is uint u ? u : 0;
                if (code == 0)
                    log.LogInformation("Network connection {Name} {State}", connectionName, enabled ? "enabled" : "disabled");
                else
                    log.LogWarning("Could not {Action} network connection {Name} (error {Code})",
                        enabled ? "enable" : "disable", connectionName, code);
            }
        }
        if (!found) log.LogWarning("No network connection named {Name}", connectionName);
    }
}
