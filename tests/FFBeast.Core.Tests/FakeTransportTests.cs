namespace FFBeast.Core.Tests;

public sealed class FakeTransportTests
{
    private static byte[] Buffer(byte reportId, byte marker)
    {
        var b = new byte[65];
        b[0] = reportId;
        b[1] = marker;
        return b;
    }

    [Fact]
    public void FeatureReports_AreServedFifoPerReportId()
    {
        var fake = new FakeTransport();
        fake.EnqueueFeatureReport(0x22, Buffer(0x22, 1));
        fake.EnqueueFeatureReport(0x22, Buffer(0x22, 2));
        fake.EnqueueFeatureReport(0x21, Buffer(0x21, 3));

        Assert.Equal(1, fake.GetFeatureReport(0x22)[1]);
        Assert.Equal(3, fake.GetFeatureReport(0x21)[1]);
        Assert.Equal(2, fake.GetFeatureReport(0x22)[1]);
        Assert.Throws<InvalidOperationException>(() => fake.GetFeatureReport(0x22));
    }

    [Fact]
    public void SentReports_AreCapturedAsCopies()
    {
        var fake = new FakeTransport();
        byte[] outgoing = Buffer(0xA3, 0x14);
        fake.SendOutputReport(outgoing);
        outgoing[1] = 0xFF;

        Assert.Equal(0x14, fake.SentReports[0][1]);
    }

    [Fact]
    public void Disconnect_RaisesOnce_AndBlocksSending()
    {
        var fake = new FakeTransport();
        int raised = 0;
        fake.Disconnected += (_, _) => raised++;

        fake.Disconnect();
        fake.Disconnect();

        Assert.False(fake.IsConnected);
        Assert.Equal(1, raised);
        Assert.Throws<InvalidOperationException>(() => fake.SendOutputReport(Buffer(0xA3, 0x14)));
    }

    [Fact]
    public void FeatureReadAfterDisconnect_Throws_AndOrdinaryTelemetryIsProhibited()
    {
        var fake = new FakeTransport();
        fake.EnqueueFeatureReport(0x22, Buffer(0x22, 1));
        byte[]? received = null;
        fake.InputReceived += (_, data) => received = data;

        fake.Disconnect();

        Assert.Throws<InvalidOperationException>(() => fake.GetFeatureReport(0x22));
        Assert.Throws<InvalidOperationException>(() => fake.EmitInputReport(Buffer(0xA3, 7)));

        // Explicit late-event modelling remains possible and is visibly separate:
        fake.EmitLateInputReport(Buffer(0xA3, 7));
        Assert.NotNull(received);
        Assert.Equal(7, received![1]);
    }

    [Fact]
    public void InputReports_AreEmittedAsCopies()
    {
        var fake = new FakeTransport();
        byte[]? received = null;
        fake.InputReceived += (_, data) => received = data;

        byte[] report = Buffer(0xA3, 7);
        fake.EmitInputReport(report);
        report[1] = 99;

        Assert.NotNull(received);
        Assert.Equal(7, received![1]);
    }
}
