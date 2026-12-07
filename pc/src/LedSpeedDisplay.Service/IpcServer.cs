using System.IO.Pipes;
using System.IO.Ports;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace LedSpeedDisplay.Service;

/// <summary>
/// Answers the tray app over a local named pipe. Signed-in users can read status and change
/// settings; the pipe isn't reachable from the network.
/// </summary>
internal sealed class IpcServer : BackgroundService
{
    private readonly Worker _worker;
    private readonly BoardManager _boards;
    private readonly ILogger<IpcServer> _log;

    public IpcServer(Worker worker, BoardManager boards, ILogger<IpcServer> log)
    {
        _worker = worker;
        _boards = boards;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(Ipc.PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, Security());
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Pipe server error");
                await Task.Delay(1000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(pipe, ct), ct);
        }
    }

    private static PipeSecurity Security()
    {
        var security = new PipeSecurity();
        // Block network logons outright; only this machine's users may talk to the service.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // Whoever runs the service (SYSTEM normally, you when testing from a console) must be
        // able to create further instances of the pipe for the next client.
        if (WindowsIdentity.GetCurrent().User is SecurityIdentifier self)
            security.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));  // a deep board scan can take a while

            string? line = await reader.ReadLineAsync(timeout.Token);
            if (line is null) return;
            var request = Ipc.Deserialize<IpcRequest>(line) ?? new IpcRequest();
            var response = request.Type switch
            {
                IpcRequestType.TestWled => await TestWledAsync(),
                IpcRequestType.ListBoards => await GuardAsync(async () => new IpcResponse
                {
                    Boards = await _boards.ListAsync(request.Deep, timeout.Token),
                    BundledFirmware = _boards.BundledFirmware,
                }),
                IpcRequestType.IdentifyBoard when request.Port is not null =>
                    await GuardAsync(async () => new IpcResponse { Error = await _boards.IdentifyAsync(request.Port, timeout.Token) }),
                IpcRequestType.FlashBoard when request.Port is not null => new IpcResponse { Error = _boards.StartFlash(request.Port) },
                IpcRequestType.FlashStatus => new IpcResponse { Flash = _boards.FlashStatus(), BundledFirmware = _boards.BundledFirmware },
                _ => Handle(request),
            };
            await writer.WriteLineAsync(Ipc.Serialize(response).AsMemory(), timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _log.LogDebug("Tray request failed: {Message}", ex.Message);
        }
    }

    private async Task<IpcResponse> GuardAsync(Func<Task<IpcResponse>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Board request failed");
            return new IpcResponse { Error = ex.Message };
        }
    }

    private async Task<IpcResponse> TestWledAsync()
    {
        var config = _worker.GetStatus().Config;
        if (config.WledAddress is not string address) return new IpcResponse { Error = "Set the WLED address first." };
        if (config.WledTurboOnPreset is not int preset) return new IpcResponse { Error = "Set the TURBO-on preset first." };
        return new IpcResponse { Error = await WledClient.SendAsync(address, preset, _log) };
    }

    private IpcResponse Handle(IpcRequest request)
    {
        try
        {
            switch (request.Type)
            {
                case IpcRequestType.Status:
                    var status = _worker.GetStatus();
                    status.ActivePowerPlan = PowerPlans.ActiveName();
                    return new IpcResponse { Status = status };
                case IpcRequestType.SetConfig when request.Config is not null:
                    _worker.RequestConfig(request.Config);
                    return new IpcResponse();
                case IpcRequestType.ListPowerPlans:
                    return new IpcResponse { Items = PowerPlans.List().Select(p => p.Name).ToList() };
                case IpcRequestType.ListNetworkAdapters:
                    return new IpcResponse { Items = NetworkAdapters.List() };
                case IpcRequestType.ListPorts:
                    return new IpcResponse { Items = SerialPort.GetPortNames().Distinct().Order().ToList() };
                default:
                    return new IpcResponse { Error = "Unknown request: " + request.Type };
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Handling {Type} failed", request.Type);
            return new IpcResponse { Error = ex.Message };
        }
    }
}
