using System.Text.Json.Serialization;

namespace GMZOpt.Models;

public sealed class FactoryBackupState
{
    public string SchemaVersion { get; set; } = "2.0";
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool RestorePointAttempted { get; set; }
    public bool RestorePointCreated { get; set; }
    public string RestorePointStatus { get; set; } = "Pendente";

    public string OriginalPowerSchemeGuid { get; set; } = string.Empty;
    public string OriginalPowerSchemeName { get; set; } = string.Empty;
    public uint? OriginalPerfBoostModeAc { get; set; }
    public uint? OriginalPerfBoostModeDc { get; set; }
    public uint? OriginalCoreParkingMinCoresAc { get; set; }
    public uint? OriginalCoreParkingMinCoresDc { get; set; }

    public List<ServiceBackupEntry> Services { get; set; } = new();
    public List<NetworkDnsBackupEntry> NetworkAdapters { get; set; } = new();
    public MultimediaBackupEntry MultimediaProfile { get; set; } = new();
    public SystemTweaksBackupEntry SystemTweaks { get; set; } = new();
    public List<IfeoBackupEntry> ManagedIfeoEntries { get; set; } = new();

    public string IntegritySha256 { get; set; } = string.Empty;
}

public sealed class ServiceBackupEntry
{
    public string ServiceName { get; set; } = string.Empty;
    public int OriginalStartValue { get; set; } = 3; // 2=Auto, 3=Manual, 4=Disabled
    public int? OriginalDelayedAutoStart { get; set; }
    public bool WasRunning { get; set; }
    public bool Exists { get; set; } = true;
}

public sealed class NetworkDnsBackupEntry
{
    public uint InterfaceIndex { get; set; }
    public string InterfaceGuid { get; set; } = string.Empty;
    public string AdapterTypeDescription { get; set; } = string.Empty;
    public bool WasDnsDhcpEnabled { get; set; } = true;
    public List<string> OriginalDnsServers { get; set; } = new();
    public int? OriginalTcpAckFrequency { get; set; }
    public int? OriginalTcpNoDelay { get; set; }
    public string? AdapterClassSubKeyPath { get; set; }
    public int? OriginalPnPCapabilities { get; set; }
}

public sealed class MultimediaBackupEntry
{
    public int? NetworkThrottlingIndex { get; set; }
    public int? SystemResponsiveness { get; set; }
    public int? GameDvrFseBehaviorMode { get; set; }
    public int? GameDvrEnabled { get; set; }
    public int? AppCaptureEnabled { get; set; }
    public int? MmcssGamesGpuPriority { get; set; }
    public int? MmcssGamesPriority { get; set; }
    public string? MmcssGamesSchedulingCategory { get; set; }
    public string? MmcssGamesSfioPriority { get; set; }
}

public sealed class SystemTweaksBackupEntry
{
    public bool CapturedV2 { get; set; }
    public bool DoSvcExists { get; set; }
    public int DoSvcOriginalStart { get; set; } = 2;
    public bool DoSvcWasRunning { get; set; }
    public int? OriginalDoDownloadModePolicy { get; set; }

    public int? OriginalNtfsDisableLastAccessUpdate { get; set; }
    public string? OriginalKeyboardDelay { get; set; }
    public string? OriginalKeyboardSpeed { get; set; }
}

public sealed class IfeoBackupEntry
{
    public string ExecutableName { get; set; } = string.Empty;
    public bool PerfOptionsExistedBefore { get; set; }
    public int? PreviousCpuPriorityClass { get; set; }
    public int? PreviousIoPriority { get; set; }
}

public sealed class UserPreferences
{
    public bool OnboardingCompleted { get; set; }
    public DateTimeOffset? ConsentTimestampUtc { get; set; }
    public string SelectedProfile { get; set; } = "Custom";
    public bool PowerOptimized { get; set; }
    public bool ServicesOptimized { get; set; }
    public bool NetworkDnsOptimized { get; set; }
    public string SelectedDnsPreset { get; set; } = "Cloudflare (1.1.1.1)";
    public bool GraphicsIfeoOptimized { get; set; }
    public bool MemorySaverActive { get; set; }
    public bool GpuTurboActive { get; set; }

    // Configurações do Aplicativo (V2: System Tray e Inicialização com o Windows)
    public bool KeepInBackgroundTray { get; set; }
    public bool StartWithWindows { get; set; }

    // Grelha de Ajustes de Sistema (V2)
    public string SelectedTweaksQuickProfile { get; set; } = "Padrão"; // Padrão | Alto Desempenho | Personalizado
    public bool TweakDisableDeliveryOpt { get; set; }
    public bool TweakDisableNicPowerSaving { get; set; }
    public bool TweakDisableNtfsLastAccess { get; set; }
    public bool TweakFastKeyboardRepeat { get; set; }
    public bool TweakDisableXboxGameBarCapture { get; set; }
    public bool TweakMmcssGamesPriority { get; set; }
    public bool TweakTcpAckFrequency { get; set; }
    public bool TweakTcpNoDelay { get; set; }

    // Automação de RAM e Lista de Permissões (V2)
    public bool AutoPurgeOnGameStart { get; set; }
    public bool AutoPurgeOnRamThreshold { get; set; }
    public int RamPurgeThresholdPercent { get; set; } = 85;
    public List<string> RamAllowlistProcesses { get; set; } = new()
    {
        "Discord.exe",
        "obs64.exe",
        "chrome.exe",
        "msedge.exe",
        "brave.exe",
        "Spotify.exe",
        "steam.exe"
    };

    public List<string> TargetGameExecutables { get; set; } = new()
    {
        "cs2.exe",
        "VALORANT-Win64-Shipping.exe",
        "FortniteClient-Win64-Shipping.exe",
        "project8.exe",
        "RustClient.exe",
        "cod.exe"
    };

    [JsonIgnore]
    public bool IsFirstAccess => !OnboardingCompleted;
}
