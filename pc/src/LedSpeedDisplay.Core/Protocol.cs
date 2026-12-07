namespace LedSpeedDisplay;

/// <summary>Which stat the display is showing. Chosen on the device with the mode button.</summary>
public enum StatMode { Cpu, Gpu, Net, Ram }

/// <summary>A line the ESP32 sent us.</summary>
public abstract record DeviceMessage;
public sealed record HelloMessage(string Version) : DeviceMessage;
public sealed record TurboMessage(bool On) : DeviceMessage;
public sealed record LockMessage(bool Locked) : DeviceMessage;
public sealed record ModeMessage(StatMode Mode) : DeviceMessage;
public sealed record PongMessage : DeviceMessage;
public sealed record ErrorMessage(string Line) : DeviceMessage;

/// <summary>
/// The serial line protocol shared with firmware/src/main.cpp. One command per line.
/// </summary>
public static class Protocol
{
    public const int BaudRate = 115200;
    public const string DeviceId = "LSD";

    public const string Hello = "HELLO";
    public const string Ping = "PING";

    public static string Value(string text) => "VAL " + text;

    public static string Brightness(int level) => "BRI " + Math.Clamp(level, 0, 15);

    /// <summary>Parses one line from the device. Returns null for anything we don't recognise.</summary>
    public static DeviceMessage? Parse(string line)
    {
        line = line.Trim();
        if (line.Length == 0) return null;

        int space = line.IndexOf(' ');
        string word = space < 0 ? line : line[..space];
        string arg = space < 0 ? "" : line[(space + 1)..].Trim();

        switch (word)
        {
            case "HELLO":
                // "HELLO LSD 2.0"
                var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 1 && parts[0] == DeviceId)
                    return new HelloMessage(parts.Length > 1 ? parts[1] : "");
                return null;
            case "TURBO":
                return ParseFlag(arg) is bool on ? new TurboMessage(on) : null;
            case "LOCK":
                return ParseFlag(arg) is bool locked ? new LockMessage(locked) : null;
            case "MODE":
                return ParseMode(arg) is StatMode mode ? new ModeMessage(mode) : null;
            case "PONG":
                return new PongMessage();
            case "ERR":
                return new ErrorMessage(arg);
            default:
                return null;
        }
    }

    public static StatMode? ParseMode(string text) => text.ToUpperInvariant() switch
    {
        "CPU" => StatMode.Cpu,
        "GPU" => StatMode.Gpu,
        "NET" => StatMode.Net,
        "RAM" => StatMode.Ram,
        _ => null,
    };

    private static bool? ParseFlag(string text) => text switch
    {
        "1" => true,
        "0" => false,
        _ => null,
    };
}
