namespace LedSpeedDisplay.Service;

/// <summary>
/// Writes log lines to C:\ProgramData\LedSpeedDisplay\service.log. When the file passes
/// 512 KB it is renamed to service.log.old, so at most about 1 MB of logs is kept.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const long MaxBytes = 512 * 1024;
    private readonly string _path;
    private readonly object _lock = new();

    public FileLoggerProvider(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public ILogger CreateLogger(string category) => new FileLogger(this, category[(category.LastIndexOf('.') + 1)..]);

    public void Dispose() { }

    private void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(_path, _path + ".old", overwrite: true);
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch (IOException) { /* logging must never take the service down */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            if (!IsEnabled(level)) return;
            string text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {Short(level)} {category}: {format(state, ex)}";
            if (ex is not null) text += Environment.NewLine + "    " + ex.GetType().Name + ": " + ex.Message;
            owner.Write(text);
        }

        private static string Short(LogLevel level) => level switch
        {
            LogLevel.Information => "INFO ",
            LogLevel.Warning => "WARN ",
            LogLevel.Error => "ERROR",
            LogLevel.Critical => "CRIT ",
            _ => level.ToString().ToUpperInvariant(),
        };
    }
}
