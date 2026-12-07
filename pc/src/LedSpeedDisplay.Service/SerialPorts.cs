using System.IO.Ports;
using System.Management;

namespace LedSpeedDisplay.Service;

/// <summary>A COM port and what Windows knows about the USB device behind it.</summary>
internal sealed record SerialPortInfo(string Port, string? Description, string? UsbSerial, bool LikelyEsp32);

internal static class SerialPorts
{
    // USB-serial chips found on ESP32 boards: Silicon Labs CP210x, WCH CH340/CH9102,
    // FTDI, and the ESP32-S2/S3/C3 built-in USB.
    private static readonly string[] Esp32UsbVendors = ["VID_10C4", "VID_1A86", "VID_0403", "VID_303A"];

    /// <summary>Every COM port, sorted by number, with USB details where Windows has them.</summary>
    public static List<SerialPortInfo> List()
    {
        var byPort = new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'");
            foreach (ManagementObject device in searcher.Get())
            {
                using (device)
                {
                    string name = device["Name"] as string ?? "";
                    string id = device["PNPDeviceID"] as string ?? "";
                    int start = name.LastIndexOf("(COM", StringComparison.OrdinalIgnoreCase);
                    int end = start < 0 ? -1 : name.IndexOf(')', start);
                    if (end <= start) continue;
                    string port = name[(start + 1)..end];
                    string description = name[..start].Trim();
                    bool esp = Esp32UsbVendors.Any(v => id.Contains(v, StringComparison.OrdinalIgnoreCase));
                    byPort[port] = new SerialPortInfo(port, description, UsbSerialFrom(id), esp);
                }
            }
        }
        catch (ManagementException) { /* fall back to bare port names */ }

        foreach (string port in SerialPort.GetPortNames())
            byPort.TryAdd(port, new SerialPortInfo(port, null, null, false));

        return byPort.Values.OrderBy(p => PortNumber(p.Port)).ThenBy(p => p.Port).ToList();
    }

    /// <summary>
    /// "USB\VID_10C4&amp;PID_EA60\02A8B5NR" -> "02A8B5NR". Windows makes up an ID containing '&amp;'
    /// for chips without a serial number, so those return null.
    /// </summary>
    internal static string? UsbSerialFrom(string pnpDeviceId)
    {
        if (!pnpDeviceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) return null;
        string last = pnpDeviceId[(pnpDeviceId.LastIndexOf('\\') + 1)..];
        return last.Length == 0 || last.Contains('&') ? null : last;
    }

    private static int PortNumber(string port) =>
        port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(port[3..], out int n) ? n : int.MaxValue;
}
