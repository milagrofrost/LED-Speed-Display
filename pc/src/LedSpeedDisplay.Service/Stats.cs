using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LedSpeedDisplay.Service;

/// <summary>
/// Reads the one stat the display is currently showing. Each stat has its own PDH query
/// that is only collected while that stat is on screen, so e.g. the (comparatively costly)
/// GPU engine counters are never touched unless the display is in GPU mode.
/// </summary>
internal sealed partial class Stats : IDisposable
{
    private readonly ILogger _log;
    private readonly double _baseMhz;

    private PdhQuery? _cpuQuery, _gpuQuery, _netQuery;
    private PdhCounter? _cpuPerf, _gpuEngines, _netBytes;
    private StatMode? _lastMode;

    public Stats(ILogger log)
    {
        _log = log;
        _baseMhz = ReadBaseMhz();
    }

    /// <summary>
    /// Takes a sample for the given mode and returns display text, or null if there is no
    /// value yet (rate counters need two samples, so the first call after a mode switch is null).
    /// </summary>
    public string? Sample(StatMode mode)
    {
        bool switched = _lastMode != mode;
        _lastMode = mode;
        return Read(mode, switched);
    }

    /// <summary>For the --stats diagnostic: samples a stat without the mode-switch bookkeeping.</summary>
    public string? SampleAll(StatMode mode) => Read(mode, switched: false);

    private string? Read(StatMode mode, bool switched)
    {
        try
        {
            switch (mode)
            {
                case StatMode.Cpu:
                    EnsureQuery(ref _cpuQuery, ref _cpuPerf, @"\Processor Information(_Total)\% Processor Performance");
                    if (!_cpuQuery!.Collect() || switched) return null;
                    return _cpuPerf!.Value() is double perf ? DisplayFormat.CpuGhz(_baseMhz * perf / 100.0) : null;

                case StatMode.Gpu:
                    EnsureQuery(ref _gpuQuery, ref _gpuEngines, @"\GPU Engine(*engtype_3D)\Utilization Percentage");
                    if (!_gpuQuery!.Collect() || switched) return null;
                    return DisplayFormat.Percent(GpuMath.BusiestGpuPercent(_gpuEngines!.Values()));

                case StatMode.Net:
                    EnsureQuery(ref _netQuery, ref _netBytes, @"\Network Interface(*)\Bytes Total/sec");
                    if (!_netQuery!.Collect() || switched) return null;
                    double bytesPerSec = _netBytes!.Values().Sum(v => v.Value);
                    return DisplayFormat.Mbps(bytesPerSec * 8 / 1_000_000);

                case StatMode.Ram:
                    return MemoryPercent() is double ram ? DisplayFormat.Percent(ram) : null;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading {Mode} failed", mode);
        }
        return null;
    }

    private static void EnsureQuery(ref PdhQuery? query, ref PdhCounter? counter, string path)
    {
        if (query is not null) return;
        query = new PdhQuery();
        counter = query.Add(path);
    }

    private static double ReadBaseMhz()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return key?.GetValue("~MHz") is int mhz && mhz > 0 ? mhz : 1000;
    }

    private static double? MemoryPercent()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0) return null;
        return 100.0 * (status.ullTotalPhys - status.ullAvailPhys) / status.ullTotalPhys;
    }

    public void Dispose()
    {
        _cpuQuery?.Dispose();
        _gpuQuery?.Dispose();
        _netQuery?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}
