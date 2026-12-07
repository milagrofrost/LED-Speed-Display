using System.Globalization;

namespace LedSpeedDisplay;

/// <summary>
/// Turns stats into text for a 3-digit display. A '.' rides on the digit before it,
/// so "3.96" uses three digits.
/// </summary>
public static class DisplayFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>CPU clock in GHz: "3.96", "10.2".</summary>
    public static string CpuGhz(double mhz) => ThreeDigits(mhz / 1000.0);

    /// <summary>A whole-number percentage, 0 to 100.</summary>
    public static string Percent(double percent)
    {
        if (double.IsNaN(percent)) return "-";
        return Math.Round(Math.Clamp(percent, 0, 100), MidpointRounding.AwayFromZero).ToString("0", Inv);
    }

    /// <summary>Megabits per second: "0.04", "12.5", "940". Anything above 999 shows 999.</summary>
    public static string Mbps(double mbps) => ThreeDigits(mbps);

    /// <summary>Shows as much precision as fits in three digits.</summary>
    public static string ThreeDigits(double value)
    {
        if (double.IsNaN(value)) return "-";
        if (value < 0) value = 0;
        if (Math.Round(value, 2) < 10) return value.ToString("0.00", Inv);
        if (Math.Round(value, 1) < 100) return value.ToString("0.0", Inv);
        if (Math.Round(value) < 1000) return value.ToString("0", Inv);
        return "999";
    }
}
