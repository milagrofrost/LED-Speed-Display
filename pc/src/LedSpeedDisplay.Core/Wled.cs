namespace LedSpeedDisplay;

public static class Wled
{
    /// <summary>
    /// The WLED HTTP API request that loads a preset, e.g. "http://10.10.101.22/win&amp;PL=10".
    /// Accepts a bare address ("10.10.101.22"), a host name, or a full URL.
    /// </summary>
    public static Uri PresetUrl(string address, int preset)
    {
        string baseUrl = address.Trim().TrimEnd('/');
        if (!baseUrl.Contains("://")) baseUrl = "http://" + baseUrl;
        return new Uri($"{baseUrl}/win&PL={preset}");
    }
}
