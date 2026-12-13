namespace FFBeast.Core.Models;

/// <summary>
/// Exactly 64 payload bytes of a feature-report group (Report ID excluded), defensively copied.
/// The default struct value is explicitly invalid: <see cref="IsValid"/> is false and
/// <see cref="ToArray"/> throws instead of dereferencing a null backing array (M-01).
/// </summary>
public readonly struct RawPayload64
{
    private readonly byte[]? _data;

    public RawPayload64(ReadOnlySpan<byte> data)
    {
        if (data.Length != 64)
            throw new ArgumentException("Payload must be exactly 64 bytes.", nameof(data));
        _data = data.ToArray();
    }

    public bool IsValid => _data is { Length: 64 };
    public int Length => _data?.Length ?? 0;
    public ReadOnlySpan<byte> Span => _data is null ? default : _data;

    public byte[] ToArray()
        => _data is null
            ? throw new InvalidOperationException("Default RawPayload64 has no 64-byte payload.")
            : (byte[])_data.Clone();
}
