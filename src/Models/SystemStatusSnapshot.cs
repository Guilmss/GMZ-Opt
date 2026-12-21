namespace GMZOpt.Models;

public sealed class SystemStatusSnapshot
{
    public string OsCaption { get; init; } = "Windows 10/11 (x64)";
    public string CpuName { get; init; } = "Processador x64";
    public int CpuCores { get; init; }
    public int CpuThreads { get; init; }
    public uint CpuLoadPercent { get; init; }
    public double CpuPerformanceBoostPercent { get; init; } = 100.0;
    public double? CpuTemperatureCelsius { get; init; }
    public string CpuThermalSource { get; init; } = string.Empty;

    public string GpuName { get; init; } = "GPU DirectX";
    public double GpuDedicatedVramGb { get; init; }
    public double GpuSharedVramGb { get; init; }
    public double? GpuTemperatureCelsius { get; init; }
    public uint? GpuLoadPercent { get; init; }
    public string GpuSensorSource { get; init; } = string.Empty;

    public uint RamLoadPercent { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }

    public uint DisplayRefreshRateHz { get; init; }
    public string DisplaySummary { get; init; } = string.Empty;

    public string ActivePowerPlanName { get; init; } = "Equilibrado";
    public double TimerResolutionMs { get; init; } = 15.625;

    public string ActiveDnsSummary { get; init; } = "Automático (DHCP)";

    public IReadOnlyList<ServiceLiveStatus> TrackedServices { get; init; } = Array.Empty<ServiceLiveStatus>();
}

public sealed record ServiceLiveStatus(
    string ServiceName,
    string FriendlyTitle,
    string StatusText,
    bool IsRunning,
    string StartModeText);
