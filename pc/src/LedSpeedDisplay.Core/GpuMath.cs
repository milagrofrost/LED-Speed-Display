namespace LedSpeedDisplay;

public static class GpuMath
{
    /// <summary>
    /// Works out GPU load from "\GPU Engine(*engtype_3D)\Utilization Percentage" samples, the way
    /// Task Manager does: add up every process's share per GPU, then report the busiest GPU.
    /// Instance names look like "pid_1234_luid_0x00000000_0x0000C9A1_phys_0_eng_0_engtype_3D".
    /// </summary>
    public static double BusiestGpuPercent(IEnumerable<KeyValuePair<string, double>> samples)
    {
        var perGpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in samples)
        {
            if (double.IsNaN(value) || value <= 0) continue;
            string gpu = GpuKey(name);
            perGpu[gpu] = perGpu.GetValueOrDefault(gpu) + value;
        }
        return perGpu.Count == 0 ? 0 : Math.Min(100, perGpu.Values.Max());
    }

    internal static string GpuKey(string instance)
    {
        int luid = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (luid < 0) return "";
        int phys = instance.IndexOf("_phys_", luid, StringComparison.OrdinalIgnoreCase);
        return phys < 0 ? instance[luid..] : instance[luid..phys];
    }
}
