namespace LedSpeedDisplay.Service;

/// <summary>
/// Display setup: lists the boards plugged in, makes one blink, and installs the bundled firmware.
/// All port access goes through <see cref="PortGate"/>, and a board the display loop is using is
/// released through <see cref="Worker.HoldAsync"/> first, so nothing ever fights over a port.
/// </summary>
internal sealed class BoardManager
{
    private readonly Worker _worker;
    private readonly PortGate _gate;
    private readonly ILogger<BoardManager> _log;
    private readonly object _flashLock = new();
    private FlashProgress _flash = new();
    private Task? _flashTask;

    public BoardManager(Worker worker, PortGate gate, ILogger<BoardManager> log)
    {
        _worker = worker;
        _gate = gate;
        _log = log;
    }

    public FirmwareInfo? BundledFirmware => FirmwareBundle.Load()?.Info;

    public FlashProgress FlashStatus()
    {
        lock (_flashLock) return new FlashProgress { State = _flash.State, Port = _flash.Port, Percent = _flash.Percent, Message = _flash.Message };
    }

    private bool Flashing
    {
        get { lock (_flashLock) return _flash.State == FlashState.Running; }
    }

    /// <summary>
    /// Lists every COM port. Boards running the display firmware report their chip ID without being
    /// disturbed. With <paramref name="deep"/>, other ESP32 boards are asked through their boot loader,
    /// which restarts them.
    /// </summary>
    public async Task<List<BoardInfo>> ListAsync(bool deep, CancellationToken ct)
    {
        if (Flashing) throw new InvalidOperationException("Firmware is being installed; try again when it's done.");
        var status = _worker.GetStatus();
        var ports = SerialPorts.List();
        var boards = ports.Select(p => new BoardInfo
        {
            Port = p.Port,
            Description = p.Description,
            UsbSerial = p.UsbSerial,
            LikelyEsp32 = p.LikelyEsp32,
        }).ToList();

        using (await _gate.EnterAsync(ct))
        {
            await Task.WhenAll(boards.Select(async board =>
            {
                if (status.Connected && string.Equals(board.Port, status.Port, StringComparison.OrdinalIgnoreCase))
                {
                    board.IsActiveDisplay = true;
                    board.ChipId = status.ChipId;
                    board.FirmwareVersion = status.FirmwareVersion;
                    return;
                }
                if (!board.LikelyEsp32) return;  // leave other serial devices (printers, modems...) alone

                var hello = await DeviceLink.ProbeAsync(board.Port, _log, ct);
                if (hello is not null)
                {
                    board.ChipId = hello.Id;
                    board.FirmwareVersion = hello.Version;
                    return;
                }
                if (!deep)
                {
                    board.Note = "Not running the display firmware";
                    return;
                }
                var result = await Esptool.ReadMacAsync(board.Port, ct);
                if (result.ExitCode == 0 && result.ChipId is not null)
                {
                    board.ChipId = result.ChipId;
                    board.ChipModel = result.ChipModel;
                    board.Note = "ESP32 without the display firmware";
                }
                else
                {
                    board.Note = "No answer (in use by another program, or not an ESP32)";
                }
            }));
        }

        string? chosen = status.Config.DeviceId;
        foreach (var board in boards)
            board.IsChosenDisplay = chosen is not null && board.ChipId == chosen;
        return boards;
    }

    /// <summary>Makes the display on this port blink "Id" for 5 seconds.</summary>
    public async Task<string?> IdentifyAsync(string port, CancellationToken ct)
    {
        if (Flashing) return "Firmware is being installed; try again when it's done.";
        var status = _worker.GetStatus();
        if (status.Connected && string.Equals(port, status.Port, StringComparison.OrdinalIgnoreCase))
            return _worker.IdentifyActive() ? null : "The display just disconnected.";

        using (await _gate.EnterAsync(ct))
        {
            var hello = await DeviceLink.ProbeAsync(port, _log, ct);
            if (hello is null) return "That board isn't running the display firmware yet, so it can't blink. Install the firmware first.";
            if (!Version.TryParse(hello.Version, out var v) || v < new Version(2, 1))
                return $"That display runs firmware {hello.Version}, which can't blink. Install the new firmware first.";
            using var probe = new System.IO.Ports.SerialPort(port, Protocol.BaudRate) { DtrEnable = false, RtsEnable = false };
            probe.Open();
            probe.Write(Protocol.Identify + "\n");
            await Task.Delay(100, ct);
        }
        return null;
    }

    /// <summary>Starts installing the bundled firmware on the board at <paramref name="port"/>. Progress via <see cref="FlashStatus"/>.</summary>
    public string? StartFlash(string port)
    {
        var bundle = FirmwareBundle.Load();
        if (bundle is null) return "The display firmware isn't installed next to the service. Re-run install.ps1.";
        if (Esptool.FindExe() is null) return "esptool.exe isn't installed next to the service. Re-run install.ps1.";
        if (!SerialPorts.List().Any(p => string.Equals(p.Port, port, StringComparison.OrdinalIgnoreCase)))
            return $"{port} isn't there any more. Refresh the list.";

        lock (_flashLock)
        {
            if (_flash.State == FlashState.Running) return "Firmware is already being installed.";
            _flash = new FlashProgress { State = FlashState.Running, Port = port, Message = "Starting..." };
            _flashTask = Task.Run(() => FlashAsync(port, bundle.Value.Info, bundle.Value.Image));
        }
        return null;
    }

    private void Report(int? percent = null, string? message = null, string? state = null)
    {
        lock (_flashLock)
        {
            if (percent is int p) _flash.Percent = p;
            if (message is not null) _flash.Message = message;
            if (state is not null) _flash.State = state;
        }
    }

    private async Task FlashAsync(string port, FirmwareInfo info, string image)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (!FirmwareBundle.Verify(info, image))
            {
                Report(message: "The firmware file is damaged (checksum mismatch). Re-run install.ps1.", state: FlashState.Failed);
                return;
            }

            var status = _worker.GetStatus();
            if (status.Connected && string.Equals(port, status.Port, StringComparison.OrdinalIgnoreCase))
            {
                Report(message: "Disconnecting the display...");
                await _worker.HoldAsync(done.Task).WaitAsync(TimeSpan.FromSeconds(15));
            }

            using (await _gate.EnterAsync(CancellationToken.None))
            {
                Report(message: $"Installing firmware {info.Version} on {port}...");
                _log.LogInformation("Flashing firmware {Version} to {Port}", info.Version, port);
                var result = await Esptool.FlashAsync(port, info.Chip, image,
                    p => Report(percent: p, message: $"Installing firmware {info.Version}: {p}%"), CancellationToken.None);

                if (result.ExitCode != 0)
                {
                    _log.LogWarning("Flashing {Port} failed: {Problem}\n    esptool said:\n    {Output}", port, result.Problem,
                        string.Join("\n    ", result.Lines));
                    Report(message: FriendlyFailure(result.Problem), state: FlashState.Failed);
                    return;
                }

                // The board restarts into the new firmware. Make it the display, by its chip ID.
                if (result.ChipId is string id)
                {
                    var config = _worker.GetStatus().Config;
                    config.DeviceId = id;
                    _worker.RequestConfig(config);
                }
                _log.LogInformation("Firmware {Version} installed on {Port} (chip {Id})", info.Version, port, result.ChipId);
                Report(percent: 100, message: $"Firmware {info.Version} installed. The display restarts and reconnects in a few seconds.",
                       state: FlashState.Succeeded);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Flashing {Port} failed", port);
            Report(message: ex.Message, state: FlashState.Failed);
        }
        finally
        {
            done.TrySetResult();
            _worker.RetryNow();
        }
    }

    private static string FriendlyFailure(string problem)
    {
        if (problem.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase) ||
            problem.Contains("No serial data", StringComparison.OrdinalIgnoreCase) ||
            problem.Contains("Wrong boot mode", StringComparison.OrdinalIgnoreCase))
            return "Couldn't get the board into its boot loader. Hold its BOOT button, click Install again, and let go when the progress starts. (" + problem + ")";
        if (problem.Contains("could not open port", StringComparison.OrdinalIgnoreCase) ||
            problem.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
            problem.Contains("PermissionError", StringComparison.OrdinalIgnoreCase))
            return "The port is in use by another program (a serial monitor, Arduino IDE...). Close it and try again.";
        return "Installing the firmware failed: " + problem;
    }
}
