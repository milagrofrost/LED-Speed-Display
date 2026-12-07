using System.Security.Cryptography;
using System.Text.Json;

namespace LedSpeedDisplay.Service;

/// <summary>The display firmware image installed alongside the service (firmware\firmware.json + .bin).</summary>
internal static class FirmwareBundle
{
    private static string? FindDir()
    {
        foreach (string candidate in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "firmware"),
            // Running from a source checkout: firmware\release in the repo.
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "firmware", "release")),
        })
        {
            if (File.Exists(Path.Combine(candidate, "firmware.json"))) return candidate;
        }
        return null;
    }

    public static (FirmwareInfo Info, string Image)? Load()
    {
        string? dir = FindDir();
        if (dir is null) return null;
        var info = JsonSerializer.Deserialize<FirmwareInfo>(File.ReadAllText(Path.Combine(dir, "firmware.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (info is null || string.IsNullOrEmpty(info.File)) return null;
        string image = Path.Combine(dir, info.File);
        return File.Exists(image) ? (info, image) : null;
    }

    /// <summary>Checks the image against its recorded SHA-256 so a damaged file is never flashed.</summary>
    public static bool Verify(FirmwareInfo info, string image)
    {
        using var stream = File.OpenRead(image);
        string actual = Convert.ToHexString(SHA256.HashData(stream));
        return string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
