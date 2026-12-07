using LedSpeedDisplay;
using Xunit;

public class ProtocolTests
{
    [Fact]
    public void ParsesHello() =>
        Assert.Equal(new HelloMessage("2.0"), Protocol.Parse("HELLO LSD 2.0\r"));

    [Fact]
    public void IgnoresHelloFromOtherDevices() =>
        Assert.Null(Protocol.Parse("HELLO SOMETHINGELSE 1"));

    [Theory]
    [InlineData("TURBO 1", true)]
    [InlineData("TURBO 0", false)]
    public void ParsesTurbo(string line, bool on) =>
        Assert.Equal(new TurboMessage(on), Protocol.Parse(line));

    [Fact]
    public void ParsesLock() => Assert.Equal(new LockMessage(true), Protocol.Parse("LOCK 1"));

    [Theory]
    [InlineData("MODE CPU", StatMode.Cpu)]
    [InlineData("MODE GPU", StatMode.Gpu)]
    [InlineData("MODE NET", StatMode.Net)]
    [InlineData("MODE RAM", StatMode.Ram)]
    public void ParsesMode(string line, StatMode mode) =>
        Assert.Equal(new ModeMessage(mode), Protocol.Parse(line));

    [Theory]
    [InlineData("")]
    [InlineData("TURBO")]
    [InlineData("TURBO 2")]
    [InlineData("MODE DISK")]
    [InlineData("garbage")]
    [InlineData("NoTRBO")] // v1 firmware chatter
    public void RejectsJunk(string line) => Assert.Null(Protocol.Parse(line));

    [Fact]
    public void FormatsCommands()
    {
        Assert.Equal("VAL 3.96", Protocol.Value("3.96"));
        Assert.Equal("BRI 15", Protocol.Brightness(99));
        Assert.Equal("BRI 0", Protocol.Brightness(-3));
    }
}

public class DisplayFormatTests
{
    [Theory]
    [InlineData(3960, "3.96")]
    [InlineData(4999.9, "5.00")]
    [InlineData(800, "0.80")]
    [InlineData(9996, "10.0")]
    public void CpuGhz(double mhz, string expected) => Assert.Equal(expected, DisplayFormat.CpuGhz(mhz));

    [Theory]
    [InlineData(0, "0")]
    [InlineData(42.5, "43")]
    [InlineData(100, "100")]
    [InlineData(250, "100")]
    [InlineData(-5, "0")]
    public void Percent(double value, string expected) => Assert.Equal(expected, DisplayFormat.Percent(value));

    [Theory]
    [InlineData(0.04, "0.04")]
    [InlineData(9.999, "10.0")]
    [InlineData(12.53, "12.5")]
    [InlineData(99.96, "100")]
    [InlineData(940.2, "940")]
    [InlineData(999.6, "999")]
    [InlineData(2500, "999")]
    public void Mbps(double value, string expected) => Assert.Equal(expected, DisplayFormat.Mbps(value));

    [Fact]
    public void ResultsAlwaysFitThreeDigits()
    {
        for (double v = 0; v < 2000; v += 0.0137)
        {
            string text = DisplayFormat.ThreeDigits(v);
            Assert.True(text.Replace(".", "").Length <= 3, $"{v} -> {text}");
        }
    }
}

public class GpuMathTests
{
    private static KeyValuePair<string, double> S(string name, double v) => new(name, v);

    [Fact]
    public void SumsProcessesPerGpuAndTakesBusiest()
    {
        var samples = new[]
        {
            S("pid_100_luid_0x00000000_0x0000AAAA_phys_0_eng_0_engtype_3D", 30),
            S("pid_200_luid_0x00000000_0x0000AAAA_phys_0_eng_0_engtype_3D", 25),
            S("pid_300_luid_0x00000000_0x0000BBBB_phys_0_eng_0_engtype_3D", 40),
        };
        Assert.Equal(55, GpuMath.BusiestGpuPercent(samples));
    }

    [Fact]
    public void CapsAt100() =>
        Assert.Equal(100, GpuMath.BusiestGpuPercent([
            S("pid_1_luid_0x0_0x1_phys_0_eng_0_engtype_3D", 80),
            S("pid_2_luid_0x0_0x1_phys_0_eng_0_engtype_3D", 70),
        ]));

    [Fact]
    public void EmptyIsZero() => Assert.Equal(0, GpuMath.BusiestGpuPercent([]));
}

public class ConfigTests
{
    [Fact]
    public void RoundTripsAndNormalizes()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lsd-test-{Guid.NewGuid():N}.json");
        try
        {
            ConfigStore.Save(new AppConfig { Brightness = 40, Port = " ", LockNetworkAdapter = "Ethernet" }, path);
            var loaded = ConfigStore.Load(path);
            Assert.Equal(15, loaded.Brightness);
            Assert.Null(loaded.Port);
            Assert.Equal("Ethernet", loaded.LockNetworkAdapter);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BrokenFileGivesDefaults()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lsd-test-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.Equal(8, ConfigStore.Load(path).Brightness);
        }
        finally { File.Delete(path); }
    }
}

public class WledTests
{
    [Theory]
    [InlineData("10.10.101.22", "http://10.10.101.22/win&PL=10")]
    [InlineData("10.10.101.22/", "http://10.10.101.22/win&PL=10")]
    [InlineData(" http://wled.local ", "http://wled.local/win&PL=10")]
    public void BuildsPresetUrl(string address, string expected) =>
        Assert.Equal(expected, Wled.PresetUrl(address, 10).ToString());

    [Fact]
    public void NormalizeDropsBadPresets()
    {
        var c = new AppConfig { WledAddress = "  ", WledTurboOnPreset = 0, WledTurboOffPreset = 300 };
        c.Normalize();
        Assert.Null(c.WledAddress);
        Assert.Null(c.WledTurboOnPreset);
        Assert.Null(c.WledTurboOffPreset);
    }
}

public class ChipIdTests
{
    [Fact]
    public void HelloCarriesChipId() =>
        Assert.Equal(new HelloMessage("2.1", "24:6f:28:ab:cd:ef"), Protocol.Parse("HELLO LSD 2.1 id=24:6F:28:AB:CD:EF"));

    [Fact]
    public void OldHelloHasNoId() =>
        Assert.Equal(new HelloMessage("2.0", null), Protocol.Parse("HELLO LSD 2.0"));

    [Theory]
    [InlineData("24:6F:28:AB:CD:EF", "24:6f:28:ab:cd:ef")]
    [InlineData("246f28abcdef", "24:6f:28:ab:cd:ef")]
    [InlineData("24-6f-28-ab-cd-ef", "24:6f:28:ab:cd:ef")]
    [InlineData("24:6f:28", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizesChipIds(string? input, string? expected) =>
        Assert.Equal(expected, Protocol.NormalizeChipId(input));

    [Fact]
    public void ConfigNormalizesDeviceId()
    {
        var c = new AppConfig { DeviceId = "246F28ABCDEF" };
        c.Normalize();
        Assert.Equal("24:6f:28:ab:cd:ef", c.DeviceId);
    }
}
