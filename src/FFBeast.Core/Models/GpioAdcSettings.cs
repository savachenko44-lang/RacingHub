namespace FFBeast.Core.Models;

public sealed class GpioSettings
{
    private readonly byte[] _pinModes;
    private readonly byte[] _buttonModes;

    public GpioSettings(int extensionMode, byte[] pinModes, byte[] buttonModes, int spiMode, int spiLatchMode, int spiLatchDelay, int spiClkPulseLength, RawPayload64 raw)
    {
        ArgumentNullException.ThrowIfNull(pinModes);
        ArgumentNullException.ThrowIfNull(buttonModes);
        if (pinModes.Length != 10) throw new ArgumentException("PinModes must have exactly 10 entries.", nameof(pinModes));
        if (buttonModes.Length != 32) throw new ArgumentException("ButtonModes must have exactly 32 entries.", nameof(buttonModes));
        ExtensionMode = extensionMode;
        _pinModes = (byte[])pinModes.Clone();
        _buttonModes = (byte[])buttonModes.Clone();
        SpiMode = spiMode;
        SpiLatchMode = spiLatchMode;
        SpiLatchDelay = spiLatchDelay;
        SpiClkPulseLength = spiClkPulseLength;
        Raw = raw;
    }

    public int ExtensionMode { get; }
    public byte[] PinModes => (byte[])_pinModes.Clone();
    public byte[] ButtonModes => (byte[])_buttonModes.Clone();
    public int SpiMode { get; }
    public int SpiLatchMode { get; }
    public int SpiLatchDelay { get; }
    public int SpiClkPulseLength { get; }
    public RawPayload64 Raw { get; }
}

public sealed class AdcSettings
{
    private readonly ushort[] _axisMin;
    private readonly ushort[] _axisMax;
    private readonly byte[] _smoothing;
    private readonly byte[] _toButtonLow;
    private readonly byte[] _toButtonHigh;
    private readonly byte[] _invert;

    public AdcSettings(ushort[] axisMin, ushort[] axisMax, byte[] smoothing, byte[] toButtonLow, byte[] toButtonHigh, byte[] invert, RawPayload64 raw)
    {
        ArgumentNullException.ThrowIfNull(axisMin);
        ArgumentNullException.ThrowIfNull(axisMax);
        ArgumentNullException.ThrowIfNull(smoothing);
        ArgumentNullException.ThrowIfNull(toButtonLow);
        ArgumentNullException.ThrowIfNull(toButtonHigh);
        ArgumentNullException.ThrowIfNull(invert);
        if (axisMin.Length != 3 || axisMax.Length != 3 || smoothing.Length != 3 || toButtonLow.Length != 3 || toButtonHigh.Length != 3 || invert.Length != 3)
            throw new ArgumentException("All ADC arrays must have exactly 3 entries.");
        _axisMin = (ushort[])axisMin.Clone();
        _axisMax = (ushort[])axisMax.Clone();
        _smoothing = (byte[])smoothing.Clone();
        _toButtonLow = (byte[])toButtonLow.Clone();
        _toButtonHigh = (byte[])toButtonHigh.Clone();
        _invert = (byte[])invert.Clone();
        Raw = raw;
    }

    public ushort[] AxisMin => (ushort[])_axisMin.Clone();
    public ushort[] AxisMax => (ushort[])_axisMax.Clone();
    public byte[] Smoothing => (byte[])_smoothing.Clone();
    public byte[] ToButtonLow => (byte[])_toButtonLow.Clone();
    public byte[] ToButtonHigh => (byte[])_toButtonHigh.Clone();
    public byte[] Invert => (byte[])_invert.Clone();
    public RawPayload64 Raw { get; }
}
