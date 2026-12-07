using System.Diagnostics;

namespace LedSpeedDisplay.Tray;

/// <summary>
/// The system tray icon. All it does is show status and send setting changes to the
/// service; it does no monitoring itself and sits idle until you open its menu.
/// </summary>
internal sealed class TrayApp : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _tooltipTimer = new() { Interval = 10_000 };
    private ServiceStatus? _status;
    private DisplaySetupForm? _setup;

    public TrayApp()
    {
        using var stream = typeof(TrayApp).Assembly.GetManifestResourceStream("display.ico");
        _icon = new NotifyIcon
        {
            Icon = stream is null ? SystemIcons.Application : new Icon(stream),
            Text = "LED Speed Display",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        // Build the menu fresh each time it opens, so it always shows the current state.
        _menu.Opening += async (_, e) =>
        {
            if (_menu.Tag is null)
            {
                // First open: show a placeholder, fetch, then reopen with real content.
                e.Cancel = true;
                _menu.Tag = "loading";
                await RebuildMenuAsync();
                _menu.Show(Cursor.Position);
            }
        };
        _menu.Closed += (_, _) => _menu.Tag = null;

        _icon.BalloonTipClicked += (_, _) => { if (_balloonOpensSetup) OpenSetup(); };
        _tooltipTimer.Tick += async (_, _) => await RefreshTooltipAsync();
        _tooltipTimer.Start();
        _ = RefreshTooltipAsync();
    }

    private bool _balloonOpensSetup;
    private int _notConnectedTicks;
    private bool _offeredSetup;

    private async Task RefreshTooltipAsync()
    {
        _status = await TryGetStatusAsync();
        _icon.Text = Truncate(TooltipText(_status), 63);

        // A fresh install with no display yet: point at Display setup once, after ~30 s of searching.
        _notConnectedTicks = _status is { Connected: false } ? _notConnectedTicks + 1 : 0;
        if (_notConnectedTicks >= 3 && !_offeredSetup && _setup is null)
        {
            _offeredSetup = true;
            _balloonOpensSetup = true;
            _icon.ShowBalloonTip(10_000, "LED Speed Display",
                "No display found. Click here to open Display setup and install the firmware on your ESP32.", ToolTipIcon.Info);
        }
    }

    private static string TooltipText(ServiceStatus? s)
    {
        if (s is null) return "LED Speed Display: service not running";
        if (!s.Connected) return "LED Speed Display: display not connected";
        string value = s.LastValue is null ? "" : $" {s.LastValue}";
        return $"LED Speed Display: {s.Mode?.ToString().ToUpperInvariant()}{value}" + (s.Turbo ? " · TURBO" : "");
    }

    private async Task RebuildMenuAsync()
    {
        _status = await TryGetStatusAsync();
        _menu.Items.Clear();

        if (_status is null)
        {
            _menu.Items.Add(Disabled("Service not running"));
            _menu.Items.Add(Disabled("Run install.ps1 as admin, or start the LedSpeedDisplay service."));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("Open log", null, (_, _) => OpenLog());
            _menu.Items.Add("Exit tray icon", null, (_, _) => Exit());
            return;
        }

        var s = _status;
        var config = s.Config;

        _menu.Items.Add(Disabled(s.Connected
            ? $"Connected on {s.Port} (firmware {s.FirmwareVersion})"
            : s.LastProblem ?? "Looking for the display..."));
        var setup = new ToolStripMenuItem("Display setup (find, blink, install firmware)...");
        setup.Click += (_, _) => OpenSetup();
        _menu.Items.Add(setup);
        if (s.Connected)
            _menu.Items.Add(Disabled($"Showing {s.Mode?.ToString().ToUpperInvariant()}: {s.LastValue ?? "-"}"));
        _menu.Items.Add(Disabled($"TURBO {(s.Turbo ? "on" : "off")} · Lock {(s.Locked ? "on" : "off")}"));
        if (s.ActivePowerPlan is not null)
            _menu.Items.Add(Disabled($"Power plan: {s.ActivePowerPlan}"));
        _menu.Items.Add(new ToolStripSeparator());

        // Brightness
        var brightness = new ToolStripMenuItem("Brightness");
        for (int level = 0; level <= 15; level++)
        {
            int l = level;
            brightness.DropDownItems.Add(Choice(level.ToString(), config.Brightness == level, c => c.Brightness = l));
        }
        _menu.Items.Add(brightness);

        // Power plans
        var plans = await ListAsync(IpcRequestType.ListPowerPlans);
        var turboMenu = new ToolStripMenuItem("TURBO power plan");
        turboMenu.DropDownItems.Add(Choice("Don't switch power plans", !config.TurboSwitchesPowerPlan,
            c => c.TurboSwitchesPowerPlan = false));
        turboMenu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var plan in plans)
        {
            string p = plan;
            turboMenu.DropDownItems.Add(Choice(plan,
                config.TurboSwitchesPowerPlan && string.Equals(config.TurboPowerPlan, plan, StringComparison.OrdinalIgnoreCase),
                c => { c.TurboPowerPlan = p; c.TurboSwitchesPowerPlan = true; }));
        }
        if (!plans.Contains(config.TurboPowerPlan, StringComparer.OrdinalIgnoreCase))
            turboMenu.DropDownItems.Add(Disabled($"(\"{config.TurboPowerPlan}\" not found; High performance is used)"));
        _menu.Items.Add(turboMenu);

        var normalMenu = new ToolStripMenuItem("Normal power plan");
        foreach (var plan in plans)
        {
            string p = plan;
            normalMenu.DropDownItems.Add(Choice(plan,
                string.Equals(config.NormalPowerPlan, plan, StringComparison.OrdinalIgnoreCase),
                c => c.NormalPowerPlan = p));
        }
        normalMenu.Enabled = config.TurboSwitchesPowerPlan;
        _menu.Items.Add(normalMenu);

        // Key lock
        var adapters = await ListAsync(IpcRequestType.ListNetworkAdapters);
        var lockMenu = new ToolStripMenuItem("Key lock turns off");
        lockMenu.DropDownItems.Add(Choice("Nothing", config.LockNetworkAdapter is null, c => c.LockNetworkAdapter = null));
        lockMenu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var adapter in adapters)
        {
            string a = adapter;
            lockMenu.DropDownItems.Add(Choice(adapter, config.LockNetworkAdapter == adapter, c => c.LockNetworkAdapter = a));
        }
        _menu.Items.Add(lockMenu);

        // WLED
        var wled = new ToolStripMenuItem("WLED on TURBO");
        wled.DropDownItems.Add(Action($"Address: {config.WledAddress ?? "not set"}...", () =>
        {
            string? value = Prompt.Ask("WLED address", "WLED controller address, for example 10.10.101.22. Leave empty to turn WLED off.",
                config.WledAddress ?? "");
            return value is null ? null : c => c.WledAddress = value;
        }));
        wled.DropDownItems.Add(Action($"Preset when TURBO turns on: {config.WledTurboOnPreset?.ToString() ?? "none"}...",
            () => AskPreset("TURBO turns on", config.WledTurboOnPreset, (c, p) => c.WledTurboOnPreset = p)));
        wled.DropDownItems.Add(Action($"Preset when TURBO turns off: {config.WledTurboOffPreset?.ToString() ?? "none"}...",
            () => AskPreset("TURBO turns off", config.WledTurboOffPreset, (c, p) => c.WledTurboOffPreset = p)));
        wled.DropDownItems.Add(new ToolStripSeparator());
        var test = new ToolStripMenuItem("Test: send the TURBO-on preset now") { Enabled = config.WledAddress is not null };
        test.Click += async (_, _) =>
        {
            try
            {
                var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.TestWled }, 6000);
                if (reply.Error is not null) ShowError(reply.Error);
                else { _balloonOpensSetup = false; _icon.ShowBalloonTip(3000, "LED Speed Display", "WLED preset sent.", ToolTipIcon.Info); }
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        wled.DropDownItems.Add(test);
        _menu.Items.Add(wled);

        // Serial port
        var ports = await ListAsync(IpcRequestType.ListPorts);
        var portMenu = new ToolStripMenuItem("Serial port");
        portMenu.DropDownItems.Add(Choice("Find automatically", config.Port is null, c => c.Port = null));
        portMenu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var port in ports)
        {
            string p = port;
            portMenu.DropDownItems.Add(Choice(port, config.Port == port, c => c.Port = p));
        }
        _menu.Items.Add(portMenu);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Open log", null, (_, _) => OpenLog());
        _menu.Items.Add("Exit tray icon", null, (_, _) => Exit());
    }

    private void OpenSetup()
    {
        if (_setup is { IsDisposed: false })
        {
            _setup.Activate();
            return;
        }
        _setup = new DisplaySetupForm(_icon.Icon!);
        _setup.FormClosed += (_, _) => _setup = null;
        _setup.Show();
        _setup.Activate();
    }

    /// <summary>A checkable menu item that changes one setting and sends it to the service.</summary>
    private ToolStripMenuItem Choice(string text, bool selected, Action<AppConfig> change)
    {
        var item = new ToolStripMenuItem(text) { Checked = selected };
        item.Click += async (_, _) =>
        {
            if (_status is null) return;
            var config = _status.Config.Clone();
            change(config);
            try
            {
                var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.SetConfig, Config = config });
                if (reply.Error is not null) ShowError(reply.Error);
            }
            catch (Exception ex) { ShowError(ex.Message); }
            await RefreshTooltipAsync();
        };
        return item;
    }

    /// <summary>A menu item that asks for a value, then sends the resulting setting change to the service.</summary>
    private ToolStripMenuItem Action(string text, Func<Action<AppConfig>?> ask)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += async (_, _) =>
        {
            if (_status is null || ask() is not { } change) return;
            var config = _status.Config.Clone();
            change(config);
            try
            {
                var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.SetConfig, Config = config });
                if (reply.Error is not null) ShowError(reply.Error);
            }
            catch (Exception ex) { ShowError(ex.Message); }
            await RefreshTooltipAsync();
        };
        return item;
    }

    private Action<AppConfig>? AskPreset(string when, int? current, Action<AppConfig, int?> set)
    {
        string? value = Prompt.Ask("WLED preset", $"WLED preset number (1-250) to run when {when}. Leave empty for none.",
            current?.ToString() ?? "");
        if (value is null) return null;
        if (value.Length == 0) return c => set(c, null);
        if (int.TryParse(value, out int preset) && preset is >= 1 and <= 250) return c => set(c, preset);
        ShowError($"\"{value}\" isn't a preset number from 1 to 250.");
        return null;
    }

    private static ToolStripMenuItem Disabled(string text) => new(text) { Enabled = false };

    private static async Task<ServiceStatus?> TryGetStatusAsync()
    {
        try { return (await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.Status })).Status; }
        catch { return null; }
    }

    private static async Task<List<string>> ListAsync(string type)
    {
        try { return (await Ipc.SendAsync(new IpcRequest { Type = type }, 5000)).Items ?? []; }
        catch { return []; }
    }

    private void ShowError(string message)
    {
        _balloonOpensSetup = false;
        _icon.ShowBalloonTip(5000, "LED Speed Display", message, ToolTipIcon.Warning);
    }

    private static void OpenLog()
    {
        if (File.Exists(AppPaths.LogFile))
            Process.Start(new ProcessStartInfo(AppPaths.LogFile) { UseShellExecute = true });
        else
            MessageBox.Show("No log yet at " + AppPaths.LogFile, "LED Speed Display");
    }

    private void Exit()
    {
        _icon.Visible = false;
        Application.Exit();
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    public void Dispose()
    {
        _tooltipTimer.Dispose();
        _icon.Dispose();
        _menu.Dispose();
    }
}
