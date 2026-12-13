namespace FFBeast.Core.Protocol;

/// <summary>
/// Full firmware identity tuple. Equality includes ReleaseType:
/// an unobserved ReleaseType is an unknown firmware even if Major/Minor/Patch match.
/// </summary>
public readonly record struct FirmwareVersion(byte ReleaseType, byte Major, byte Minor, byte Patch)
{
    public FirmwareReleaseTriplet Triplet => new(Major, Minor, Patch);

    public override string ToString() => $"{ReleaseType}/{Major}.{Minor}.{Patch}";
}

/// <summary>Release triplet without ReleaseType, used only for introduced-in comparisons.</summary>
public readonly record struct FirmwareReleaseTriplet(byte Major, byte Minor, byte Patch) : IComparable<FirmwareReleaseTriplet>
{
    public int CompareTo(FirmwareReleaseTriplet other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Patch.CompareTo(other.Patch);
    }

    public static bool operator <(FirmwareReleaseTriplet left, FirmwareReleaseTriplet right) => left.CompareTo(right) < 0;
    public static bool operator >(FirmwareReleaseTriplet left, FirmwareReleaseTriplet right) => left.CompareTo(right) > 0;
    public static bool operator <=(FirmwareReleaseTriplet left, FirmwareReleaseTriplet right) => left.CompareTo(right) <= 0;
    public static bool operator >=(FirmwareReleaseTriplet left, FirmwareReleaseTriplet right) => left.CompareTo(right) >= 0;
}
