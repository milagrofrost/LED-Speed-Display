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
    private readonly Channel<object> _inbox = Channel.CreateUnbounded<object>();
    private readonly object _statusLock = new();
    private ServiceStatus _status = new();

    private AppConfig _config = ConfigStore.Load();
    private bool? _appliedTurbo;
    private bool? _deviceTurbo;  // last TURBO state the device reported this session
    private bool? _appliedLock;
    private string? _lockedAdapter;  // adapter we disabled, so we can re-enable it if the setting changes

    public Worker(ILogger<Worker> log) => _log = log;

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

    private sealed record ConfigChange(AppConfig Config);
    private sealed record LinkClosed(DeviceLink Link, Exception? Error);

    // ---- main loop ----

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("LED Speed Display service starting");
        using var stats = new Stats(_log);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var found = await DeviceLink.FindAsync(_config.Port, _log, ct);
                if (found is { } f)
                {
                    using (f.Link)
                        await RunSessionAsync(f.Link, f.Hello, stats, ct);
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

            UpdateStatus(s => { s.Connected = false; s.Port = null; s.Mode = null; s.LastValue = null; });

            // Wait before retrying, but still handle config changes from the tray meanwhile.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(RetryDelay);
            try
            {
                while (await _inbox.Reader.WaitToReadAsync(wait.Token))
                    while (_inbox.Reader.TryRead(out var item))
                        if (item is ConfigChange change) ApplyConfig(change.Config, null);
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

        UpdateStatus(s =>
        {
            s.Connected = true;
            s.Port = link.PortName;
            s.FirmwareVersion = hello.Version;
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
                    case HelloMessage again:
                        UpdateStatus(s => s.FirmwareVersion = again.Version);
                        link.Send(Protocol.Brightness(_config.Brightness)); // the board rebooted
                        break;
                    case ErrorMessage err:
                        _log.LogWarning("Display rejected a command: {Line}", err.Line);
                        break;
                    case ConfigChange change:
                        ApplyConfig(change.Config, link);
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
