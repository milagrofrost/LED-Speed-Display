using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LedSpeedDisplay;

/// <summary>
/// The tray app talks to the service over a local named pipe, one JSON object per line.
/// </summary>
public static class Ipc
{
    public const string PipeName = "LedSpeedDisplay";

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, ConfigStore.Json).ReplaceLineEndings("");

    public static T? Deserialize<T>(string line) => JsonSerializer.Deserialize<T>(line, ConfigStore.Json);

    /// <summary>Sends one request and waits for the reply. Throws if the service isn't running.</summary>
    public static async Task<IpcResponse> SendAsync(IpcRequest request, int timeoutMs = 2000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cts.Token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(Serialize(request).AsMemory(), cts.Token);
        string? line = await reader.ReadLineAsync(cts.Token);
        return (line is null ? null : Deserialize<IpcResponse>(line))
            ?? new IpcResponse { Error = "No reply from the service." };
    }
}

public static class IpcRequestType
{
    public const string Status = "status";
    public const string SetConfig = "setConfig";
    public const string ListPowerPlans = "listPowerPlans";
    public const string ListNetworkAdapters = "listNetworkAdapters";
    public const string ListPorts = "listPorts";
    public const string TestWled = "testWled";
    public const string ListBoards = "listBoards";
    public const string IdentifyBoard = "identifyBoard";
    public const string FlashBoard = "flashBoard";
    public const string FlashStatus = "flashStatus";
}

public sealed class IpcRequest
{
    public string Type { get; set; } = IpcRequestType.Status;
    public AppConfig? Config { get; set; }

    /// <summary>For board requests: the COM port the board is on.</summary>
    public string? Port { get; set; }

    /// <summary>For listBoards: also ask unknown ESP32s for their chip ID. This restarts them.</summary>
    public bool Deep { get; set; }
}

public sealed class IpcResponse
{
    public string? Error { get; set; }
    public ServiceStatus? Status { get; set; }
    public List<string>? Items { get; set; }
    public List<BoardInfo>? Boards { get; set; }
    public FlashProgress? Flash { get; set; }
    public FirmwareInfo? BundledFirmware { get; set; }
}

/// <summary>One USB serial device, as shown in the tray's Display setup.</summary>
public sealed class BoardInfo
{
    public string Port { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>The USB-serial chip's own serial number, when it has one (CP210x and FTDI do, CH340 usually doesn't).</summary>
    public string? UsbSerial { get; set; }

    /// <summary>Looks like an ESP32 board, going by its USB-serial chip.</summary>
    public bool LikelyEsp32 { get; set; }

    /// <summary>Chip ID (factory MAC), if known.</summary>
    public string? ChipId { get; set; }

    /// <summary>Chip model from esptool, e.g. "ESP32-D0WD-V3", after a deep scan.</summary>
    public string? ChipModel { get; set; }

    /// <summary>LED Speed Display firmware version, if it's running it.</summary>
    public string? FirmwareVersion { get; set; }

    /// <summary>This is the display the service is using right now.</summary>
    public bool IsActiveDisplay { get; set; }

    /// <summary>This is the display the service is set to use (DeviceId).</summary>
    public bool IsChosenDisplay { get; set; }

    /// <summary>Short explanation when something's off, e.g. "in use by another program".</summary>
    public string? Note { get; set; }
}

public sealed class FlashProgress
{
    public string State { get; set; } = FlashState.Idle;
    public string? Port { get; set; }
    public int Percent { get; set; }
    public string? Message { get; set; }
}

public static class FlashState
{
    public const string Idle = "idle";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
}

/// <summary>firmware.json, shipped next to the firmware image.</summary>
public sealed class FirmwareInfo
{
    public string Version { get; set; } = "";
    public string Chip { get; set; } = "esp32";
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class ServiceStatus
{
    public bool Connected { get; set; }
    public string? Port { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? ChipId { get; set; }
    public StatMode? Mode { get; set; }
    public bool Turbo { get; set; }
    public bool Locked { get; set; }
    public string? LastValue { get; set; }
    public string? ActivePowerPlan { get; set; }
    public string? LastProblem { get; set; }
    public AppConfig Config { get; set; } = new();

    public ServiceStatus Clone() => (ServiceStatus)MemberwiseClone();
}
