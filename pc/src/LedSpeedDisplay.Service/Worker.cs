using System.Threading.Channels;

namespace LedSpeedDisplay.Service;

/// <summary>
/// The service's main loop. Everything that changes state runs on this one loop: device
/// messages, config changes from the tray, and the once-a-second stat update. So there is
/// no locking beyond the status snapshot the tray reads.
/// </summary>
internal sealed class Worker : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<Worker> _log;
    private readonly PortGate _gate;
    private readonly Channel<object> _inbox = Channel.CreateUnbounded<object>();
    private readonly object _statusLock = new();
    private ServiceStatus _status = new();

    private AppConfig _config = ConfigStore.Load();
    private bool? _appliedTurbo;
    private bool? _deviceTurbo;  // last TURBO state the device reported this session
    private bool? _appliedLock;
    private string? _lockedAdapter;  // adapter we disabled, so we can re-enable it if the setting changes

    private Task? _hold;  // while set, stay off the serial port (a flash is using it)

    public Worker(ILogger<Worker> log, PortGate gate)
    {
        _log = log;
        _gate = gate;
    }

    // ---- called from the IPC server (other threads) ----

    public ServiceStatus GetStatus()
    {
        lock (_statusLock)
        {
            var copy = _status.Clone();
            copy.Config = _config.Clone();
            return copy;
        }
    }

    public void RequestConfig(AppConfig config) => _inbox.Writer.TryWrite(new ConfigChange(config));

    /// <summary>Makes the connected display blink "Id". Returns false if no display is connected.</summary>
    public bool IdentifyActive()
    {
        if (!GetStatus().Connected) return false;
        _inbox.Writer.TryWrite(new SendLine(Protocol.Identify));
        return true;
    }

    /// <summary>
    /// Disconnects from the display and stays off the serial ports until <paramref name="until"/>
    /// completes. Returns once the port is closed.
    /// </summary>
    public Task HoldAsync(Task until)
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _inbox.Writer.TryWrite(new Hold(until, released));
        return released.Task;
    }

    private sealed record ConfigChange(AppConfig Config);
    private sealed record SendLine(string Line);
    private sealed record Hold(Task Until, TaskCompletionSource Released);
    private sealed record LinkClosed(DeviceLink Link, Exception? Error);

    // ---- main loop ----

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("LED Speed Display service starting");
        using var stats = new Stats(_log);

        while (!ct.IsCancellationRequested)
        {
            if (_hold is { } hold)
            {
                UpdateStatus(s => s.LastProblem = "Paused while firmware is being installed.");
                try { await hold.WaitAsync(ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } catch { }
                _hold = null;
            }
            try
            {
                DeviceLink.SearchResult search;
                using (await _gate.EnterAsync(ct))
                    search = await DeviceLink.FindAsync(_config.Port, _config.DeviceId, new HashSet<string>(), _log, ct);

                if (search.Found is { } f)
                {
                    PinIfUnset(f.Hello);
                    using (f.Link)
                        await RunSessionAsync(f.Link, f.Hello, stats, ct);
                }
                else if (search.OtherDisplays.Count > 0)
                {
                    SetProblem($"Waiting for display {_config.DeviceId}. A different display is plugged in; " +
                               "choose it in Display setup to use it instead.");
                }
                else
                {
                    SetProblem(_config.Port is null ? "Display not found on any COM port." : $"Display not found on {_config.Port}.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Display session failed");
                SetProblem(ex.Message);
            }

            UpdateStatus(s => { s.Connected = false; s.Port = null; s.Mode = null; s.LastValue = null; s.ChipId = null; });
            _releasedForHold?.TrySetResult();
            _releasedForHold = null;
            if (_hold is not null) continue;

            // Wait before retrying, but still handle the tray's requests meanwhile.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(RetryDelay);
            try
            {
                while (_hold is null && await _inbox.Reader.WaitToReadAsync(wait.Token))
                    while (_inbox.Reader.TryRead(out var item))
                    {
                        if (item is ConfigChange change) ApplyConfig(change.Config, null);
                        else if (item is Hold h) { _hold = h.Until; h.Released.TrySetResult(); break; }
                        else if (item is ConfigRetry) wait.Cancel();
                    }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        _log.LogInformation("LED Speed Display service stopping");
    }

    private async Task RunSessionAsync(DeviceLink link, HelloMessage hello, Stats stats, CancellationToken ct)
    {
        _appliedTurbo = null;
        _appliedLock = null;
        _deviceTurbo = null;
        StatMode? mode = null;

        _sessionChipId = hello.Id;
        UpdateStatus(s =>
        {
            s.Connected = true;
            s.Port = link.PortName;
            s.FirmwareVersion = hello.Version;
            s.ChipId = hello.Id;
            s.LastProblem = null;
        });
        link.Send(Protocol.Brightness(_config.Brightness));

        // Forward device messages into the shared inbox so one loop handles everything.
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try { await foreach (var m in link.Messages.ReadAllAsync(ct)) _inbox.Writer.TryWrite(m); }
            catch (Exception ex) { error = ex; }
            _inbox.Writer.TryWrite(new LinkClosed(link, error));
        }, ct);

        var nextSample = DateTime.UtcNow;
        while (true)
        {
            var wait = nextSample - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timer.CancelAfter(wait);
                try { await _inbox.Reader.WaitToReadAsync(timer.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            ct.ThrowIfCancellationRequested();

            while (_inbox.Reader.TryRead(out var item))
            {
                switch (item)
                {
                    case LinkClosed closed when closed.Link == link:
                        _log.LogWarning("Lost connection to the display on {Port}: {Reason}",
                            link.PortName, closed.Error?.Message ?? "port closed");
                        SetProblem("Lost connection to the display.");
                        return;
                    case TurboMessage turbo:
                        // The first TURBO after connecting is just the switch's current position;
                        // only an actual flip of the button triggers WLED.
                        if (_deviceTurbo is bool before && before != turbo.On) TriggerWled(turbo.On);
                        _deviceTurbo = turbo.On;
                        ApplyTurbo(turbo.On);
                        break;
                    case LockMessage lockMsg:
                        ApplyLock(lockMsg.Locked);
                        break;
                    case ModeMessage modeMsg:
                        mode = modeMsg.Mode;
                        UpdateStatus(s => { s.Mode = mode; s.LastValue = null; });
                        nextSample = DateTime.UtcNow; // prime the new stat right away
                        break;
                    case SendLine send:
                        link.Send(send.Line);
                        break;
                    case Hold hold:
                        _log.LogInformation("Releasing {Port} for a firmware install", link.PortName);
                        _hold = hold.Until;
                        _releasedForHold = hold.Released;
                        return;
                    case HelloMessage again:
                        UpdateStatus(s => s.FirmwareVersion = again.Version);
                        link.Send(Protocol.Brightness(_config.Brightness)); // the board rebooted
                        break;
                    case ErrorMessage err:
                        _log.LogWarning("Display rejected a command: {Line}", err.Line);
                        break;
                    case ConfigChange change:
                        ApplyConfig(change.Config, link);
                        if (_config.DeviceId is not null && _sessionChipId is not null && _config.DeviceId != _sessionChipId)
                        {
                            _log.LogInformation("Switching to display {Id}", _config.DeviceId);
                            return;
                        }
                        break;
                }
            }

            if (DateTime.UtcNow >= nextSample)
            {
                if (mode is StatMode m && stats.Sample(m) is string text)
                {
                    link.Send(Protocol.Value(text));
                    UpdateStatus(s => s.LastValue = text);
                }
                nextSample = DateTime.UtcNow + TimeSpan.FromSeconds(_config.UpdateSeconds);
            }
        }
    }

    private TaskCompletionSource? _releasedForHold;
    private string? _sessionChipId;
    private sealed record ConfigRetry;

    /// <summary>The first display found becomes "the" display, so a second board plugged in later is never picked up by mistake.</summary>
    private void PinIfUnset(HelloMessage hello)
    {
        if (_config.DeviceId is not null || hello.Id is null) return;
        var pinned = _config.Clone();
        pinned.DeviceId = hello.Id;
        _log.LogInformation("Using display {Id} from now on", hello.Id);
        ApplyConfig(pinned, null);
    }

    /// <summary>Retry the display search now instead of waiting out the retry delay.</summary>
    public void RetryNow() => _inbox.Writer.TryWrite(new ConfigRetry());

    // ---- actions; each only does work when something actually changed ----

    private void ApplyTurbo(bool on)
    {
        UpdateStatus(s => s.Turbo = on);
        if (_appliedTurbo == on || !_config.TurboSwitchesPowerPlan) { _appliedTurbo = on; return; }
        _appliedTurbo = on;
        var plan = on
            ? PowerPlans.Activate(_config.TurboPowerPlan, forTurbo: true, _log)
            : PowerPlans.Activate(_config.NormalPowerPlan, forTurbo: false, _log);
        UpdateStatus(s => s.ActivePowerPlan = plan ?? PowerPlans.ActiveName());
    }

    private void TriggerWled(bool turboOn)
    {
        int? preset = turboOn ? _config.WledTurboOnPreset : _config.WledTurboOffPreset;
        if (_config.WledAddress is string address && preset is int p)
            WledClient.TriggerPreset(address, p, _log);
    }

    private void ApplyLock(bool locked)
    {
        UpdateStatus(s => s.Locked = locked);
        if (_appliedLock == locked && _lockedAdapter == (locked ? _config.LockNetworkAdapter : null)) return;
        _appliedLock = locked;

        // If a different adapter was disabled before (setting changed), turn it back on first.
        if (_lockedAdapter is not null && (!locked || _lockedAdapter != _config.LockNetworkAdapter))
        {
            NetworkAdapters.SetEnabled(_lockedAdapter, true, _log);
            _lockedAdapter = null;
        }

        if (_config.LockNetworkAdapter is not string adapter) return;
        NetworkAdapters.SetEnabled(adapter, !locked, _log);
        _lockedAdapter = locked ? adapter : null;
    }

    private void ApplyConfig(AppConfig incoming, DeviceLink? link)
    {
        incoming.Normalize();
        var old = _config;
        _config = incoming;
        try { ConfigStore.Save(_config); }
        catch (Exception ex) { _log.LogError(ex, "Could not save settings"); }

        if (link is null) return;
        if (old.Brightness != _config.Brightness) link.Send(Protocol.Brightness(_config.Brightness));
        if (old.Port != _config.Port && _config.Port is not null && _config.Port != link.PortName)
            _inbox.Writer.TryWrite(new LinkClosed(link, new IOException("Switching to " + _config.Port)));

        if (_appliedTurbo is bool turbo &&
            (old.TurboPowerPlan != _config.TurboPowerPlan || old.NormalPowerPlan != _config.NormalPowerPlan ||
             old.TurboSwitchesPowerPlan != _config.TurboSwitchesPowerPlan))
        {
            _appliedTurbo = null;
            ApplyTurbo(turbo);
        }
        if (_appliedLock is bool locked && old.LockNetworkAdapter != _config.LockNetworkAdapter)
            ApplyLock(locked);
    }

    // ---- status snapshot for the tray ----

    private void UpdateStatus(Action<ServiceStatus> change)
    {
        lock (_statusLock) change(_status);
    }

    private void SetProblem(string problem) => UpdateStatus(s => s.LastProblem = problem);
}
