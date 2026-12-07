using System.Runtime.InteropServices;

namespace LedSpeedDisplay.Service;

/// <summary>Lists and switches Windows power plans through powrprof.dll (no powercfg or WMI polling).</summary>
internal static partial class PowerPlans
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid UltimatePerformance = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    public static List<(Guid Id, string Name)> List()
    {
        var plans = new List<(Guid, string)>();
        var buffer = new byte[16];
        for (uint index = 0; ; index++)
        {
            uint size = (uint)buffer.Length;
            if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, index, buffer, ref size) != 0) break;
            var id = new Guid(buffer);
            plans.Add((id, FriendlyName(id) ?? id.ToString()));
        }
        return plans;
    }

    public static Guid? Active()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0) return null;
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { LocalFree(ptr); }
    }

    public static string? ActiveName() => Active() is Guid id ? FriendlyName(id) : null;

    /// <summary>
    /// Finds a plan by name. For the TURBO plan, falls back to Ultimate/High performance;
    /// for the normal plan, falls back to Balanced. Returns null if nothing suitable exists.
    /// </summary>
    public static (Guid Id, string Name)? Resolve(string name, bool forTurbo)
    {
        var plans = List();
        foreach (var plan in plans)
            if (string.Equals(plan.Name, name, StringComparison.OrdinalIgnoreCase)) return plan;

        Guid[] fallbacks = forTurbo ? [UltimatePerformance, HighPerformance] : [Balanced];
        foreach (var id in fallbacks)
            foreach (var plan in plans)
                if (plan.Id == id) return plan;
        return null;
    }

    /// <summary>Activates the plan if it isn't already active. Returns the plan name, or null if not found.</summary>
    public static string? Activate(string name, bool forTurbo, ILogger log)
    {
        var plan = Resolve(name, forTurbo);
        if (plan is null)
        {
            log.LogWarning("No power plan named {Name} and no fallback plan available", name);
            return null;
        }
        if (Active() == plan.Value.Id) return plan.Value.Name;

        var id = plan.Value.Id;
        uint result = PowerSetActiveScheme(IntPtr.Zero, ref id);
        if (result != 0)
        {
            log.LogWarning("Switching to power plan {Name} failed with error {Error}", plan.Value.Name, result);
            return null;
        }
        log.LogInformation("Power plan set to {Name}", plan.Value.Name);
        return plan.Value.Name;
    }

    private static string? FriendlyName(Guid id)
    {
        uint size = 0;
        if (PowerReadFriendlyName(IntPtr.Zero, ref id, IntPtr.Zero, IntPtr.Zero, null, ref size) != 0 || size == 0) return null;
        var buffer = new byte[size];
        if (PowerReadFriendlyName(IntPtr.Zero, ref id, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0) return null;
        return System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    private const uint ACCESS_SCHEME = 16;

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupGuid,
        uint accessFlags, uint index, [Out] byte[] buffer, ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupGuid,
        IntPtr settingGuid, [Out] byte[]? buffer, ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSetActiveScheme(IntPtr rootPowerKey, ref Guid schemeGuid);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr mem);
}
