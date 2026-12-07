namespace LedSpeedDisplay.Service;

/// <summary>Tells a WLED controller to load a preset. Runs in the background so a slow or offline WLED never holds up the display.</summary>
internal static class WledClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public static void TriggerPreset(string address, int preset, ILogger log) =>
        _ = SendAsync(address, preset, log);

    public static async Task<string?> SendAsync(string address, int preset, ILogger log)
    {
        Uri url;
        try { url = Wled.PresetUrl(address, preset); }
        catch (UriFormatException) { return $"\"{address}\" isn't a valid WLED address."; }

        try
        {
            using var response = await Http.GetAsync(url);
            if (response.IsSuccessStatusCode)
            {
                log.LogInformation("WLED preset {Preset} sent to {Address}", preset, address);
                return null;
            }
            log.LogWarning("WLED at {Address} answered {Status}", address, (int)response.StatusCode);
            return $"WLED answered {(int)response.StatusCode}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("Couldn't reach WLED at {Address}: {Message}", address, ex.Message);
            return $"Couldn't reach WLED at {address}.";
        }
    }
}
