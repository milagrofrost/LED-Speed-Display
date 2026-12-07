using System.IO.Ports;
using System.Management;
using System.Text;
using System.Threading.Channels;

namespace LedSpeedDisplay.Service;

/// <summary>
/// An open serial connection to the display. Lines from the device are parsed on a
/// background reader and delivered through <see cref="Messages"/>, which completes when
/// the port closes or fails (e.g. the USB cable is pulled).
/// </summary>
internal sealed class DeviceLink : IDisposable
{
    // USB-serial chips found on ESP32 boards: Silicon Labs CP210x, WCH CH340/CH9102,
    // FTDI, and the ESP32-S2/S3/C3 built-in USB.
    private static readonly string[] KnownUsbVendors = ["VID_10C4", "VID_1A86", "VID_0403", "VID_303A"];

    private readonly SerialPort _port;
    private readonly Channel<DeviceMessage> _messages = Channel.CreateUnbounded<DeviceMessage>();
    private readonly object _writeLock = new();

    public string PortName => _port.PortName;
    public ChannelReader<DeviceMessage> Messages => _messages.Reader;

    private DeviceLink(SerialPort port)
    {
        _port = port;
        _ = Task.Run(ReadLoopAsync);
    }

    public void Send(string line)
    {
        lock (_writeLock)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(line + "\n");
            _port.BaseStream.Write(bytes, 0, bytes.Length);
        }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[256];
        var line = new StringBuilder();
        try
        {
            while (true)
            {
                int n = await _port.BaseStream.ReadAsync(buffer);
                if (n <= 0) break;
                for (int i = 0; i < n; i++)
                {
                    char c = (char)buffer[i];
                    if (c == '\n')
                    {
                        if (Protocol.Parse(line.ToString()) is DeviceMessage message)
                            _messages.Writer.TryWrite(message);
                        line.Clear();
                    }
                    else if (c != '\r' && line.Length < 256)
                    {
                        line.Append(c);
                    }
                }
            }
            _messages.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            _messages.Writer.TryComplete(ex);
        }
    }

    public void Dispose()
    {
        _messages.Writer.TryComplete();
        try { _port.Dispose(); } catch { /* already gone */ }
    }

    /// <summary>
    /// Finds the display. Tries the configured port, or else USB-serial ports from the usual ESP32
    /// chip makers (any COM port if none match). A port counts as the display once it answers
    /// HELLO with "HELLO LSD". Returns the open link and the device's HELLO, or null.
    /// </summary>
    public static async Task<(DeviceLink Link, HelloMessage Hello)?> FindAsync(string? configuredPort, ILogger log, CancellationToken ct)
    {
        foreach (string name in CandidatePorts(configuredPort))
        {
            ct.ThrowIfCancellationRequested();
            var found = await TryPortAsync(name, log, ct);
            if (found is not null) return found;
        }
        return null;
    }

    private static IEnumerable<string> CandidatePorts(string? configuredPort)
    {
        if (configuredPort is not null) return [configuredPort];

        var all = SerialPort.GetPortNames().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var usb = UsbSerialPorts();
        var preferred = all.Where(p => usb.Contains(p)).ToList();
        return preferred.Count > 0 ? preferred : all;
    }

    private static HashSet<string> UsbSerialPorts()
    {
        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'");
            foreach (ManagementObject device in searcher.Get())
            {
                using (device)
                {
                    string id = device["PNPDeviceID"] as string ?? "";
                    string name = device["Name"] as string ?? "";
                    if (!KnownUsbVendors.Any(v => id.Contains(v, StringComparison.OrdinalIgnoreCase))) continue;
                    int start = name.LastIndexOf("(COM", StringComparison.OrdinalIgnoreCase);
                    int end = start < 0 ? -1 : name.IndexOf(')', start);
                    if (end > start) ports.Add(name[(start + 1)..end]);
                }
            }
        }
        catch (ManagementException) { /* fall back to probing every port */ }
        return ports;
    }

    private static async Task<(DeviceLink, HelloMessage)?> TryPortAsync(string name, ILogger log, CancellationToken ct)
    {
        SerialPort port;
        try
        {
            port = new SerialPort(name, Protocol.BaudRate, Parity.None, 8, StopBits.One)
            {
                // Keep DTR/RTS low so opening the port doesn't reset the ESP32 on most boards.
                DtrEnable = false,
                RtsEnable = false,
                Handshake = Handshake.None,
                WriteTimeout = 1000,
            };
            port.Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log.LogDebug("Can't open {Port}: {Message}", name, ex.Message);
            return null;
        }

        var link = new DeviceLink(port);
        try
        {
            // Ask twice: if opening the port did reset the board, it sends HELLO itself once booted.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                link.Send(Protocol.Hello);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    while (await link.Messages.WaitToReadAsync(timeout.Token))
                    {
                        while (link.Messages.TryPeek(out var message))
                        {
                            if (message is HelloMessage hello)
                            {
                                link.Messages.TryRead(out _);
                                log.LogInformation("Found LED Speed Display on {Port} (firmware {Version})", name, hello.Version);
                                return (link, hello);
                            }
                            link.Messages.TryRead(out _);
                        }
                    }
                    break; // port closed
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* try again */ }
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            log.LogDebug("Probe of {Port} failed: {Message}", name, ex.Message);
        }

        link.Dispose();
        return null;
    }
}
