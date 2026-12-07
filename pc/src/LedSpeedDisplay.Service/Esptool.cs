using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace LedSpeedDisplay.Service;

/// <summary>Runs Espressif's esptool.exe, which is installed next to the service.</summary>
internal static partial class Esptool
{
    public static string? FindExe()
    {
        foreach (string candidate in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "esptool.exe"),
            // Running from a source checkout (dotnet run): the copy tools\get-esptool.ps1 downloads.
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "tools", "esptool", "esptool.exe")),
        })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public sealed record Result(int ExitCode, List<string> Lines)
    {
        public string? ChipId => Lines.Select(l => MacLine().Match(l)).Where(m => m.Success)
            .Select(m => Protocol.NormalizeChipId(m.Groups[1].Value)).FirstOrDefault(id => id is not null);

        public string? ChipModel => Lines.Select(l => ChipLine().Match(l)).Where(m => m.Success)
            .Select(m => m.Groups[1].Value.Trim()).FirstOrDefault();

        /// <summary>The most useful line to show when esptool fails.</summary>
        public string Problem =>
            Lines.LastOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) || l.Contains("failed", StringComparison.OrdinalIgnoreCase))
            ?? Lines.LastOrDefault(l => l.Trim().Length > 0) ?? $"esptool exited with code {ExitCode}";
    }

    /// <summary>
    /// Reads the chip's ID and model. This resets the board into its boot loader and back.
    /// Talks to the ROM boot loader directly (--no-stub): it needs no flash access, and some early
    /// ESP32 revisions never answer esptool's uploaded stub.
    /// </summary>
    public static Task<Result> ReadMacAsync(string port, CancellationToken ct) =>
        RunAsync(["--port", port, "--chip", "auto", "--connect-attempts", "2", "--no-stub", "read-mac"], null, TimeSpan.FromSeconds(25), ct);

    /// <summary>
    /// Writes a merged image at 0x0, verifies it, and restarts the board. If esptool's stub flasher
    /// doesn't start (seen on ESP32 rev v1.0 with esptool 5), retries through the ROM boot loader.
    /// </summary>
    public static async Task<Result> FlashAsync(string port, string chip, string image, Action<int>? percent, CancellationToken ct)
    {
        var result = await FlashOnceAsync(port, chip, image, percent, noStub: false, ct);
        if (result.ExitCode != 0 && result.Lines.Any(l => l.Contains("stub flasher", StringComparison.OrdinalIgnoreCase)))
        {
            percent?.Invoke(0);
            result = await FlashOnceAsync(port, chip, image, percent, noStub: true, ct);
        }
        return result;
    }

    private static Task<Result> FlashOnceAsync(string port, string chip, string image, Action<int>? percent, bool noStub, CancellationToken ct) =>
        // The ROM boot loader on early ESP32s accepts a faster baud rate and then goes silent,
        // so without the stub stay at the default 115200.
        RunAsync([.. new[] { "--port", port, "--chip", chip, "--connect-attempts", "3" },
                  .. (noStub ? new[] { "--no-stub" } : new[] { "--baud", "460800" }),
                  "write-flash", "--compress", "0x0", image],
                 line =>
                 {
                     var m = PercentText().Match(line);
                     if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                             System.Globalization.CultureInfo.InvariantCulture, out double p))
                         percent?.Invoke((int)Math.Clamp(p, 0, 100));
                 },
                 TimeSpan.FromMinutes(3), ct);

    private static async Task<Result> RunAsync(string[] args, Action<string>? onLine, TimeSpan timeout, CancellationToken ct)
    {
        string exe = FindExe() ?? throw new FileNotFoundException("esptool.exe isn't installed next to the service. Re-run install.ps1.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        // esptool is a bundled Python app: without these it buffers output (no live progress)
        // and draws progress bars meant for a terminal.
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["TERM"] = "dumb";

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start esptool.");
        var lines = new List<string>();
        var gate = new object();

        async Task Pump(StreamReader reader)
        {
            var buffer = new char[512];
            var current = new StringBuilder();
            int n;
            while ((n = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    char c = buffer[i];
                    if (c is '\r' or '\n')
                    {
                        if (current.Length > 0) Emit(current.ToString());
                        current.Clear();
                    }
                    else current.Append(c);
                }
            }
            if (current.Length > 0) Emit(current.ToString());
        }

        void Emit(string line)
        {
            lock (gate) lines.Add(line);
            onLine?.Invoke(line);
        }

        var pumps = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timer.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            await pumps;
            lock (gate) lines.Add(ct.IsCancellationRequested ? "Cancelled." : "esptool timed out.");
            return new Result(-1, lines);
        }
        await pumps;
        return new Result(process.ExitCode, lines);
    }

    [GeneratedRegex(@"MAC:\s*([0-9A-Fa-f:]{17})")]
    private static partial Regex MacLine();

    [GeneratedRegex(@"(?:Chip is|Chip type:)\s*(.+)")]
    private static partial Regex ChipLine();

    [GeneratedRegex(@"(\d{1,3}(?:\.\d+)?)\s?%")]
    private static partial Regex PercentText();
}
