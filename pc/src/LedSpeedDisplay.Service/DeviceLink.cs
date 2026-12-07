using System.IO.Ports;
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

    /// <summary>What a search saw, for explaining why nothing was connected.</summary>
    public sealed record SearchResult((DeviceLink Link, HelloMessage Hello)? Found, List<HelloMessage> OtherDisplays);

    /// <summary>
    /// Finds the display. Tries the configured port, or else USB-serial ports from the usual ESP32
    /// chip makers (any COM port if none match). A port counts as a display once it answers HELLO
    /// with "HELLO LSD"; if <paramref name="deviceId"/> is set, only the display with that chip ID is used.
    /// </summary>
    public static async Task<SearchResult> FindAsync(string? configuredPort, string? deviceId, IReadOnlySet<string> skipPorts,
        ILogger log, CancellationToken ct)
    {
        var others = new List<HelloMessage>();
        foreach (string name in CandidatePorts(configuredPort))
        {
            ct.ThrowIfCancellationRequested();
            if (skipPorts.Contains(name)) continue;
            var found = await TryPortAsync(name, log, ct);
            if (found is not { } f) continue;
            if (deviceId is null || f.Item2.Id == deviceId) return new SearchResult(f, others);
            log.LogInformation("Display on {Port} has ID {Id}; waiting for {Wanted}", name, f.Item2.Id ?? "(none, firmware 2.0)", deviceId);
            others.Add(f.Item2);
            f.Item1.Dispose();
        }
        return new SearchResult(null, others);
    }

    /// <summary>Asks one port whether it's a display, then closes it. Null if it isn't (or is busy).</summary>
    public static async Task<HelloMessage?> ProbeAsync(string port, ILogger log, CancellationToken ct)
    {
        var found = await TryPortAsync(port, log, ct, attempts: 1);
        if (found is not { } f) return null;
        f.Item1.Dispose();
        return f.Item2;
    }

    private static IEnumerable<string> CandidatePorts(string? configuredPort)
    {
        if (configuredPort is not null) return [configuredPort];
        var all = SerialPorts.List();
        var esp = all.Where(p => p.LikelyEsp32).Select(p => p.Port).ToList();
        return esp.Count > 0 ? esp : all.Select(p => p.Port);
    }

    private static async Task<(DeviceLink, HelloMessage)?> TryPortAsync(string name, ILogger log, CancellationToken ct, int attempts = 2)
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
            for (int attempt = 0; attempt < attempts; attempt++)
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
