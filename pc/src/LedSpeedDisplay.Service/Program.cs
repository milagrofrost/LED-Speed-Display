using LedSpeedDisplay;
using LedSpeedDisplay.Service;

// Runs as a Windows service (installed by install.ps1) or, for testing, from a console:
//   dotnet run --project src/LedSpeedDisplay.Service
// Power plan and network adapter switching need admin rights, so run the console elevated.

// Diagnostic: LedSpeedDisplay.Service.exe --stats
// Prints every stat once a second for 20 seconds, plus this process's own CPU use. No serial port needed.
if (args.Contains("--stats"))
{
    using var factory = LoggerFactory.Create(b => b.AddSimpleConsole());
    using var stats = new Stats(factory.CreateLogger("Stats"));
    var modes = Enum.GetValues<StatMode>();
    var self = System.Diagnostics.Process.GetCurrentProcess();
    var start = DateTime.UtcNow;
    var cpuStart = self.TotalProcessorTime;
    for (int i = 0; i < 20; i++)
    {
        // Sampling every mode each tick costs more than the service does (it only reads the one on screen).
        var line = string.Join("   ", modes.Select(m => $"{m}: {stats.SampleAll(m) ?? "..."}"));
        Console.WriteLine(line);
        Thread.Sleep(1000);
    }
    self.Refresh();
    double cpuPct = (self.TotalProcessorTime - cpuStart).TotalMilliseconds
        / (DateTime.UtcNow - start).TotalMilliseconds / Environment.ProcessorCount * 100;
    Console.WriteLine($"Own CPU use while sampling all four stats: {cpuPct:0.00}% of the machine, " +
                      $"{self.WorkingSet64 / 1024 / 1024} MB memory");
    return;
}

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options => options.ServiceName = "LedSpeedDisplay");

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
builder.Logging.AddProvider(new FileLoggerProvider(AppPaths.LogFile));
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);

builder.Services.AddSingleton<PortGate>();
builder.Services.AddSingleton<Worker>();
builder.Services.AddSingleton<BoardManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Worker>());
builder.Services.AddHostedService<IpcServer>();

builder.Build().Run();
