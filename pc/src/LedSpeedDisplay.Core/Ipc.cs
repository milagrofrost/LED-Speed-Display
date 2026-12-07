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
}

public sealed class IpcRequest
{
    public string Type { get; set; } = IpcRequestType.Status;
    public AppConfig? Config { get; set; }
}

public sealed class IpcResponse
{
    public string? Error { get; set; }
    public ServiceStatus? Status { get; set; }
    public List<string>? Items { get; set; }
}

public sealed class ServiceStatus
{
    public bool Connected { get; set; }
    public string? Port { get; set; }
    public string? FirmwareVersion { get; set; }
    public StatMode? Mode { get; set; }
    public bool Turbo { get; set; }
    public bool Locked { get; set; }
    public string? LastValue { get; set; }
    public string? ActivePowerPlan { get; set; }
    public string? LastProblem { get; set; }
    public AppConfig Config { get; set; } = new();

    public ServiceStatus Clone() => (ServiceStatus)MemberwiseClone();
}
