using System.Buffers.Binary;
using FFBeast.Probe.Minimal;

namespace FFBeast.Probe.Minimal.Tests;

internal sealed class FakeMinimalStream : IMinimalStream
{
    public Action<Span<byte>>? GetFeatureBehavior { get; set; }
    public Action? DisposeBehavior { get; set; }
    public ManualResetEventSlim GetFeatureEntered { get; } = new(false);
    public int GetFeatureCount;
    public int DisposeCount;

    public void GetFeature(Span<byte> buffer)
    {
        Interlocked.Increment(ref GetFeatureCount);
        GetFeatureEntered.Set();
        if (GetFeatureBehavior is not null)
            GetFeatureBehavior(buffer);
    }

    public void Dispose()
    {
        Interlocked.Increment(ref DisposeCount);
        DisposeBehavior?.Invoke();
    }
}

internal sealed class FakeMinimalCandidate : IMinimalCandidate
{
    private readonly Func<Task<IMinimalStream>> _open;

    public FakeMinimalCandidate(Func<Task<IMinimalStream>> open, string fingerprint = "3ccbe66b", bool isStrict = true)
    {
        _open = open;
        Fingerprint = fingerprint;
        IsStrict = isStrict;
    }

    public int VendorId => 0x045B;
    public int ProductId => 0x59D7;
    public int UsagePage => 0xFF72;
    public int Usage => 0xA1;
    public int MaxInput => 65;
    public int MaxOutput => 65;
    public int MaxFeature => 65;
    public string Fingerprint { get; }
    public bool IsStrict { get; }
    public int OpenCount { get; private set; }

    public Task<IMinimalStream> OpenAsync()
    {
        OpenCount++;
        return _open();
    }
}

internal sealed class FakeMinimalEnvironment(Func<Task<IReadOnlyList<IMinimalCandidate>>> enumerate) : IMinimalEnvironment
{
    public int EnumerateCount { get; private set; }

    public Task<IReadOnlyList<IMinimalCandidate>> EnumerateAsync()
    {
        EnumerateCount++;
        return enumerate();
    }
}

internal static class LicenseBuffers
{
    public static byte[] Valid025(bool registered = true, byte release = 1, byte major = 26, byte minor = 1, byte patch = 1)
    {
        var buffer = new byte[65];
        buffer[0] = 0x25;
        buffer[1] = release;
        buffer[2] = major;
        buffer[3] = minor;
        buffer[4] = patch;
        PutU32(buffer, 4, 0x5EED0001);
        PutU32(buffer, 8, 0x5EED0002);
        PutU32(buffer, 12, 0x5EED0003);
        PutU32(buffer, 16, 0x5EED0011);
        PutU32(buffer, 20, 0x5EED0012);
        PutU32(buffer, 24, 0x5EED0013);
        buffer[1 + 28] = registered ? (byte)1 : (byte)0;
        return buffer;
    }

    public static void Fill(Span<byte> destination, byte[] source) => source.AsSpan().CopyTo(destination);

    private static void PutU32(byte[] buffer, int payloadOffset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1 + payloadOffset, 4), value);
}
