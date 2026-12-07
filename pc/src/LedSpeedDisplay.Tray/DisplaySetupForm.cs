namespace LedSpeedDisplay.Tray;

/// <summary>
/// Lists the boards plugged in and lets you blink one, install the display firmware on it,
/// or make it the display the service uses. The service does the actual work.
/// </summary>
internal sealed class DisplaySetupForm : Form
{
    private readonly Label _firmwareLabel = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
    private readonly ListView _list = new()
    {
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        HideSelection = false,
        Width = 760,
        Height = 220,
        AccessibleName = "Connected boards",
    };
    private readonly CheckBox _deep = new()
    {
        Text = "Also look up ESP32 boards that don't have the display firmware yet (this restarts them)",
        AutoSize = true,
        Margin = new Padding(0, 8, 0, 0),
    };
    private readonly Button _refresh = new() { Text = "&Refresh", AutoSize = true };
    private readonly Button _identify = new() { Text = "&Identify (blink)", AutoSize = true };
    private readonly Button _install = new() { Text = "I&nstall firmware", AutoSize = true };
    private readonly Button _use = new() { Text = "&Use as display", AutoSize = true };
    private readonly Button _close = new() { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly ProgressBar _progress = new() { Width = 760, Height = 18, Margin = new Padding(0, 8, 0, 0), AccessibleName = "Firmware install progress" };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(760, 0), Margin = new Padding(0, 6, 0, 0) };
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 500 };

    private List<BoardInfo> _boards = [];
    private FirmwareInfo? _bundled;
    private AppConfig? _config;
    private bool _busy;

    public DisplaySetupForm(Icon icon)
    {
        Text = "LED Speed Display: display setup";
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        CancelButton = _close;

        _list.Columns.Add("Port", 70);
        _list.Columns.Add("USB device", 220);
        _list.Columns.Add("Chip ID", 140);
        _list.Columns.Add("Firmware", 80);
        _list.Columns.Add("Status", 240);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 8, 0, 0) };
        buttons.Controls.AddRange([_refresh, _identify, _install, _use, _close]);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill };
        layout.Controls.AddRange([_firmwareLabel, _list, _deep, buttons, _progress, _status]);
        Controls.Add(layout);

        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _refresh.Click += async (_, _) => await RefreshListAsync();
        _identify.Click += async (_, _) => await IdentifyAsync();
        _install.Click += async (_, _) => await InstallAsync();
        _use.Click += async (_, _) => await UseAsync();
        _poll.Tick += async (_, _) => await PollFlashAsync();
        Shown += async (_, _) => await RefreshListAsync();
        FormClosed += (_, _) => _poll.Dispose();
    }

    private BoardInfo? Selected =>
        _list.SelectedIndices.Count == 1 ? _boards[_list.SelectedIndices[0]] : null;

    private void UpdateButtons()
    {
        var b = Selected;
        _refresh.Enabled = !_busy;
        _identify.Enabled = !_busy && b?.FirmwareVersion is not null;
        _install.Enabled = !_busy && b is not null && b.LikelyEsp32 && _bundled is not null;
        _use.Enabled = !_busy && b is { ChipId: not null, FirmwareVersion: not null, IsChosenDisplay: false };
        _deep.Enabled = !_busy;
        if (b is not null && _bundled is not null)
            _install.Text = b.FirmwareVersion is null ? "I&nstall firmware" : $"Re-i&nstall firmware {_bundled.Version}";
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        UseWaitCursor = busy;
        if (message is not null) _status.Text = message;
        UpdateButtons();
    }

    private async Task RefreshListAsync()
    {
        SetBusy(true, _deep.Checked ? "Looking for boards (other ESP32 boards will restart)..." : "Looking for boards...");
        try
        {
            var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.ListBoards, Deep = _deep.Checked }, 95_000);
            var status = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.Status });
            _config = status.Status?.Config;
            if (reply.Error is not null) { _status.Text = reply.Error; return; }
            _boards = reply.Boards ?? [];
            _bundled = reply.BundledFirmware;
            _firmwareLabel.Text = _bundled is null
                ? "No display firmware is installed with this app, so boards can't be flashed from here. Re-run install.ps1."
                : $"Firmware included with this app: {_bundled.Version}";
            FillList();
            int esp = _boards.Count(b => b.LikelyEsp32);
            _status.Text = _boards.Count == 0
                ? "No serial devices found. Plug the ESP32 in with a USB data cable (some cables only charge)."
                : esp == 0
                    ? "No ESP32 boards found. If yours is plugged in, it may need a USB driver (CP210x or CH340)."
                    : $"Found {esp} ESP32 board{(esp == 1 ? "" : "s")}. Select one to blink it, install firmware, or use it as the display.";
        }
        catch (Exception ex)
        {
            _status.Text = "Couldn't reach the LED Speed Display service: " + ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void FillList()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var b in _boards)
        {
            var item = new ListViewItem(b.Port);
            item.SubItems.Add(b.Description ?? "");
            item.SubItems.Add(b.ChipId ?? (b.LikelyEsp32 ? "unknown" : ""));
            item.SubItems.Add(b.FirmwareVersion ?? "");
            item.SubItems.Add(StatusText(b));
            if (!b.LikelyEsp32) item.ForeColor = SystemColors.GrayText;
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        int pick = _boards.FindIndex(b => b.IsActiveDisplay);
        if (pick < 0) pick = _boards.FindIndex(b => b.LikelyEsp32);
        if (pick >= 0) _list.Items[pick].Selected = true;
        UpdateButtons();
    }

    private string StatusText(BoardInfo b)
    {
        if (!b.LikelyEsp32) return "Not an ESP32 board";
        string text = b.IsActiveDisplay ? "In use as the display"
            : b.IsChosenDisplay ? "The chosen display (not connected)"
            : b.FirmwareVersion is not null ? "Display firmware, not in use"
            : b.Note ?? "";
        if (b.FirmwareVersion is not null && _bundled is not null &&
            Version.TryParse(b.FirmwareVersion, out var have) && Version.TryParse(_bundled.Version, out var bundled) && have < bundled)
            text += $"; update to {_bundled.Version} available";
        return text;
    }

    private async Task IdentifyAsync()
    {
        if (Selected is not { } b) return;
        try
        {
            var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.IdentifyBoard, Port = b.Port }, 10_000);
            _status.Text = reply.Error ?? $"The display on {b.Port} is blinking \"Id\" and both button lights for 5 seconds.";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task InstallAsync()
    {
        if (Selected is not { } b || _bundled is null) return;
        string what = b.FirmwareVersion is null ? "whatever is on that board now" : $"its current firmware {b.FirmwareVersion}";
        string chip = b.ChipId is null ? "" : $" (chip {b.ChipId})";
        var answer = MessageBox.Show(this,
            $"Install LED Speed Display firmware {_bundled.Version} on {b.Port}{chip}?\n\nThis replaces {what}. " +
            "Afterwards this board becomes the display the service uses.",
            "Install firmware", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.OK) return;

        try
        {
            var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.FlashBoard, Port = b.Port });
            if (reply.Error is not null) { _status.Text = reply.Error; return; }
            _progress.Value = 0;
            SetBusy(true, "Starting...");
            _poll.Start();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task PollFlashAsync()
    {
        FlashProgress? flash;
        try { flash = (await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.FlashStatus })).Flash; }
        catch { return; }
        if (flash is null) return;

        _progress.Value = Math.Clamp(flash.Percent, 0, 100);
        if (flash.Message is not null) _status.Text = flash.Message;
        if (flash.State == FlashState.Running) return;

        _poll.Stop();
        SetBusy(false);
        if (flash.State == FlashState.Succeeded)
        {
            await Task.Delay(4000);  // let the board restart and the service reconnect
            await RefreshListAsync();
            _status.Text = flash.Message;
        }
    }

    private async Task UseAsync()
    {
        if (Selected is not { ChipId: string id } b || _config is null) return;
        var config = _config.Clone();
        config.DeviceId = id;
        config.Port = null;  // find it by chip ID wherever it's plugged in
        try
        {
            var reply = await Ipc.SendAsync(new IpcRequest { Type = IpcRequestType.SetConfig, Config = config });
            _status.Text = reply.Error ?? $"The display on {b.Port} (chip {id}) is now the one the service uses.";
            await Task.Delay(3000);
            await RefreshListAsync();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }
}
