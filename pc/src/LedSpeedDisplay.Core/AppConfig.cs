using System.Text.Json;
using System.Text.Json.Serialization;

namespace LedSpeedDisplay;

/// <summary>Settings, stored as JSON in C:\ProgramData\LedSpeedDisplay\config.json. Only the service writes it.</summary>
public sealed class AppConfig
{
    /// <summary>Display brightness, 0 to 15.</summary>
    public int Brightness { get; set; } = 8;

    /// <summary>
    /// The display's chip ID (its factory MAC, "24:6f:28:ab:cd:ef"). The service only connects to the
    /// board with this ID, wherever it's plugged in. Set automatically the first time a display is found
    /// or flashed; change it in the tray's Display setup. Null takes the first display found.
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>COM port to use, e.g. "COM5". Null finds the display automatically. Rarely needed now that DeviceId exists.</summary>
    public string? Port { get; set; }

    /// <summary>Power plan used when TURBO is off.</summary>
    public string NormalPowerPlan { get; set; } = "Balanced";

    /// <summary>Power plan used when TURBO is on. Falls back to "High performance" if missing.</summary>
    public string TurboPowerPlan { get; set; } = "TURBO";

    /// <summary>Whether the TURBO button switches power plans at all.</summary>
    public bool TurboSwitchesPowerPlan { get; set; } = true;

    /// <summary>Network connection the key lock disables, e.g. "Ethernet". Null means the lock does nothing.</summary>
    public string? LockNetworkAdapter { get; set; }

    /// <summary>WLED controller to signal when TURBO changes, e.g. "10.10.101.22". Null means no WLED.</summary>
    public string? WledAddress { get; set; }

    /// <summary>WLED preset to run when TURBO turns on. Null means do nothing.</summary>
    public int? WledTurboOnPreset { get; set; } = 10;

    /// <summary>WLED preset to run when TURBO turns off. Null means do nothing.</summary>
    public int? WledTurboOffPreset { get; set; }

    /// <summary>Seconds between display updates.</summary>
    public double UpdateSeconds { get; set; } = 1.0;

    public AppConfig Clone() => (AppConfig)MemberwiseClone();

    public void Normalize()
    {
        Brightness = Math.Clamp(Brightness, 0, 15);
        UpdateSeconds = Math.Clamp(UpdateSeconds, 0.25, 10);
        if (string.IsNullOrWhiteSpace(Port)) Port = null;
        DeviceId = Protocol.NormalizeChipId(DeviceId);
        if (string.IsNullOrWhiteSpace(LockNetworkAdapter)) LockNetworkAdapter = null;
        WledAddress = string.IsNullOrWhiteSpace(WledAddress) ? null : WledAddress.Trim();
        if (WledTurboOnPreset is < 1 or > 250) WledTurboOnPreset = null;
        if (WledTurboOffPreset is < 1 or > 250) WledTurboOffPreset = null;
        if (string.IsNullOrWhiteSpace(NormalPowerPlan)) NormalPowerPlan = "Balanced";
        if (string.IsNullOrWhiteSpace(TurboPowerPlan)) TurboPowerPlan = "TURBO";
    }
}

public static class AppPaths
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LedSpeedDisplay");

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string LogFile => Path.Combine(DataDir, "service.log");
}

public static class ConfigStore
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppConfig Load(string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        try
        {
            if (File.Exists(path))
            {
                var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json) ?? new AppConfig();
                config.Normalize();
                return config;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A broken config file shouldn't stop the display; fall back to defaults.
        }
        return new AppConfig();
    }

    public static void Save(AppConfig config, string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
