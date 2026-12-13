namespace RacingHub.App.ViewModels;

/// <summary>
/// Display conversions for the Main page (E8.2). Protocol scales (PROTOCOL_SPEC §6):
/// position/torque raw −10000..+10000; angle = raw × MotionRange / 20000 degrees;
/// torque percent = raw / 100. Torque is never converted to a measured N·m value;
/// the estimate is a local calculation from the user-configured motor maximum (D01).
/// </summary>
public static class TelemetryMath
{
    public static double? AngleDegrees(short positionRaw, long? motionRangeDegrees)
    {
        if (motionRangeDegrees is null or <= 0)
        {
            return null;
        }

        return positionRaw * motionRangeDegrees.Value / 20000.0;
    }

    public static long RoundWholeDegrees(double angleDegrees) =>
        (long)Math.Round(angleDegrees, MidpointRounding.AwayFromZero);

    public static double TorquePercent(short torqueRaw) => torqueRaw / 100.0;

    public static double EstimateTorqueNm(double motorMaxTorqueNm, long powerLimitPercent) =>
        motorMaxTorqueNm * powerLimitPercent / 100.0;
}
