namespace OpenPerf.Core.Models;

public enum PawnIoStatus
{
    NotInstalled,
    InstalledDisabled,
    Active,
    UnsupportedPlatform
}

public enum OverlayCorner
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3,
    TopCenter = 4
}

public enum OverlayFontSize
{
    Small,
    Medium,
    Large
}

public sealed record StorageDriveSpec(string Model, double CapacityBytes, string BusType);

public sealed record DisplaySpec(string Name, int WidthPixels, int HeightPixels, int RefreshHz, bool IsPrimary);

public sealed record GpuSpec(string Name, double VramBytes, bool IsIntegrated);

public sealed record SystemHardwareSpecs(
    string CpuName,
    int CpuPhysicalCores,
    int CpuLogicalThreads,
    int CpuNominalMhz,
    GpuSpec[] Gpus,
    double TotalRamBytes,
    string? MotherboardName,
    StorageDriveSpec[] StorageDrives,
    DisplaySpec[] Displays,
    string OsName);
