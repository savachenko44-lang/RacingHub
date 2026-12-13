using RacingPedals.Core;

namespace RacingPedals.Core.Tests;

public sealed class PedalProtocolTests
{
    [Fact]
    public void ReadFields_DuplicateKey_IsFormatError()
    {
        Assert.Null(PedalProtocol.ReadFields("a=1 a=2"));
        Assert.NotNull(PedalProtocol.ReadFields("a=1 b=2"));
    }

    [Fact]
    public void TryPedal_FullAndStream_RangesEnforced()
    {
        var fields = PedalProtocol.ReadFields(
            "rawB=10 axB=20 zB=0 sB=1500000 dB=30 cB=4 customB=0,1,2,3,4,5,6,7,8 validB=1");
        Assert.True(PedalProtocol.TryPedal(fields!, "B", full: true, out var pedal));
        Assert.Equal(1500000, pedal.Span);
        Assert.Equal(30, pedal.Deadzone);

        var badValid = PedalProtocol.ReadFields("rawB=10 axB=20 zB=0 validB=0");
        Assert.False(PedalProtocol.TryPedal(badValid!, "B", full: false, out _));

        var badDz = PedalProtocol.ReadFields(
            "rawB=10 axB=20 zB=0 sB=1500000 dB=31 cB=0 customB=0,1,2,3,4,5,6,7,8 validB=1");
        Assert.False(PedalProtocol.TryPedal(badDz!, "B", full: true, out _));
    }

    [Fact]
    public void ProbeData_Classifications()
    {
        string ok = PedalTestData.FullData();
        Assert.Equal(PedalProbeResult.Ok, PedalProtocol.ProbeData(ok));

        string badProto = ok.Replace("proto=2.0.0", "proto=9.9.9");
        Assert.Equal(PedalProbeResult.Incompatible, PedalProtocol.ProbeData(badProto));

        string badAxmax = ok.Replace("axmax=65535", "axmax=32767");
        Assert.Equal(PedalProbeResult.Incompatible, PedalProtocol.ProbeData(badAxmax));

        string missing = ok.Replace("known=3 ", "");
        Assert.Equal(PedalProbeResult.FormatError, PedalProtocol.ProbeData(missing));

        string unsavedNonFactory = PedalTestData.FullData(saved: 0, known: 0, maxknown: 0, gen: 0, cs: 0, szB: 5);
        Assert.Equal(PedalProbeResult.FormatError, PedalProtocol.ProbeData(unsavedNonFactory));
    }

    [Theory]
    [InlineData("2.0.0", true)]
    [InlineData("1.0", true)]
    [InlineData(".", false)]
    [InlineData("1..1", false)]
    [InlineData("1.", false)]
    [InlineData("abc", false)]
    [InlineData("1", false)]
    public void IsValidVersion_Strict(string version, bool expected)
        => Assert.Equal(expected, PedalProtocol.IsValidVersion(version));

    [Fact]
    public void CurveMath_OriginalFormulas()
    {
        int[] linear = PedalProtocol.LinearPoints();
        Assert.Equal(0, linear[0]);
        Assert.Equal(PedalProtocol.AxisMax, linear[^1]);
        Assert.Equal(9, linear.Length);

        Assert.Equal(PedalProtocol.AxisMax, PedalProtocol.RawToAxis(1500000, 0, 1500000));
        Assert.Equal(0, PedalProtocol.RawToAxis(-5, 0, 1500000));
        Assert.Equal(32768, PedalProtocol.RawToAxis(750000, 0, 1500000));

        Assert.Equal(50, PedalProtocol.AxisPercentValue(PedalProtocol.AxisMax / 2));
        Assert.Equal(0f, PedalProtocol.DeadzoneRatio(1000, 0));
        Assert.Equal(0.3f, PedalProtocol.DeadzoneRatio(1000, 30), 5);

        // Built-in arrays mirror the firmware (endpoints + 9 points).
        foreach (bool gas in new[] { false, true })
            for (int id = 1; id <= 3; id++)
            {
                int[] pts = PedalProtocol.PresetPoints(gas, id)!;
                Assert.Equal(9, pts.Length);
                Assert.Equal(0, pts[0]);
                Assert.Equal(PedalProtocol.AxisMax, pts[^1]);
            }

        Assert.Equal([0, 1602, 6086, 14094, 22422, 32031, 42281, 53172, 65535],
            PedalProtocol.PresetPoints(false, 1)!);
        Assert.Equal([0, 5766, 14735, 26906, 38437, 48687, 56375, 61500, 65535],
            PedalProtocol.PresetPoints(true, 1)!);
    }

    [Fact]
    public void CommandBuilders_OriginalFormats()
    {
        Assert.Equal("SETCURVE B 0,1,2,3,4,5,6,7,8 4",
            PedalProtocol.SetCurveCommand(false, [0, 1, 2, 3, 4, 5, 6, 7, 8], 4));
        Assert.Equal("SET dzB=2 dzT=0 curveB=4 curveT=0",
            PedalProtocol.ApplyCommand(2, 0, 4, 0));
    }
}
