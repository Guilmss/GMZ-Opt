using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using GMZOpt.Helpers;
using GMZOpt.Services;
using GMZOpt.Models;
using GMZOpt.Views;

namespace GMZOpt.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly BackupRestoreManager _backupManager;
    private readonly HardwareMonitorService _hardwareMonitor;
    private readonly HardwareScanner _hardwareScanner;
    private readonly AutoProfileEngine _autoProfileEngine;
    private readonly SystemOptimizerService _optimizerService;
    private readonly SystemTweaksService _systemTweaksService;
    private readonly MemoryAutomationService _memoryAutomationService;
    private readonly SystemCleaner _systemCleaner;
    private readonly CompetitiveBoost _competitiveBoost;
    private readonly TurboMode _turboMode;
    private readonly HardwareBenchmark _hardwareBenchmark;
    private readonly NetworkOptimizer _networkOptimizer;
    private readonly SafetyWatchdog _safetyWatchdog;
    private readonly GamePresetManager _gamePresetManager;
    private readonly UpdateService _updateService;

    private CancellationTokenSource? _cpuBenchCts;
    private UserPreferences _preferences = new();
    private FactoryBackupState? _factoryBackup;
    private HardwareScanReport? _lastScanReport;
    private AutoCalibrationResult? _lastCalibration;
    private CleanerAnalysisReport? _lastCleanerAnalysis;
    private List<GamePresetProfile> _presetProfiles = new();
    private double _detectedTotalRamGb = 16.0;
    private double _latestCpuBoostPercent = 100.0;
    private double? _lastUiValidGpuTempC;
    private double? _lastUiValidCpuTempC;
    private int _automationEvalTickCounter;

    private string _currentSection = "Dashboard";
    private string _statusBannerText = "Pronto • Operação 100% Local (Zero Telemetria LGPD)";
    private bool _isStatusOk = true;
    private bool _isBusy;

    // Medidores Circulares (Gauges: CPU, RAM, Temperatura / Boost CPU)
    private double _cpuGaugePercentage;
    private string _cpuGaugeDisplay = "0%";
    private string _cpuGaugeSubtitle = "Escaneando CPU...";

    private double _ramGaugePercentage;
    private string _ramGaugeDisplay = "0%";
    private string _ramGaugeSubtitle = "Escaneando RAM...";

    private string _tempGaugeTitle = "BOOST CPU";
    private double _tempGaugePercentage = 70.0;
    private string _tempGaugeDisplay = "100%";
    private string _tempGaugeSubtitle = "% Desempenho / Boost CPU";
    private bool _isTemperatureHigh;

    // Especificações detalhadas (HardwareScanner)
    private string _osCaption = "Detectando Windows...";
    private string _cpuVendorBadge = "CPU";
    private string _cpuName = "Detectando CPU...";
    private string _cpuSpecs = "-- núcleos";
    private uint _cpuLoadPercent;

    private string _gpuVendorBadge = "DXGI";
    private string _gpuName = "Detectando GPU via DXGI...";
    private string _gpuVramText = "-- GB VRAM";
    private bool _isIntegratedGpuOnly;

    private uint _ramLoadPercent;
    private string _ramUsageText = "-- / -- GB";
    private string _ramHardwareSpecText = "-- GB • -- pentes @ -- MHz";

    private string _displaySpecText = "----x---- @ -- Hz";
    private string _storageSpecText = "Detectando disco...";

    private string _activePowerPlan = "Equilibrado";
    private string _timerResolutionText = "15.625 ms";
    private string _activeDnsSummary = "Automático (DHCP)";

    // Apresentação Bento-Grid V3 (Visão Geral)
    private string _cpuChipBrandLabel = "CPU x64";
    private bool _isLowLatencyTimerActive;
    private string _ramDdrGenerationLabel = "DDR";
    private string _ramFrequencyDisplay = "-- MHz";
    private string _ramStatusBadgeText = "ESTÁVEL";
    private int _bentoGpuModeIndex;

    // Auto-Calibração (AutoProfileEngine)
    private string _calibratedTierName = "Calibrando...";
    private string _calibratedTierDescription = "Analisando especificações locais do hardware...";
    private bool _memorySaverEnabled;
    private string _memorySaverBadgeText = "Padrão";
    private bool _gpuTurboEnabled;
    private bool _isGpuTurboAllowed = true;
    private string _gpuTurboStatusText = "Verificando GPU...";
    private bool _hasHardwareAlerts;

    // Compliance & Backup
    private bool _isAdmin;
    private bool _isAntiCheatCompliant = true;
    private string _complianceBadgeText = "User-Mode OK • Anti-Cheat Safe";
    private string _backupCreatedAtText = "Pendente";
    private string _originalPowerBackupText = "--";
    private string _restorePointStatusText = "Verificando...";
    private string _backupHashShort = "--";

    // Toggles de Módulos Gerais & Configurações do Aplicativo (V2)
    private bool _suppressToggleCallbacks;
    private bool _powerOptimized;
    private bool _servicesOptimized;
    private bool _networkDnsOptimized;
    private string _selectedDnsPreset = "Cloudflare (1.1.1.1)";
    private bool _graphicsIfeoOptimized;

    private bool _keepInBackgroundTray;
    private bool _startWithWindows;

    // Grelha de Ajustes de Sistema (V2)
    private string _selectedTweaksQuickProfile = "Padrão";

    // Automação de Memória RAM e Lista de Permissões (V2)
    private bool _autoPurgeOnGameStart;
    private bool _autoPurgeOnRamThreshold;
    private int _ramPurgeThresholdPercent = 85;
    private string _newAllowlistExeInput = string.Empty;
    private string _memoryAutomationStatusText = "Nenhuma limpeza automática disparada nesta sessão.";

    // Aba Limpeza Clean (SystemCleaner — Fluxo de 2 Passos)
    private bool _cleanSystemTempSelected = true;
    private bool _cleanGpuShadersSelected;
    private bool _cleanLogsRecycleSelected = true;
    private bool _cleanBrowsersLaunchersSelected = true;

    private string _cleanSystemTempSizeText = "Aguardando análise";
    private string _cleanGpuShadersSizeText = "Não marcado (opcional)";
    private string _cleanLogsRecycleSizeText = "Aguardando análise";
    private string _cleanBrowsersLaunchersSizeText = "Aguardando análise";

    private string _cleanerTotalSizeBadge = "0,0 MB";
    private string _cleanerStepStatusText = "Passo 1: Clique em 'Analisar Lixo' para calcular o espaço recuperável (> 24h).";
    private bool _isCleanerBusy;
    private bool _canCleanNow;

    // Aba Modo Turbo (CompetitiveBoost + TurboMode + SafetyWatchdog)
    private uint _detectedGpuVendorId;
    private string _dynamicCpuBoostLabel = "Intel Turbo Boost / AMD PBO";
    private string _officialGpuSdkStatusText = "Verificando NVAPI / ADLX...";
    private string _turboLiveThermalSummary = "CPU: -- • GPU: --";

    private int _selectedCpuBoostLevelIndex = 2;
    private bool _turboLockTimer05Ms = true;
    private bool _turboPauseDynamicServices = true;
    private bool _turboApplySafeIfeo = true;
    private bool _turboUnlockGpuPowerLimit = true;
    private bool _turboApplyGpuFanMin75;

    private string _selectedTurboGameExe = "cs2.exe";
    private string _optionalGameLaunchPath = string.Empty;
    private string _turboSessionStatusText = "Pronto para sessão competitiva • Auto-Rollback e Kill-Switch (85°C CPU / 83°C GPU) armados.";
    private string _presetsHeaderSummaryText = "11 jogos competitivos pré-cadastrados + argumentos recomendados e compartilhamento Discord (.json).";

    // Aba Teste de Hardware (HardwareBenchmark)
    private bool _isCpuBenchRunning;
    private double _cpuBenchProgressPercent;
    private string _cpuBenchStatusText = "Pronto • Carga controlada de 30s com corte térmico imediato se CPU ≥ 85 °C.";

    private bool _isTimerBenchRunning;
    private string _timerBenchBeforeText = "Antes (Padrão): -- ms • Jitter ±-- ms";
    private string _timerBenchAfterText = "Depois (0.5 ms): -- ms • Jitter ±-- ms";
    private string _timerBenchSummaryText = "Clique em 'Medir Jitter do Timer' para comparar a precisão real via Stopwatch.GetTimestamp().";

    private bool _isSsdBenchRunning;
    private double _ssdBenchProgressPercent;
    private string _ssdReadSpeedText = "-- MB/s";
    private string _ssdWriteSpeedText = "-- MB/s";
    private string _ssdBenchSummaryText = "Arquivo temporário sequencial de 256 MB (FileOptions.WriteThrough), removido imediatamente após o teste.";

    // Aba Rede & DNS (NetworkOptimizer — Sem Proxy)
    private bool _isDnsBenchRunning;

    private string _pingTargetHostInput = "1.1.1.1";
    private bool _isPingTestRunning;
    private double _pingTestProgressPercent;
    private string _pingAverageDisplay = "-- ms";
    private string _pingJitterDisplay = "±-- ms";
    private string _pingLossDisplay = "0,0%";
    private string _pingStatusSummaryText = "Dispara 30 pings assíncronos neutros (0 telemetria LGPD) para medir estabilidade real da rota.";

    private bool _isSpeedTestRunning;
    private double _speedTestProgressPercent;
    private string _speedDownloadDisplay = "-- Mbps";
    private string _speedHandshakeDisplay = "-- ms";
    private string _speedStabilityDisplay = "--%";
    private string _speedTestSummaryText = "Mede velocidade de download e consistência do fluxo HTTPS diretamente em memória RAM (User-Mode).";

    // Atualização Opcional via GitHub Releases (Somente em Configurações do Aplicativo)
    private GitHubReleaseUpdateInfo? _availableUpdateInfo;
    private bool _isCheckingForUpdates;
    private bool _isUpdateAvailable;
    private bool _isUpdateDownloading;
    private double _updateDownloadProgressPercent;
    private string _updateStatusText = $"Versão instalada: {UpdateService.GetCurrentAppVersionDisplay()} • Atualizações manuais e opcionais.";
    private string _updateActionButtonText = "Atualizar Agora";
    private string _updateReleaseNotesText = string.Empty;

    public event Action<bool>? TrayVisibilityChanged;
    public event Action<bool>? TurboSessionStateChanged;
    public event Action<string, string>? TrayNotificationRequested;
    public event Action? UpdateShutdownRequested;

    public MainViewModel()
    {
        _backupManager = new BackupRestoreManager();
        _hardwareMonitor = new HardwareMonitorService();
        _hardwareScanner = new HardwareScanner();
        _autoProfileEngine = new AutoProfileEngine();
        _optimizerService = new SystemOptimizerService(_backupManager);
        _systemTweaksService = new SystemTweaksService(_backupManager);
        _memoryAutomationService = new MemoryAutomationService();
        _systemCleaner = new SystemCleaner();
        _competitiveBoost = new CompetitiveBoost(_backupManager);
        _turboMode = new TurboMode();
        _hardwareBenchmark = new HardwareBenchmark();
        _networkOptimizer = new NetworkOptimizer(_backupManager);
        _safetyWatchdog = new SafetyWatchdog(_competitiveBoost, _turboMode);
        _gamePresetManager = new GamePresetManager();
        _updateService = new UpdateService();

        DnsBenchmarkItems = new ObservableCollection<DnsBenchmarkEntry>
        {
            new(NetworkOptimizer.ProviderCloudflare, "Cloudflare DNS (1.1.1.1 / 1.0.0.1)", "1.1.1.1", new[] { "1.1.1.1", "1.0.0.1" }, true, 0, 0, false),
            new(NetworkOptimizer.ProviderGoogle, "Google Public DNS (8.8.8.8 / 8.8.4.4)", "8.8.8.8", new[] { "8.8.8.8", "8.8.4.4" }, true, 0, 0, false),
            new(NetworkOptimizer.ProviderQuad9, "Quad9 Security (9.9.9.9 / 149.112.112.112)", "9.9.9.9", new[] { "9.9.9.9", "149.112.112.112" }, true, 0, 0, false),
            new(NetworkOptimizer.ProviderIspAuto, "DHCP Automático (Provedor ISP)", "DHCP", null, true, 0, 0, false)
        };
        TrackedServices = new ObservableCollection<ServiceLiveStatus>();
        ManagedExecutables = new ObservableCollection<string>();
        RamAllowlistProcesses = new ObservableCollection<string>();
        SystemTweakCards = new ObservableCollection<SystemTweakCardViewModel>();
        GamePresets = new ObservableCollection<GamePresetItemViewModel>();
        HardwareAlerts = new ObservableCollection<HardwareVisualAlert>();
        AuditLogs = new ObservableCollection<string>();

        LocalLogger.EntryLogged += OnEntryLogged;

        ApplyRecommendedCommand = new AsyncRelayCommand(_ => ApplyCalibratedProfileAsync());
        RescanHardwareCommand = new AsyncRelayCommand(_ => RunFullHardwareScanAndCalibrateAsync(forceRescan: true));
        AnalyzeJunkCommand = new AsyncRelayCommand(_ => AnalyzeJunkAsync(), _ => !IsCleanerBusy && HasAnyCleanerCategorySelected());
        CleanJunkNowCommand = new AsyncRelayCommand(_ => CleanJunkNowAsync(), _ => CanCleanNow && !IsCleanerBusy);
        BrowseTurboGameCommand = new RelayCommand(_ => BrowseTurboGameExecutable());
        ApplyTurboPreviewCommand = new AsyncRelayCommand(_ => ApplyTurboInWindowPreviewAsync(), _ => !IsBusy);
        RollbackTurboPreviewCommand = new RelayCommand(_ => RollbackTurboInWindowPreview());
        OptimizeAndPlayCommand = new AsyncRelayCommand(param => ExecuteOptimizeAndPlayZero24hAsync(param as Window), _ => !IsBusy);

        // Comandos Grelha de Ajustes de Sistema (V2)
        ApplyTweaksQuickProfileCommand = new AsyncRelayCommand(param => ApplyTweaksQuickProfileUiAsync(param as string), _ => !IsBusy);

        // Comandos Memória & Automação de RAM (V2)
        PurgeStandbyNowCommand = new RelayCommand(_ => ExecuteManualStandbyPurgeUi());
        TrimIdleAppsAllowlistCommand = new AsyncRelayCommand(_ => ExecuteTrimIdleAppsAllowlistUiAsync(), _ => !IsBusy);
        AddAllowlistProcessCommand = new RelayCommand(_ => AddProcessToRamAllowlist());
        RemoveAllowlistProcessCommand = new RelayCommand(param => RemoveProcessFromRamAllowlist(param as string));

        // Comandos Jogos & Presets
        ScanInstalledGamesCommand = new AsyncRelayCommand(_ => ScanInstalledGamesUiAsync(), _ => !IsBusy);
        AddExternalGamePresetCommand = new RelayCommand(_ => AddExternalGamePresetDialog());
        ExportAllPresetsJsonCommand = new RelayCommand(_ => ExportPresetsToJsonDialog(singleItem: null));
        ExportSinglePresetJsonCommand = new RelayCommand(param => ExportPresetsToJsonDialog(param as GamePresetItemViewModel));
        ImportPresetsJsonCommand = new RelayCommand(_ => ImportPresetsFromJsonDialog());
        SelectPresetForTurboCommand = new RelayCommand(param => LoadPresetIntoTurboTab(param as GamePresetItemViewModel));
        LaunchPresetZero24hCommand = new AsyncRelayCommand(param => LaunchPresetWithWatchdogAsync(param as GamePresetItemViewModel), _ => !IsBusy);
        RemoveCustomPresetCommand = new RelayCommand(param => RemoveCustomGamePreset(param as GamePresetItemViewModel));

        // Comandos Teste de Hardware
        RunCpuBenchmarkCommand = new AsyncRelayCommand(_ => ExecuteCpuThermalBenchmarkAsync(), _ => !IsCpuBenchRunning);
        CancelCpuBenchmarkCommand = new RelayCommand(_ => _cpuBenchCts?.Cancel(), _ => IsCpuBenchRunning);
        RunTimerJitterBenchmarkCommand = new AsyncRelayCommand(_ => ExecuteTimerJitterBenchmarkAsync(), _ => !IsTimerBenchRunning);
        RunSsdBenchmarkCommand = new AsyncRelayCommand(_ => ExecuteSsdBenchmarkAsync(), _ => !IsSsdBenchRunning);

        // Comandos Rede & DNS (Sem Proxy)
        RunDnsBenchmarkCommand = new AsyncRelayCommand(_ => ExecuteDnsBenchmarkAsync(), _ => !IsDnsBenchRunning);
        ApplyDnsOneClickCommand = new AsyncRelayCommand(param => ExecuteApplyDnsOneClickAsync(param as string));
        Run30PingTestCommand = new AsyncRelayCommand(_ => Execute30PingStabilityTestAsync(), _ => !IsPingTestRunning);
        RunSpeedStabilityTestCommand = new AsyncRelayCommand(_ => ExecuteSpeedAndStabilityTestAsync(), _ => !IsSpeedTestRunning);
        FlushDnsCommand = new RelayCommand(_ => ExecuteFlushDns());

        CreateRestorePointManualCommand = new AsyncRelayCommand(_ => ManualRestorePointAsync());
        RestoreFactoryDefaultsCommand = new AsyncRelayCommand(param => PromptAndRestoreDefaultsAsync(param as Window));
        CheckForUpdatesManualCommand = new AsyncRelayCommand(_ => CheckForUpdatesUiAsync(silentStartup: false), _ => !IsCheckingForUpdates && !IsUpdateDownloading);
        DownloadAndApplyUpdateCommand = new AsyncRelayCommand(_ => DownloadAndApplyUpdateUiAsync(), _ => IsUpdateAvailable && !IsUpdateDownloading);
        OpenDisplaySettingsCommand = new RelayCommand(_ => OpenWindowsDisplaySettings());
        NavigateToSectionCommand = new RelayCommand(param =>
        {
            if (param is string section && !string.IsNullOrWhiteSpace(section))
            {
                CurrentSection = section;
            }
        });
    }

    #region Collections & Commands

    public ObservableCollection<DnsBenchmarkEntry> DnsBenchmarkItems { get; }
    public ObservableCollection<ServiceLiveStatus> TrackedServices { get; }
    public ObservableCollection<string> ManagedExecutables { get; }
    public ObservableCollection<string> RamAllowlistProcesses { get; }
    public ObservableCollection<SystemTweakCardViewModel> SystemTweakCards { get; }
    public ObservableCollection<GamePresetItemViewModel> GamePresets { get; }
    public ObservableCollection<HardwareVisualAlert> HardwareAlerts { get; }
    public ObservableCollection<string> AuditLogs { get; }

    public AsyncRelayCommand ApplyRecommendedCommand { get; }
    public AsyncRelayCommand RescanHardwareCommand { get; }
    public AsyncRelayCommand AnalyzeJunkCommand { get; }
    public AsyncRelayCommand CleanJunkNowCommand { get; }
    public RelayCommand BrowseTurboGameCommand { get; }
    public AsyncRelayCommand ApplyTurboPreviewCommand { get; }
    public RelayCommand RollbackTurboPreviewCommand { get; }
    public AsyncRelayCommand OptimizeAndPlayCommand { get; }
    public AsyncRelayCommand ApplyTweaksQuickProfileCommand { get; }
    public RelayCommand PurgeStandbyNowCommand { get; }
    public AsyncRelayCommand TrimIdleAppsAllowlistCommand { get; }
    public RelayCommand AddAllowlistProcessCommand { get; }
    public RelayCommand RemoveAllowlistProcessCommand { get; }
    public AsyncRelayCommand ScanInstalledGamesCommand { get; }
    public RelayCommand AddExternalGamePresetCommand { get; }
    public RelayCommand ExportAllPresetsJsonCommand { get; }
    public RelayCommand ExportSinglePresetJsonCommand { get; }
    public RelayCommand ImportPresetsJsonCommand { get; }
    public RelayCommand SelectPresetForTurboCommand { get; }
    public AsyncRelayCommand LaunchPresetZero24hCommand { get; }
    public RelayCommand RemoveCustomPresetCommand { get; }
    public AsyncRelayCommand RunCpuBenchmarkCommand { get; }
    public RelayCommand CancelCpuBenchmarkCommand { get; }
    public AsyncRelayCommand RunTimerJitterBenchmarkCommand { get; }
    public AsyncRelayCommand RunSsdBenchmarkCommand { get; }
    public AsyncRelayCommand RunDnsBenchmarkCommand { get; }
    public AsyncRelayCommand ApplyDnsOneClickCommand { get; }
    public AsyncRelayCommand Run30PingTestCommand { get; }
    public AsyncRelayCommand RunSpeedStabilityTestCommand { get; }
    public RelayCommand FlushDnsCommand { get; }
    public AsyncRelayCommand CreateRestorePointManualCommand { get; }
    public AsyncRelayCommand RestoreFactoryDefaultsCommand { get; }
    public AsyncRelayCommand CheckForUpdatesManualCommand { get; }
    public AsyncRelayCommand DownloadAndApplyUpdateCommand { get; }
    public RelayCommand OpenDisplaySettingsCommand { get; }
    public RelayCommand NavigateToSectionCommand { get; }

    #endregion

    #region Bindable Properties

    public bool IsWatchdogRunning => _safetyWatchdog.IsWatchdogRunning;

    public double CpuGaugePercentage
    {
        get => _cpuGaugePercentage;
        set => SetProperty(ref _cpuGaugePercentage, value);
    }

    public string CpuGaugeDisplay
    {
        get => _cpuGaugeDisplay;
        set => SetProperty(ref _cpuGaugeDisplay, value);
    }

    public string CpuGaugeSubtitle
    {
        get => _cpuGaugeSubtitle;
        set => SetProperty(ref _cpuGaugeSubtitle, value);
    }

    public double RamGaugePercentage
    {
        get => _ramGaugePercentage;
        set => SetProperty(ref _ramGaugePercentage, value);
    }

    public string RamGaugeDisplay
    {
        get => _ramGaugeDisplay;
        set => SetProperty(ref _ramGaugeDisplay, value);
    }

    public string RamGaugeSubtitle
    {
        get => _ramGaugeSubtitle;
        set => SetProperty(ref _ramGaugeSubtitle, value);
    }

    public string TempGaugeTitle
    {
        get => _tempGaugeTitle;
        set => SetProperty(ref _tempGaugeTitle, value);
    }

    public double TempGaugePercentage
    {
        get => _tempGaugePercentage;
        set => SetProperty(ref _tempGaugePercentage, value);
    }

    public string TempGaugeDisplay
    {
        get => _tempGaugeDisplay;
        set => SetProperty(ref _tempGaugeDisplay, value);
    }

    public string TempGaugeSubtitle
    {
        get => _tempGaugeSubtitle;
        set => SetProperty(ref _tempGaugeSubtitle, value);
    }

    public bool IsTemperatureHigh
    {
        get => _isTemperatureHigh;
        set => SetProperty(ref _isTemperatureHigh, value);
    }

    public string CalibratedTierName
    {
        get => _calibratedTierName;
        set => SetProperty(ref _calibratedTierName, value);
    }

    public string CalibratedTierDescription
    {
        get => _calibratedTierDescription;
        set => SetProperty(ref _calibratedTierDescription, value);
    }

    public bool MemorySaverEnabled
    {
        get => _memorySaverEnabled;
        set => SetProperty(ref _memorySaverEnabled, value);
    }

    public string MemorySaverBadgeText
    {
        get => _memorySaverBadgeText;
        set => SetProperty(ref _memorySaverBadgeText, value);
    }

    public bool GpuTurboEnabled
    {
        get => _gpuTurboEnabled;
        set
        {
            bool coerced = _isIntegratedGpuOnly ? false : value;
            if (SetProperty(ref _gpuTurboEnabled, coerced))
            {
                if (!coerced)
                {
                    _bentoGpuModeIndex = 0;
                }
                else if (_bentoGpuModeIndex == 0)
                {
                    _bentoGpuModeIndex = _turboApplyGpuFanMin75 ? 2 : 1;
                }

                NotifyBentoGpuRadios();
                NotifyModulesSummary();
                if (!_suppressToggleCallbacks)
                {
                    _ = ToggleGpuTurboAsync(coerced);
                }
            }
        }
    }

    public bool IsGpuTurboAllowed
    {
        get => _isGpuTurboAllowed;
        set => SetProperty(ref _isGpuTurboAllowed, value);
    }

    public string GpuTurboStatusText
    {
        get => _gpuTurboStatusText;
        set => SetProperty(ref _gpuTurboStatusText, value);
    }

    public bool HasHardwareAlerts
    {
        get => _hasHardwareAlerts;
        set => SetProperty(ref _hasHardwareAlerts, value);
    }

    public string CpuVendorBadge
    {
        get => _cpuVendorBadge;
        set => SetProperty(ref _cpuVendorBadge, value);
    }

    public string GpuVendorBadge
    {
        get => _gpuVendorBadge;
        set => SetProperty(ref _gpuVendorBadge, value);
    }

    public string RamHardwareSpecText
    {
        get => _ramHardwareSpecText;
        set => SetProperty(ref _ramHardwareSpecText, value);
    }

    public string DisplaySpecText
    {
        get => _displaySpecText;
        set => SetProperty(ref _displaySpecText, value);
    }

    public string StorageSpecText
    {
        get => _storageSpecText;
        set => SetProperty(ref _storageSpecText, value);
    }

    public string CurrentSection
    {
        get => _currentSection;
        set => SetProperty(ref _currentSection, value);
    }

    public string StatusBannerText
    {
        get => _statusBannerText;
        set => SetProperty(ref _statusBannerText, value);
    }

    public bool IsStatusOk
    {
        get => _isStatusOk;
        set => SetProperty(ref _isStatusOk, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public string OsCaption
    {
        get => _osCaption;
        set => SetProperty(ref _osCaption, value);
    }

    public string CpuName
    {
        get => _cpuName;
        set => SetProperty(ref _cpuName, value);
    }

    public string CpuSpecs
    {
        get => _cpuSpecs;
        set => SetProperty(ref _cpuSpecs, value);
    }

    public uint CpuLoadPercent
    {
        get => _cpuLoadPercent;
        set => SetProperty(ref _cpuLoadPercent, value);
    }

    public string GpuName
    {
        get => _gpuName;
        set => SetProperty(ref _gpuName, value);
    }

    public string GpuVramText
    {
        get => _gpuVramText;
        set => SetProperty(ref _gpuVramText, value);
    }

    public uint RamLoadPercent
    {
        get => _ramLoadPercent;
        set => SetProperty(ref _ramLoadPercent, value);
    }

    public string RamUsageText
    {
        get => _ramUsageText;
        set => SetProperty(ref _ramUsageText, value);
    }

    public string ActivePowerPlan
    {
        get => _activePowerPlan;
        set => SetProperty(ref _activePowerPlan, value);
    }

    public string TimerResolutionText
    {
        get => _timerResolutionText;
        set => SetProperty(ref _timerResolutionText, value);
    }

    public string ActiveDnsSummary
    {
        get => _activeDnsSummary;
        set => SetProperty(ref _activeDnsSummary, value);
    }

    public bool IsAdmin
    {
        get => _isAdmin;
        set => SetProperty(ref _isAdmin, value);
    }

    public bool IsAntiCheatCompliant
    {
        get => _isAntiCheatCompliant;
        set => SetProperty(ref _isAntiCheatCompliant, value);
    }

    public string ComplianceBadgeText
    {
        get => _complianceBadgeText;
        set => SetProperty(ref _complianceBadgeText, value);
    }

    public string LocalDataDirectoryDisplay => @"%LOCALAPPDATA%\GMZOpt\";

    public string BackupCreatedAtText
    {
        get => _backupCreatedAtText;
        set => SetProperty(ref _backupCreatedAtText, value);
    }

    public string OriginalPowerBackupText
    {
        get => _originalPowerBackupText;
        set => SetProperty(ref _originalPowerBackupText, value);
    }

    public string RestorePointStatusText
    {
        get => _restorePointStatusText;
        set => SetProperty(ref _restorePointStatusText, value);
    }

    public string BackupHashShort
    {
        get => _backupHashShort;
        set => SetProperty(ref _backupHashShort, value);
    }

    public int ActiveModulesCount =>
        (PowerOptimized ? 1 : 0) +
        (ServicesOptimized ? 1 : 0) +
        (NetworkDnsOptimized ? 1 : 0) +
        (GraphicsIfeoOptimized ? 1 : 0) +
        (GpuTurboEnabled ? 1 : 0);

    public string ActiveModulesSummary => $"{ActiveModulesCount} de 5 módulos ativos";

    // Propriedades Visuais Bento-Grid V3
    public int OptimizationScore
    {
        get
        {
            int score = 45 + (ActiveModulesCount * 9);
            if (IsLowLatencyTimerActive) score += 5;
            if (_turboMode.IsTurboActive || _competitiveBoost.IsSessionActive) score += 5;
            return Math.Clamp(score, 40, 100);
        }
    }

    public string OptimizationScoreDisplay => $"{OptimizationScore}";

    public string OptimizationStateText
    {
        get
        {
            if (_turboMode.IsTurboActive || _competitiveBoost.IsSessionActive || (ActiveModulesCount >= 5 && IsCpuLevel2Selected))
            {
                return "Turbo";
            }

            if (ActiveModulesCount >= 2 || IsLowLatencyTimerActive)
            {
                return "Tuned";
            }

            return "Stock";
        }
    }

    public string BentoBreakersCounterText => $"{ActiveModulesCount} / 5 ATIVOS";

    public string NetworkBentoBadgeText => NetworkDnsOptimized ? "BAIXA LATÊNCIA" : "PADRÃO DHCP";

    public string CpuChipBrandLabel
    {
        get => _cpuChipBrandLabel;
        set => SetProperty(ref _cpuChipBrandLabel, value);
    }

    public bool IsCpuBoostMaxLedActive => _selectedCpuBoostLevelIndex == 2;

    public bool IsLowLatencyTimerActive
    {
        get => _isLowLatencyTimerActive;
        set
        {
            if (SetProperty(ref _isLowLatencyTimerActive, value))
            {
                OnPropertyChanged(nameof(TimerStabilityBadgeText));
                OnPropertyChanged(nameof(OptimizationScore));
                OnPropertyChanged(nameof(OptimizationScoreDisplay));
                OnPropertyChanged(nameof(OptimizationStateText));
            }
        }
    }

    public string TimerStabilityBadgeText => IsLowLatencyTimerActive ? "0.5ms LOCKED" : "PADRÃO WIN";

    public string RamDdrGenerationLabel
    {
        get => _ramDdrGenerationLabel;
        set => SetProperty(ref _ramDdrGenerationLabel, value);
    }

    public string RamFrequencyDisplay
    {
        get => _ramFrequencyDisplay;
        set => SetProperty(ref _ramFrequencyDisplay, value);
    }

    public string RamStatusBadgeText
    {
        get => _ramStatusBadgeText;
        set => SetProperty(ref _ramStatusBadgeText, value);
    }

    public bool IsBentoGpuOff
    {
        get => _bentoGpuModeIndex == 0;
        set
        {
            if (value && _bentoGpuModeIndex != 0)
            {
                _ = SetBentoGpuModeAsync(0);
            }
        }
    }

    public bool IsBentoGpuLight
    {
        get => !_isIntegratedGpuOnly && _bentoGpuModeIndex == 1;
        set
        {
            if (value && !_isIntegratedGpuOnly && _bentoGpuModeIndex != 1)
            {
                _ = SetBentoGpuModeAsync(1);
            }
        }
    }

    public bool IsBentoGpuMax
    {
        get => !_isIntegratedGpuOnly && _bentoGpuModeIndex == 2;
        set
        {
            if (value && !_isIntegratedGpuOnly && _bentoGpuModeIndex != 2)
            {
                _ = SetBentoGpuModeAsync(2);
            }
        }
    }

    public string GpuBentoModeBadgeText =>
        !IsGpuTurboAllowed
            ? "IGPU BLOQ."
            : (_bentoGpuModeIndex == 2 ? "MÁXIMO" : (_bentoGpuModeIndex == 1 ? "LEVE" : "OFF"));

    public bool PowerOptimized
    {
        get => _powerOptimized;
        set
        {
            if (SetProperty(ref _powerOptimized, value))
            {
                NotifyModulesSummary();
                if (!_suppressToggleCallbacks)
                {
                    _ = TogglePowerAsync(value);
                }
            }
        }
    }

    public bool ServicesOptimized
    {
        get => _servicesOptimized;
        set
        {
            if (SetProperty(ref _servicesOptimized, value))
            {
                NotifyModulesSummary();
                if (!_suppressToggleCallbacks)
                {
                    _ = ToggleServicesAsync(value);
                }
            }
        }
    }

    public bool NetworkDnsOptimized
    {
        get => _networkDnsOptimized;
        set
        {
            if (SetProperty(ref _networkDnsOptimized, value))
            {
                NotifyModulesSummary();
                if (!_suppressToggleCallbacks)
                {
                    _ = ToggleNetworkAsync(value);
                }
            }
        }
    }

    public string SelectedDnsPreset
    {
        get => _selectedDnsPreset;
        set
        {
            if (SetProperty(ref _selectedDnsPreset, value))
            {
                _preferences.SelectedDnsPreset = value;
                _backupManager.SavePreferences(_preferences);
                if (!_suppressToggleCallbacks && NetworkDnsOptimized)
                {
                    _ = ToggleNetworkAsync(true);
                }
            }
        }
    }

    public bool GraphicsIfeoOptimized
    {
        get => _graphicsIfeoOptimized;
        set
        {
            if (SetProperty(ref _graphicsIfeoOptimized, value))
            {
                NotifyModulesSummary();
                if (!_suppressToggleCallbacks)
                {
                    _ = ToggleGraphicsIfeoAsync(value);
                }
            }
        }
    }

    // Configurações do Aplicativo (V2: System Tray e Inicialização com o Windows)
    public bool KeepInBackgroundTray
    {
        get => _keepInBackgroundTray;
        set
        {
            if (SetProperty(ref _keepInBackgroundTray, value) && !_suppressToggleCallbacks)
            {
                _preferences.KeepInBackgroundTray = value;
                _backupManager.SavePreferences(_preferences);
                TrayVisibilityChanged?.Invoke(value);
                SetBanner(
                    value
                        ? "Modo Segundo Plano ativado: clicar em fechar (✕) enviará o GMZ Opt para a bandeja do sistema."
                        : "Modo Segundo Plano desativado: clicar em fechar encerrará o aplicativo.",
                    ok: true);
            }
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (SetProperty(ref _startWithWindows, value) && !_suppressToggleCallbacks)
            {
                OptimizationResult res = StartupTaskManager.SetStartupTaskEnabled(value);
                if (!res.Success)
                {
                    _suppressToggleCallbacks = true;
                    SetProperty(ref _startWithWindows, !value);
                    _suppressToggleCallbacks = false;
                }
                else
                {
                    _preferences.StartWithWindows = value;
                    _backupManager.SavePreferences(_preferences);
                }

                SetBanner(res.Message, res.Success);
            }
        }
    }

    // Grelha de Ajustes de Sistema (V2)
    public string SelectedTweaksQuickProfile
    {
        get => _selectedTweaksQuickProfile;
        set
        {
            if (SetProperty(ref _selectedTweaksQuickProfile, value))
            {
                OnPropertyChanged(nameof(TweaksQuickProfileDisplay));
            }
        }
    }

    public string TweaksQuickProfileDisplay => $"Perfil de Ajustes Ativo: {SelectedTweaksQuickProfile}";

    // Automação de RAM e Lista de Permissões (V2)
    public bool AutoPurgeOnGameStart
    {
        get => _autoPurgeOnGameStart;
        set
        {
            if (SetProperty(ref _autoPurgeOnGameStart, value) && !_suppressToggleCallbacks)
            {
                _preferences.AutoPurgeOnGameStart = value;
                _backupManager.SavePreferences(_preferences);
                SetBanner(
                    value
                        ? "Automação RAM: Purge da Standby List ativado ao detectar início de jogos."
                        : "Automação RAM no início de jogos desativada.",
                    ok: true);
            }
        }
    }

    public bool AutoPurgeOnRamThreshold
    {
        get => _autoPurgeOnRamThreshold;
        set
        {
            if (SetProperty(ref _autoPurgeOnRamThreshold, value) && !_suppressToggleCallbacks)
            {
                _preferences.AutoPurgeOnRamThreshold = value;
                _backupManager.SavePreferences(_preferences);
                SetBanner(
                    value
                        ? $"Automação RAM: Purge da Standby List ativado acima de {RamPurgeThresholdPercent}% de uso."
                        : "Automação RAM por percentual de uso desativada.",
                    ok: true);
            }
        }
    }

    public int RamPurgeThresholdPercent
    {
        get => _ramPurgeThresholdPercent;
        set
        {
            int clamped = Math.Clamp(value, 65, 95);
            if (SetProperty(ref _ramPurgeThresholdPercent, clamped) && !_suppressToggleCallbacks)
            {
                _preferences.RamPurgeThresholdPercent = clamped;
                _backupManager.SavePreferences(_preferences);
            }
        }
    }

    public string NewAllowlistExeInput
    {
        get => _newAllowlistExeInput;
        set => SetProperty(ref _newAllowlistExeInput, value);
    }

    public string MemoryAutomationStatusText
    {
        get => _memoryAutomationStatusText;
        set => SetProperty(ref _memoryAutomationStatusText, value);
    }

    // Propriedades da Aba Limpeza Clean
    public bool CleanSystemTempSelected
    {
        get => _cleanSystemTempSelected;
        set
        {
            if (SetProperty(ref _cleanSystemTempSelected, value))
            {
                OnCleanerSelectionChanged();
            }
        }
    }

    public bool CleanGpuShadersSelected
    {
        get => _cleanGpuShadersSelected;
        set
        {
            if (SetProperty(ref _cleanGpuShadersSelected, value))
            {
                OnCleanerSelectionChanged();
            }
        }
    }

    public bool CleanLogsRecycleSelected
    {
        get => _cleanLogsRecycleSelected;
        set
        {
            if (SetProperty(ref _cleanLogsRecycleSelected, value))
            {
                OnCleanerSelectionChanged();
            }
        }
    }

    public bool CleanBrowsersLaunchersSelected
    {
        get => _cleanBrowsersLaunchersSelected;
        set
        {
            if (SetProperty(ref _cleanBrowsersLaunchersSelected, value))
            {
                OnCleanerSelectionChanged();
            }
        }
    }

    public string CleanSystemTempSizeText
    {
        get => _cleanSystemTempSizeText;
        set => SetProperty(ref _cleanSystemTempSizeText, value);
    }

    public string CleanGpuShadersSizeText
    {
        get => _cleanGpuShadersSizeText;
        set => SetProperty(ref _cleanGpuShadersSizeText, value);
    }

    public string CleanLogsRecycleSizeText
    {
        get => _cleanLogsRecycleSizeText;
        set => SetProperty(ref _cleanLogsRecycleSizeText, value);
    }

    public string CleanBrowsersLaunchersSizeText
    {
        get => _cleanBrowsersLaunchersSizeText;
        set => SetProperty(ref _cleanBrowsersLaunchersSizeText, value);
    }

    public string CleanerTotalSizeBadge
    {
        get => _cleanerTotalSizeBadge;
        set => SetProperty(ref _cleanerTotalSizeBadge, value);
    }

    public string CleanerStepStatusText
    {
        get => _cleanerStepStatusText;
        set => SetProperty(ref _cleanerStepStatusText, value);
    }

    public bool IsCleanerBusy
    {
        get => _isCleanerBusy;
        set
        {
            if (SetProperty(ref _isCleanerBusy, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanCleanNow
    {
        get => _canCleanNow;
        set
        {
            if (SetProperty(ref _canCleanNow, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    // Propriedades da Aba Modo Turbo
    public string DynamicCpuBoostLabel
    {
        get => _dynamicCpuBoostLabel;
        set => SetProperty(ref _dynamicCpuBoostLabel, value);
    }

    public string OfficialGpuSdkStatusText
    {
        get => _officialGpuSdkStatusText;
        set => SetProperty(ref _officialGpuSdkStatusText, value);
    }

    public string TurboLiveThermalSummary
    {
        get => _turboLiveThermalSummary;
        set => SetProperty(ref _turboLiveThermalSummary, value);
    }

    public bool IsCpuLevel0Selected
    {
        get => _selectedCpuBoostLevelIndex == 0;
        set
        {
            if (value && _selectedCpuBoostLevelIndex != 0)
            {
                _selectedCpuBoostLevelIndex = 0;
                NotifyCpuBoostLevelRadios();
                if (!_suppressToggleCallbacks)
                {
                    _ = ApplyBentoCpuBoostQuickAsync();
                }
            }
        }
    }

    public bool IsCpuLevel1Selected
    {
        get => _selectedCpuBoostLevelIndex == 1;
        set
        {
            if (value && _selectedCpuBoostLevelIndex != 1)
            {
                _selectedCpuBoostLevelIndex = 1;
                NotifyCpuBoostLevelRadios();
                if (!_suppressToggleCallbacks)
                {
                    _ = ApplyBentoCpuBoostQuickAsync();
                }
            }
        }
    }

    public bool IsCpuLevel2Selected
    {
        get => _selectedCpuBoostLevelIndex == 2;
        set
        {
            if (value && _selectedCpuBoostLevelIndex != 2)
            {
                _selectedCpuBoostLevelIndex = 2;
                NotifyCpuBoostLevelRadios();
                if (!_suppressToggleCallbacks)
                {
                    _ = ApplyBentoCpuBoostQuickAsync();
                }
            }
        }
    }

    public bool TurboLockTimer05Ms
    {
        get => _turboLockTimer05Ms;
        set => SetProperty(ref _turboLockTimer05Ms, value);
    }

    public bool TurboPauseDynamicServices
    {
        get => _turboPauseDynamicServices;
        set => SetProperty(ref _turboPauseDynamicServices, value);
    }

    public bool TurboApplySafeIfeo
    {
        get => _turboApplySafeIfeo;
        set => SetProperty(ref _turboApplySafeIfeo, value);
    }

    public bool TurboUnlockGpuPowerLimit
    {
        get => _turboUnlockGpuPowerLimit;
        set => SetProperty(ref _turboUnlockGpuPowerLimit, _isIntegratedGpuOnly ? false : value);
    }

    public bool TurboApplyGpuFanMin75
    {
        get => _turboApplyGpuFanMin75;
        set => SetProperty(ref _turboApplyGpuFanMin75, _isIntegratedGpuOnly ? false : value);
    }

    public string SelectedTurboGameExe
    {
        get => _selectedTurboGameExe;
        set => SetProperty(ref _selectedTurboGameExe, value);
    }

    public string OptionalGameLaunchPath
    {
        get => _optionalGameLaunchPath;
        set => SetProperty(ref _optionalGameLaunchPath, value);
    }

    public string TurboSessionStatusText
    {
        get => _turboSessionStatusText;
        set => SetProperty(ref _turboSessionStatusText, value);
    }

    public string PresetsHeaderSummaryText
    {
        get => _presetsHeaderSummaryText;
        set => SetProperty(ref _presetsHeaderSummaryText, value);
    }

    // Propriedades da Aba Teste de Hardware
    public bool IsCpuBenchRunning
    {
        get => _isCpuBenchRunning;
        set
        {
            if (SetProperty(ref _isCpuBenchRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double CpuBenchProgressPercent
    {
        get => _cpuBenchProgressPercent;
        set => SetProperty(ref _cpuBenchProgressPercent, value);
    }

    public string CpuBenchStatusText
    {
        get => _cpuBenchStatusText;
        set => SetProperty(ref _cpuBenchStatusText, value);
    }

    public bool IsTimerBenchRunning
    {
        get => _isTimerBenchRunning;
        set
        {
            if (SetProperty(ref _isTimerBenchRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string TimerBenchBeforeText
    {
        get => _timerBenchBeforeText;
        set => SetProperty(ref _timerBenchBeforeText, value);
    }

    public string TimerBenchAfterText
    {
        get => _timerBenchAfterText;
        set => SetProperty(ref _timerBenchAfterText, value);
    }

    public string TimerBenchSummaryText
    {
        get => _timerBenchSummaryText;
        set => SetProperty(ref _timerBenchSummaryText, value);
    }

    public bool IsSsdBenchRunning
    {
        get => _isSsdBenchRunning;
        set
        {
            if (SetProperty(ref _isSsdBenchRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double SsdBenchProgressPercent
    {
        get => _ssdBenchProgressPercent;
        set => SetProperty(ref _ssdBenchProgressPercent, value);
    }

    public string SsdReadSpeedText
    {
        get => _ssdReadSpeedText;
        set => SetProperty(ref _ssdReadSpeedText, value);
    }

    public string SsdWriteSpeedText
    {
        get => _ssdWriteSpeedText;
        set => SetProperty(ref _ssdWriteSpeedText, value);
    }

    public string SsdBenchSummaryText
    {
        get => _ssdBenchSummaryText;
        set => SetProperty(ref _ssdBenchSummaryText, value);
    }

    // Propriedades da Aba Rede & DNS (Sem Proxy)
    public bool IsDnsBenchRunning
    {
        get => _isDnsBenchRunning;
        set
        {
            if (SetProperty(ref _isDnsBenchRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string PingTargetHostInput
    {
        get => _pingTargetHostInput;
        set => SetProperty(ref _pingTargetHostInput, value);
    }

    public bool IsPingTestRunning
    {
        get => _isPingTestRunning;
        set
        {
            if (SetProperty(ref _isPingTestRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double PingTestProgressPercent
    {
        get => _pingTestProgressPercent;
        set => SetProperty(ref _pingTestProgressPercent, value);
    }

    public string PingAverageDisplay
    {
        get => _pingAverageDisplay;
        set => SetProperty(ref _pingAverageDisplay, value);
    }

    public string PingJitterDisplay
    {
        get => _pingJitterDisplay;
        set => SetProperty(ref _pingJitterDisplay, value);
    }

    public string PingLossDisplay
    {
        get => _pingLossDisplay;
        set => SetProperty(ref _pingLossDisplay, value);
    }

    public string PingStatusSummaryText
    {
        get => _pingStatusSummaryText;
        set => SetProperty(ref _pingStatusSummaryText, value);
    }

    public bool IsSpeedTestRunning
    {
        get => _isSpeedTestRunning;
        set
        {
            if (SetProperty(ref _isSpeedTestRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double SpeedTestProgressPercent
    {
        get => _speedTestProgressPercent;
        set => SetProperty(ref _speedTestProgressPercent, value);
    }

    public string SpeedDownloadDisplay
    {
        get => _speedDownloadDisplay;
        set => SetProperty(ref _speedDownloadDisplay, value);
    }

    public string SpeedHandshakeDisplay
    {
        get => _speedHandshakeDisplay;
        set => SetProperty(ref _speedHandshakeDisplay, value);
    }

    public string SpeedStabilityDisplay
    {
        get => _speedStabilityDisplay;
        set => SetProperty(ref _speedStabilityDisplay, value);
    }

    public string SpeedTestSummaryText
    {
        get => _speedTestSummaryText;
        set => SetProperty(ref _speedTestSummaryText, value);
    }

    // Propriedades de Atualização Opcional (Exclusivas da aba Configurações do Aplicativo)
    public string InstalledVersionDisplay => UpdateService.GetCurrentAppVersionDisplay();

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        set
        {
            if (SetProperty(ref _isCheckingForUpdates, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsUpdateAvailable
    {
        get => _isUpdateAvailable;
        set
        {
            if (SetProperty(ref _isUpdateAvailable, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsUpdateDownloading
    {
        get => _isUpdateDownloading;
        set
        {
            if (SetProperty(ref _isUpdateDownloading, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double UpdateDownloadProgressPercent
    {
        get => _updateDownloadProgressPercent;
        set
        {
            if (SetProperty(ref _updateDownloadProgressPercent, value))
            {
                OnPropertyChanged(nameof(UpdateDownloadProgressLabel));
            }
        }
    }

    public string UpdateDownloadProgressLabel => $"Baixando para %TEMP%\\GMZOpt_Update... {UpdateDownloadProgressPercent:0}%";

    public string UpdateStatusText
    {
        get => _updateStatusText;
        set => SetProperty(ref _updateStatusText, value);
    }

    public string UpdateActionButtonText
    {
        get => _updateActionButtonText;
        set => SetProperty(ref _updateActionButtonText, value);
    }

    public string UpdateReleaseNotesText
    {
        get => _updateReleaseNotesText;
        set
        {
            if (SetProperty(ref _updateReleaseNotesText, value))
            {
                OnPropertyChanged(nameof(HasUpdateReleaseNotes));
            }
        }
    }

    public bool HasUpdateReleaseNotes => !string.IsNullOrWhiteSpace(_updateReleaseNotesText);

    #endregion

    public UserPreferences PeekPreferencesBeforeShow()
    {
        _preferences = _backupManager.LoadPreferences();
        return _preferences;
    }

    public async Task InitializeAsync(Window ownerWindow, bool silentTrayStart = false)
    {
        LoadExistingAuditLogs();

        // 1. Auditoria Anti-Cheat e LGPD na inicialização
        ComplianceAuditResult audit = SecurityCompliance.RunStartupComplianceAudit();
        IsAdmin = audit.IsAdmin;
        IsAntiCheatCompliant = audit.IsCompliant;
        ComplianceBadgeText = audit.IsCompliant
            ? (audit.IsAdmin ? "User-Mode Admin • Anti-Cheat Safe" : "Modo Limitado (Sem Admin) • Anti-Cheat Safe")
            : "Alerta de Integridade Detectado";

        if (!audit.IsCompliant)
        {
            foreach (string violation in audit.Violations)
            {
                LocalLogger.Warn(violation);
            }
        }
        else
        {
            LocalLogger.Info("Auditoria de segurança aprovada: 0 drivers .sys, 0 telemetria de rede.");
        }

        // 2. Garantir factory_backup.json na primeira execução + Ponto de Restauração assíncrono
        (FactoryBackupState backup, bool createdNow) = await _backupManager.EnsureFirstRunBackupAsync();
        _factoryBackup = backup;
        UpdateBackupDisplay(backup);

        // 3. Carregar preferências locais, Grelha de Ajustes e Presets (presets.json)
        _preferences = _backupManager.LoadPreferences();
        BuildSystemTweaksCardsFromPreferences();
        InitializeGamePresetsCollection();

        // 4. Escaneamento Assíncrono de Hardware + Auto-Calibração (HardwareScanner & AutoProfileEngine)
        await RunFullHardwareScanAndCalibrateAsync(forceRescan: true);
        SyncUiFromPreferences();

        _ = ScanInstalledGamesUiAsync(silentBanner: true);

        // 5. Primeiro Acesso -> Exibir modal OnboardingView.xaml (exceto quando iniciado silenciosamente via --minimized)
        if (!silentTrayStart && (createdNow || _preferences.IsFirstAccess))
        {
            var onboarding = new OnboardingView
            {
                Owner = ownerWindow.IsLoaded && ownerWindow.IsVisible ? ownerWindow : null
            };

            bool? accepted = onboarding.ShowDialog();
            if (accepted == true)
            {
                _preferences.OnboardingCompleted = true;
                _preferences.ConsentTimestampUtc = DateTimeOffset.UtcNow;
                _backupManager.SavePreferences(_preferences);

                if (onboarding.ApplyRecommendedSelected)
                {
                    await ApplyCalibratedProfileAsync();
                }
                else
                {
                    SetBanner($"Modo Personalizado ativo • Perfil sugerido: {CalibratedTierName}.", ok: true);
                }
            }
        }

        await RefreshHardwareSnapshotAsync();

        bool startPaused = silentTrayStart || !ownerWindow.IsVisible || ownerWindow.WindowState == WindowState.Minimized;
        _hardwareMonitor.StartPeriodicMonitoring(OnPeriodicSnapshotPublishedFromMonitor, startPaused);

        // Verificação silenciosa em background (timeout de 5s, sem popups nem banners na barra superior)
        _ = CheckForUpdatesUiAsync(silentStartup: true);
    }

    private async Task CheckForUpdatesUiAsync(bool silentStartup)
    {
        if (IsCheckingForUpdates || IsUpdateDownloading)
        {
            return;
        }

        IsCheckingForUpdates = true;
        if (!silentStartup)
        {
            UpdateStatusText = "Consultando GitHub Releases (Guilmss/GMZ-Opt)...";
        }

        try
        {
            UpdateCheckResult result = await _updateService.CheckForUpdateAsync();

            if (result.IsUpdateAvailable && result.ReleaseInfo is not null)
            {
                _availableUpdateInfo = result.ReleaseInfo;
                IsUpdateAvailable = true;
                UpdateActionButtonText = $"Atualização {result.ReleaseInfo.VersionTag} disponível — Atualizar";
                UpdateReleaseNotesText = result.ReleaseInfo.ReleaseNotesSummary;
                UpdateStatusText = $"Versão atual: {result.CurrentVersionDisplay} • Nova versão {result.ReleaseInfo.VersionTag} disponível para download opcional.";
            }
            else
            {
                _availableUpdateInfo = null;
                IsUpdateAvailable = false;
                UpdateReleaseNotesText = string.Empty;

                if (result.CheckSucceeded)
                {
                    UpdateStatusText = result.StatusMessage;
                }
                else if (!silentStartup)
                {
                    UpdateStatusText = result.StatusMessage;
                }
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    private async Task DownloadAndApplyUpdateUiAsync()
    {
        if (_availableUpdateInfo is null || IsUpdateDownloading)
        {
            return;
        }

        IsUpdateDownloading = true;
        UpdateDownloadProgressPercent = 0;
        UpdateStatusText = $"Baixando {_availableUpdateInfo.VersionTag} para %TEMP%\\GMZOpt_Update...";

        try
        {
            var progress = new Progress<double>(pct => UpdateDownloadProgressPercent = pct);
            UpdateApplyResult applyRes = await _updateService.DownloadAndStageUpdateAsync(_availableUpdateInfo, progress);
            UpdateStatusText = applyRes.Message;

            if (applyRes.Success && applyRes.ShutdownRequired)
            {
                // Preserva factory_backup.json e preferences.json em %LOCALAPPDATA%\GMZOpt\; encerra apenas a instância atual
                RollbackActiveSessionBeforeExit();
                UpdateShutdownRequested?.Invoke();
            }
        }
        finally
        {
            IsUpdateDownloading = false;
        }
    }

    public void SetMonitoringPaused(bool paused)
    {
        _hardwareMonitor.SetPaused(paused);
    }

    private void OnPeriodicSnapshotPublishedFromMonitor(SystemStatusSnapshot snapshot)
    {
        ApplySnapshotToUi(snapshot, reloadBackupDiskState: false);

        // Avalia Rotina Automática de RAM a cada ~3 ciclos (3.6s) para economia máxima de CPU
        if (++_automationEvalTickCounter % 3 == 0)
        {
            MemoryAutomationTickResult autoTick = _memoryAutomationService.EvaluateAutomationTick(
                AutoPurgeOnGameStart,
                AutoPurgeOnRamThreshold,
                RamPurgeThresholdPercent,
                _preferences.TargetGameExecutables);

            if (autoTick.Triggered)
            {
                MemoryAutomationStatusText = autoTick.EventMessage;
                TrayNotificationRequested?.Invoke("GMZ Opt — Automação de RAM", autoTick.EventMessage);
            }
        }
    }

    #region Ações Rápidas do System Tray

    public async void ToggleTurboFromSystemTray()
    {
        if (_turboMode.IsTurboActive || _competitiveBoost.IsSessionActive)
        {
            RollbackTurboInWindowPreview();
            TrayNotificationRequested?.Invoke("GMZ Opt", "Modo Turbo desativado e revertido.");
        }
        else
        {
            await ApplyTurboInWindowPreviewAsync();
            TrayNotificationRequested?.Invoke("GMZ Opt", "Modo Turbo ativado em segundo plano!");
        }
    }

    public void PurgeStandbyFromSystemTray()
    {
        OptimizationResult res = _memoryAutomationService.ExecuteManualStandbyPurge();
        MemoryAutomationStatusText = _memoryAutomationService.LastAutomationEventText;
        SetBanner(res.Message, res.Success);
        TrayNotificationRequested?.Invoke("GMZ Opt — Memória", res.Message);
    }

    public void RollbackActiveSessionBeforeExit()
    {
        if (_turboMode.IsTurboActive)
        {
            _turboMode.RollbackAll(_detectedGpuVendorId, _isIntegratedGpuOnly);
        }

        if (_competitiveBoost.IsSessionActive)
        {
            _competitiveBoost.RollbackSession();
        }
    }

    #endregion

    private async Task RunFullHardwareScanAndCalibrateAsync(bool forceRescan)
    {
        HardwareScanReport scan = await _hardwareScanner.ScanAsync(forceRefresh: forceRescan);
        _lastScanReport = scan;
        _hardwareMonitor.PrimeStaticHardwareContext(scan, _turboMode);

        AutoCalibrationResult calibration = _autoProfileEngine.Calibrate(scan);
        _lastCalibration = calibration;

        // CPU
        CpuVendorBadge = $"{scan.Cpu.Vendor} • WMI";
        CpuChipBrandLabel = string.Equals(scan.Cpu.Vendor, "AMD", StringComparison.OrdinalIgnoreCase)
            ? "RYZEN"
            : (string.Equals(scan.Cpu.Vendor, "Intel", StringComparison.OrdinalIgnoreCase) ? "INTEL" : "CPU x64");
        CpuName = scan.Cpu.ModelName;
        CpuSpecs = $"{scan.Cpu.Vendor} • {scan.Cpu.PhysicalCores} Núcleos / {scan.Cpu.LogicalThreads} Threads";
        CpuGaugeSubtitle = $"{scan.Cpu.Vendor} • {scan.Cpu.PhysicalCores}C / {scan.Cpu.LogicalThreads}T";
        DynamicCpuBoostLabel = TurboMode.GetDynamicCpuBoostLabel(scan.Cpu.Vendor);

        // GPU (DXGI IDXGIFactory1 + NVAPI / ADLX probe)
        _detectedGpuVendorId = scan.Gpu.VendorId;
        _isIntegratedGpuOnly = scan.Gpu.IsIntegratedOnly;
        OfficialGpuSdkStatusText = _turboMode.DetectOfficialGpuSdkStatus(_detectedGpuVendorId, _isIntegratedGpuOnly);
        if (_isIntegratedGpuOnly)
        {
            TurboUnlockGpuPowerLimit = false;
            TurboApplyGpuFanMin75 = false;
            _bentoGpuModeIndex = 0;
        }
        GpuVendorBadge = $"{scan.Gpu.VendorName} ({scan.Gpu.VendorIdHex})";
        GpuName = scan.Gpu.Name;
        GpuVramText = scan.Gpu.IsIntegratedOnly
            ? $"GPU Integrada • {scan.Gpu.DedicatedVramGb:0.0} GB Dedicada / {scan.Gpu.SharedVramGb:0.0} GB Compartilhada"
            : $"{scan.Gpu.VendorName} Dedicada • {scan.Gpu.DedicatedVramGb:0.0} GB VRAM (DXGI {scan.Gpu.VendorIdHex})";

        // RAM (Win32_PhysicalMemory)
        _detectedTotalRamGb = scan.Ram.TotalCapacityGb;
        string clockLabel = scan.Ram.ConfiguredClockMhz > 0 ? $"{scan.Ram.ConfiguredClockMhz} MHz" : "Clock Padrão";
        RamFrequencyDisplay = scan.Ram.ConfiguredClockMhz > 0 ? $"{scan.Ram.ConfiguredClockMhz} MHz" : "JEDEC Auto";
        RamDdrGenerationLabel = scan.Ram.ConfiguredClockMhz >= 4400
            ? "DDR5"
            : (scan.Ram.ConfiguredClockMhz >= 1600 ? "DDR4" : "DDR");
        RamStatusBadgeText = scan.Ram.ConfiguredClockMhz is > 0 and <= 2400 ? "JEDEC BAIXO" : "ESTÁVEL";
        RamHardwareSpecText = $"{scan.Ram.TotalCapacityGb:0.#} GB • {scan.Ram.StickCount} pente(s) @ {clockLabel}";
        RamGaugeSubtitle = $"{scan.Ram.TotalCapacityGb:0.#} GB ({scan.Ram.StickCount}x) • {clockLabel}";

        foreach (GamePresetItemViewModel card in GamePresets)
        {
            card.UpdateHardwareContext(_detectedTotalRamGb, calibration.IsGpuTurboAllowed);
        }

        // Monitor & Disco
        DisplaySpecText = scan.Display.FormattedSummary;
        StorageSpecText = scan.Storage.CapacityGb > 0
            ? $"{scan.Storage.DiskType} • {scan.Storage.FriendlyName} ({scan.Storage.CapacityGb:0} GB)"
            : $"{scan.Storage.DiskType} • {scan.Storage.FriendlyName}";

        // Temperatura inicial ou % Desempenho / Boost CPU (sem WMI contínuo)
        _latestCpuBoostPercent = await Task.Run(HardwareScanner.QueryCpuPerformanceBoostPercent);
        double? initCpuTemp = scan.Thermal.IsSensorAvailable ? scan.Thermal.Celsius : null;
        GpuDriverTelemetry initGpu = _turboMode.QueryNativeDriverGpuTelemetry(_detectedGpuVendorId, _isIntegratedGpuOnly);
        UpdateThermalAndGpuGaugeClean(
            gpuTempRaw: initGpu.TemperatureCelsius,
            gpuLoadPct: initGpu.UsagePercent,
            gpuSource: initGpu.SourceName,
            cpuTempRaw: initCpuTemp,
            cpuThermalSource: scan.Thermal.SourceDescription,
            cpuBoostRaw: _latestCpuBoostPercent);

        // Resultado da Auto-Calibração
        CalibratedTierName = calibration.TierDisplayName;
        CalibratedTierDescription = calibration.TierDescription;
        MemorySaverEnabled = calibration.MemorySaverEnabled;
        MemorySaverBadgeText = calibration.MemorySaverEnabled
            ? "Memory Saver: ATIVO (< 16 GB)"
            : "Memory Saver: Standby (≥ 16 GB)";

        IsGpuTurboAllowed = calibration.IsGpuTurboAllowed;
        GpuTurboStatusText = calibration.GpuTurboSummaryText;
        NotifyBentoGpuRadios();

        if (!calibration.IsGpuTurboAllowed && _preferences.GpuTurboActive)
        {
            _preferences.GpuTurboActive = false;
            _backupManager.SavePreferences(_preferences);
            _ = await _optimizerService.SetGpuTurboAsync(false, isIntegratedGpuOnly: true);
        }

        _preferences.MemorySaverActive = calibration.MemorySaverEnabled;
        _backupManager.SavePreferences(_preferences);

        HardwareAlerts.Clear();
        foreach (HardwareVisualAlert alert in calibration.Alerts)
        {
            HardwareAlerts.Add(alert);
        }
        HasHardwareAlerts = HardwareAlerts.Count > 0;
    }

    private async Task ApplyCalibratedProfileAsync()
    {
        IsBusy = true;
        SetBanner($"Aplicando perfil auto-calibrado ({CalibratedTierName}) em User-Mode...", ok: true);

        try
        {
            if (_lastCalibration is null)
            {
                await RunFullHardwareScanAndCalibrateAsync(forceRescan: true);
            }

            OptimizationResult baseResult = await _optimizerService.ApplyRecommendedProfileAsync(_preferences);

            bool enableGpuTurbo = _lastCalibration?.IsGpuTurboAllowed == true;
            OptimizationResult gpuRes = await _optimizerService.SetGpuTurboAsync(
                enable: enableGpuTurbo,
                isIntegratedGpuOnly: _isIntegratedGpuOnly);

            _preferences.GpuTurboActive = enableGpuTurbo && gpuRes.Success;
            _preferences.MemorySaverActive = _lastCalibration?.MemorySaverEnabled == true;
            _preferences.SelectedProfile = CalibratedTierName;
            _backupManager.SavePreferences(_preferences);

            SyncUiFromPreferences();
            await RefreshHardwareSnapshotAsync();

            string gpuNote = _isIntegratedGpuOnly
                ? "GpuTurbo desabilitado automaticamente (GPU integrada)."
                : "GpuTurbo ativado.";
            SetBanner($"Perfil '{CalibratedTierName}' aplicado! {gpuNote}", baseResult.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    #region Grelha de Ajustes de Sistema (V2)

    private void BuildSystemTweaksCardsFromPreferences()
    {
        SystemTweakCards.Clear();
        foreach (SystemTweakDefinition def in SystemTweaksService.GetDefinitions())
        {
            bool initial = GetPreferenceValueForTweak(def.Id);
            SystemTweakCards.Add(new SystemTweakCardViewModel(def, initial, OnIndividualSystemTweakToggledAsync));
        }

        SelectedTweaksQuickProfile = string.IsNullOrWhiteSpace(_preferences.SelectedTweaksQuickProfile)
            ? "Padrão"
            : _preferences.SelectedTweaksQuickProfile;
    }

    private bool GetPreferenceValueForTweak(SystemTweakId id) => id switch
    {
        SystemTweakId.DisableDeliveryOptimization => _preferences.TweakDisableDeliveryOpt,
        SystemTweakId.DisableNicPowerSaving => _preferences.TweakDisableNicPowerSaving,
        SystemTweakId.DisableNtfsLastAccess => _preferences.TweakDisableNtfsLastAccess,
        SystemTweakId.FastKeyboardRepeat => _preferences.TweakFastKeyboardRepeat,
        SystemTweakId.DisableXboxGameBarCapture => _preferences.TweakDisableXboxGameBarCapture,
        SystemTweakId.MmcssGamesPriority => _preferences.TweakMmcssGamesPriority,
        SystemTweakId.TcpAckFrequencyOne => _preferences.TweakTcpAckFrequency,
        SystemTweakId.TcpNoDelayOne => _preferences.TweakTcpNoDelay,
        _ => false
    };

    private void SetPreferenceValueForTweak(SystemTweakId id, bool value)
    {
        switch (id)
        {
            case SystemTweakId.DisableDeliveryOptimization: _preferences.TweakDisableDeliveryOpt = value; break;
            case SystemTweakId.DisableNicPowerSaving: _preferences.TweakDisableNicPowerSaving = value; break;
            case SystemTweakId.DisableNtfsLastAccess: _preferences.TweakDisableNtfsLastAccess = value; break;
            case SystemTweakId.FastKeyboardRepeat: _preferences.TweakFastKeyboardRepeat = value; break;
            case SystemTweakId.DisableXboxGameBarCapture: _preferences.TweakDisableXboxGameBarCapture = value; break;
            case SystemTweakId.MmcssGamesPriority: _preferences.TweakMmcssGamesPriority = value; break;
            case SystemTweakId.TcpAckFrequencyOne: _preferences.TweakTcpAckFrequency = value; break;
            case SystemTweakId.TcpNoDelayOne: _preferences.TweakTcpNoDelay = value; break;
        }
    }

    private async Task OnIndividualSystemTweakToggledAsync(SystemTweakCardViewModel card, bool enable)
    {
        IsBusy = true;
        try
        {
            OptimizationResult res = await _systemTweaksService.ApplySingleTweakAsync(card.Id, enable);
            if (!res.Success)
            {
                card.SetEnabledSilently(!enable);
                SetBanner(res.Message, ok: false);
                return;
            }

            SetPreferenceValueForTweak(card.Id, enable);
            SelectedTweaksQuickProfile = "Personalizado";
            _preferences.SelectedTweaksQuickProfile = "Personalizado";
            _backupManager.SavePreferences(_preferences);
            SetBanner(res.Message, ok: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyTweaksQuickProfileUiAsync(string? profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName)) return;

        if (profileName.Equals("Personalizado", StringComparison.OrdinalIgnoreCase))
        {
            SelectedTweaksQuickProfile = "Personalizado";
            _preferences.SelectedTweaksQuickProfile = "Personalizado";
            _backupManager.SavePreferences(_preferences);
            SetBanner("Modo Personalizado selecionado: ative ou desative qualquer cartão abaixo individualmente.", ok: true);
            return;
        }

        bool enableAll = profileName.Equals("Alto Desempenho", StringComparison.OrdinalIgnoreCase);
        IsBusy = true;
        SetBanner(
            enableAll
                ? "Aplicando perfil rápido 'Alto Desempenho' na Grelha de Ajustes..."
                : "Revertendo Grelha de Ajustes para o perfil 'Padrão' (factory_backup.json)...",
            ok: true);

        try
        {
            int okCount = 0;
            foreach (SystemTweakCardViewModel card in SystemTweakCards)
            {
                OptimizationResult res = await _systemTweaksService.ApplySingleTweakAsync(card.Id, enableAll);
                bool finalState = res.Success ? enableAll : card.IsEnabled;
                card.SetEnabledSilently(finalState);
                SetPreferenceValueForTweak(card.Id, finalState);
                if (res.Success) okCount++;
            }

            SelectedTweaksQuickProfile = enableAll ? "Alto Desempenho" : "Padrão";
            _preferences.SelectedTweaksQuickProfile = SelectedTweaksQuickProfile;
            _backupManager.SavePreferences(_preferences);

            SetBanner(
                $"Perfil '{SelectedTweaksQuickProfile}' aplicado ({okCount}/{SystemTweakCards.Count} ajustes processados).",
                okCount > 0);
        }
        finally
        {
            IsBusy = false;
        }
    }

    #endregion

    #region Memória & Automação de RAM (V2)

    private void ExecuteManualStandbyPurgeUi()
    {
        OptimizationResult res = _memoryAutomationService.ExecuteManualStandbyPurge();
        MemoryAutomationStatusText = _memoryAutomationService.LastAutomationEventText;
        SetBanner(res.Message, res.Success);
        _ = RefreshHardwareSnapshotAsync();
    }

    private async Task ExecuteTrimIdleAppsAllowlistUiAsync()
    {
        IsBusy = true;
        try
        {
            OptimizationResult res = await _memoryAutomationService.TrimIdleAppsRespectingAllowlistAsync(
                _preferences.RamAllowlistProcesses,
                _preferences.TargetGameExecutables);

            MemoryAutomationStatusText = _memoryAutomationService.LastAutomationEventText;
            SetBanner(res.Message, res.Success);
            await RefreshHardwareSnapshotAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void AddProcessToRamAllowlist()
    {
        string exe = CompetitiveBoost.NormalizeGameExeName(NewAllowlistExeInput);
        if (string.IsNullOrWhiteSpace(exe)) return;

        if (!_preferences.RamAllowlistProcesses.Any(p => p.Equals(exe, StringComparison.OrdinalIgnoreCase)))
        {
            _preferences.RamAllowlistProcesses.Add(exe);
            RamAllowlistProcesses.Add(exe);
            _backupManager.SavePreferences(_preferences);
            NewAllowlistExeInput = string.Empty;
            SetBanner($"Aplicativo '{exe}' adicionado à Lista de Permissões de Memória.", ok: true);
        }
    }

    private void RemoveProcessFromRamAllowlist(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return;

        _preferences.RamAllowlistProcesses.RemoveAll(p => p.Equals(exe, StringComparison.OrdinalIgnoreCase));
        RamAllowlistProcesses.Remove(exe);
        _backupManager.SavePreferences(_preferences);
        SetBanner($"Aplicativo '{exe}' removido da Lista de Permissões.", ok: true);
    }

    #endregion

    private async Task TogglePowerAsync(bool enable)
    {
        IsBusy = true;
        OptimizationResult res = await _optimizerService.SetPowerAndLatencyOptimizationAsync(enable);
        _preferences.PowerOptimized = res.Success ? enable : !enable;
        _backupManager.SavePreferences(_preferences);
        SyncUiFromPreferences();
        SetBanner(res.Message, res.Success);
        await RefreshHardwareSnapshotAsync();
        IsBusy = false;
    }

    private async Task ToggleServicesAsync(bool enable)
    {
        IsBusy = true;
        OptimizationResult res = await _optimizerService.SetBackgroundServicesOptimizationAsync(enable);
        _preferences.ServicesOptimized = res.Success ? enable : !enable;
        _backupManager.SavePreferences(_preferences);
        SyncUiFromPreferences();
        SetBanner(res.Message, res.Success);
        await RefreshHardwareSnapshotAsync();
        IsBusy = false;
    }

    private async Task ToggleNetworkAsync(bool enable)
    {
        IsBusy = true;
        OptimizationResult res = await _optimizerService.SetNetworkAndDnsOptimizationAsync(enable, SelectedDnsPreset);
        _preferences.NetworkDnsOptimized = res.Success ? enable : !enable;
        _backupManager.SavePreferences(_preferences);
        SyncUiFromPreferences();
        SetBanner(res.Message, res.Success);
        await RefreshHardwareSnapshotAsync();
        IsBusy = false;
    }

    private async Task ToggleGraphicsIfeoAsync(bool enable)
    {
        IsBusy = true;
        OptimizationResult res = await _optimizerService.SetGraphicsAndIfeoOptimizationAsync(
            enable,
            _preferences.TargetGameExecutables);
        _preferences.GraphicsIfeoOptimized = res.Success ? enable : !enable;
        _backupManager.SavePreferences(_preferences);
        SyncUiFromPreferences();
        SetBanner(res.Message, res.Success);
        IsBusy = false;
    }

    private async Task ToggleGpuTurboAsync(bool enable)
    {
        if (_isIntegratedGpuOnly)
        {
            SetBanner("GpuTurbo permanece desabilitado automaticamente em sistemas apenas com GPU integrada.", ok: false);
            return;
        }

        IsBusy = true;
        OptimizationResult res = await _optimizerService.SetGpuTurboAsync(enable, _isIntegratedGpuOnly);
        _preferences.GpuTurboActive = res.Success ? enable : !enable;
        _backupManager.SavePreferences(_preferences);
        SyncUiFromPreferences();
        SetBanner(res.Message, res.Success);
        IsBusy = false;
    }

    private void ExecuteFlushDns()
    {
        bool ok = _networkOptimizer.FlushDnsCacheWithIpConfig();
        SetBanner(ok ? "Cache DNS do Windows limpo com sucesso (ipconfig /flushdns)." : "Não foi possível limpar o cache DNS.", ok);
    }

    private List<CleanerCategoryId> GetSelectedCleanerCategories()
    {
        var selected = new List<CleanerCategoryId>(4);
        if (CleanSystemTempSelected) selected.Add(CleanerCategoryId.SystemTemp);
        if (CleanGpuShadersSelected) selected.Add(CleanerCategoryId.GpuShaderCache);
        if (CleanLogsRecycleSelected) selected.Add(CleanerCategoryId.LogsAndRecycleBin);
        if (CleanBrowsersLaunchersSelected) selected.Add(CleanerCategoryId.BrowserAndLauncherCache);
        return selected;
    }

    private bool HasAnyCleanerCategorySelected()
        => CleanSystemTempSelected || CleanGpuShadersSelected || CleanLogsRecycleSelected || CleanBrowsersLaunchersSelected;

    private void OnCleanerSelectionChanged()
    {
        CommandManager.InvalidateRequerySuggested();

        if (!HasAnyCleanerCategorySelected())
        {
            CanCleanNow = false;
            CleanerTotalSizeBadge = "0,0 MB";
            CleanerStepStatusText = "Selecione ao menos uma categoria para analisar.";
            return;
        }

        if (_lastCleanerAnalysis is null)
        {
            CleanGpuShadersSizeText = CleanGpuShadersSelected ? "Aguardando análise" : "Não marcado (opcional)";
            CleanerStepStatusText = "Passo 1: Clique em 'Analisar Lixo' para calcular o espaço recuperável (> 24h).";
            return;
        }

        List<CleanerCategoryId> selected = GetSelectedCleanerCategories();
        bool needsNewAnalysis = selected.Any(catId =>
            _lastCleanerAnalysis.Categories.FirstOrDefault(c => c.Category == catId)?.WasAnalyzed != true);

        if (needsNewAnalysis)
        {
            CanCleanNow = false;
            CleanerStepStatusText = "Nova categoria incluída — clique em 'Analisar Lixo' antes de limpar.";
            return;
        }

        long activeBytes = _lastCleanerAnalysis.Categories
            .Where(c => c.WasAnalyzed && selected.Contains(c.Category))
            .Sum(c => c.EligibleBytes);

        int activeItems = _lastCleanerAnalysis.Categories
            .Where(c => c.WasAnalyzed && selected.Contains(c.Category))
            .Sum(c => c.EligibleFilesCount);

        CleanerTotalSizeBadge = SystemCleaner.FormatBytes(activeBytes);
        CanCleanNow = activeItems > 0 || activeBytes > 0;
        CleanerStepStatusText = CanCleanNow
            ? $"Passo 2 liberado: {CleanerTotalSizeBadge} ({activeItems} itens > 24h) prontos para limpeza segura."
            : "Nenhum arquivo antigo (> 24h) pendente nas categorias selecionadas.";
    }

    private async Task AnalyzeJunkAsync()
    {
        List<CleanerCategoryId> selected = GetSelectedCleanerCategories();
        if (selected.Count == 0)
        {
            SetBanner("Marque ao menos uma categoria em Limpeza Clean.", ok: false);
            return;
        }

        IsCleanerBusy = true;
        CanCleanNow = false;
        CleanerStepStatusText = "Analisando diretórios da whitelist (ignorando links simbólicos e arquivos < 24h)...";
        SetBanner("Analisando arquivos temporários com travas ISO/IEC 25010...", ok: true);

        try
        {
            CleanerAnalysisReport report = await _systemCleaner.AnalyzeAsync(selected);
            _lastCleanerAnalysis = report;

            UpdateCategoryBadgeFromAnalysis(report, CleanerCategoryId.SystemTemp, val => CleanSystemTempSizeText = val);
            UpdateCategoryBadgeFromAnalysis(report, CleanerCategoryId.GpuShaderCache, val => CleanGpuShadersSizeText = val);
            UpdateCategoryBadgeFromAnalysis(report, CleanerCategoryId.LogsAndRecycleBin, val => CleanLogsRecycleSizeText = val);
            UpdateCategoryBadgeFromAnalysis(report, CleanerCategoryId.BrowserAndLauncherCache, val => CleanBrowsersLaunchersSizeText = val);

            CleanerTotalSizeBadge = report.FormattedTotalSize;
            CanCleanNow = report.TotalEligibleItems > 0 || report.TotalEligibleBytes > 0;

            CleanerStepStatusText = CanCleanNow
                ? $"Passo 2 liberado: {report.FormattedTotalSize} encontrados ({report.TotalEligibleItems} itens com > 24h). Clique em 'Limpar Agora'."
                : "Sistema limpo! Nenhum arquivo elegível (> 24h) encontrado nas categorias marcadas.";

            SetBanner($"Análise concluída: {report.FormattedTotalSize} detectados.", ok: true);
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Erro durante análise de limpeza.", ex);
            CleanerStepStatusText = "Falha ao concluir análise.";
            SetBanner("Erro ao analisar arquivos temporários.", ok: false);
        }
        finally
        {
            IsCleanerBusy = false;
        }
    }

    private async Task CleanJunkNowAsync()
    {
        if (_lastCleanerAnalysis is null) return;

        List<CleanerCategoryId> selected = GetSelectedCleanerCategories();
        if (selected.Count == 0) return;

        IsCleanerBusy = true;
        CanCleanNow = false;
        CleanerStepStatusText = "Removendo itens validados com segurança (arquivos em uso serão ignorados)...";
        SetBanner("Executando limpeza segura...", ok: true);

        try
        {
            CleanerExecutionReport execReport = await _systemCleaner.CleanAsync(_lastCleanerAnalysis, selected);
            _lastCleanerAnalysis = null;

            if (execReport.FreedBytesByCategory.TryGetValue(CleanerCategoryId.SystemTemp, out long b1))
                CleanSystemTempSizeText = $"Liberado: {SystemCleaner.FormatBytes(b1)}";
            if (execReport.FreedBytesByCategory.TryGetValue(CleanerCategoryId.GpuShaderCache, out long b2))
                CleanGpuShadersSizeText = $"Liberado: {SystemCleaner.FormatBytes(b2)}";
            if (execReport.FreedBytesByCategory.TryGetValue(CleanerCategoryId.LogsAndRecycleBin, out long b3))
                CleanLogsRecycleSizeText = $"Liberado: {SystemCleaner.FormatBytes(b3)}";
            if (execReport.FreedBytesByCategory.TryGetValue(CleanerCategoryId.BrowserAndLauncherCache, out long b4))
                CleanBrowsersLaunchersSizeText = $"Liberado: {SystemCleaner.FormatBytes(b4)}";

            CleanerTotalSizeBadge = execReport.FormattedFreedSize;
            CleanerStepStatusText =
                $"Limpeza concluída! {execReport.FormattedFreedSize} liberados ({execReport.DeletedItemsCount} removidos • {execReport.SkippedInUseCount} em uso ignorados).";

            SetBanner($"Limpeza Clean finalizada: {execReport.FormattedFreedSize} recuperados.", ok: true);
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Erro durante execução da limpeza.", ex);
            CleanerStepStatusText = "Ocorreu um aviso durante a limpeza.";
            SetBanner("A limpeza terminou com avisos.", ok: false);
        }
        finally
        {
            IsCleanerBusy = false;
        }
    }

    private static void UpdateCategoryBadgeFromAnalysis(
        CleanerAnalysisReport report,
        CleanerCategoryId categoryId,
        Action<string> setter)
    {
        CategoryAnalysisSummary? summary = report.Categories.FirstOrDefault(c => c.Category == categoryId);
        if (summary is null || !summary.WasAnalyzed)
        {
            setter("Não marcado");
            return;
        }

        setter($"{summary.FormattedSize} ({summary.EligibleFilesCount} itens > 24h)");
    }

    private async Task ManualRestorePointAsync()
    {
        IsBusy = true;
        SetBanner("Solicitando criação assíncrona de Ponto de Restauração do Windows...", ok: true);
        bool created = await _backupManager.CreateWindowsRestorePointAsync(_factoryBackup);
        _factoryBackup = _backupManager.LoadFactoryBackup() ?? _factoryBackup;
        if (_factoryBackup is not null)
        {
            UpdateBackupDisplay(_factoryBackup);
        }

        SetBanner(
            created
                ? "Ponto de Restauração do Windows criado com sucesso."
                : "Proteção do Sistema indisponível ou restrita pelo Windows. Backup JSON local permanece íntegro.",
            created);
        IsBusy = false;
    }

    private async Task PromptAndRestoreDefaultsAsync(Window? ownerWindow)
    {
        var dialog = new RestoreConfirmDialog
        {
            Owner = ownerWindow
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        SetBanner("Revertendo todas as configurações para o padrão original (factory_backup.json)...", ok: true);

        _turboMode.RollbackAll(_detectedGpuVendorId, _isIntegratedGpuOnly);
        _competitiveBoost.RollbackSession();
        TurboSessionStateChanged?.Invoke(false);

        RestoreReport report = await _backupManager.RestoreFactoryDefaultsAsync(dialog.WipeLocalAppDataSelected);

        if (report.AppDataWiped)
        {
            MessageBox.Show(
                "Todas as configurações originais do Windows foram restauradas e os dados locais em %LOCALAPPDATA%\\GMZOpt foram removidos.\n\nO GMZ Opt será encerrado agora.",
                "GMZ Opt — Restauração Concluída",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            Application.Current.Shutdown();
            return;
        }

        _preferences = _backupManager.LoadPreferences();
        BuildSystemTweaksCardsFromPreferences();
        SyncUiFromPreferences();
        await RefreshHardwareSnapshotAsync();

        SetBanner(
            report.Warnings.Count == 0
                ? "Padrão original do Windows restaurado com sucesso!"
                : $"Restaurado com avisos ({report.Warnings.Count}). Verifique a aba Config & Privacidade.",
            report.Warnings.Count == 0);

        IsBusy = false;
    }

    public async Task RefreshHardwareSnapshotAsync()
    {
        SystemStatusSnapshot snap = await _hardwareMonitor.CaptureSnapshotAsync(forceMetadataRefresh: true);
        ApplySnapshotToUi(snap, reloadBackupDiskState: true);
    }

    private void ApplySnapshotToUi(SystemStatusSnapshot snap, bool reloadBackupDiskState)
    {
        OsCaption = snap.OsCaption;

        if (!double.IsNaN(snap.CpuPerformanceBoostPercent) &&
            !double.IsInfinity(snap.CpuPerformanceBoostPercent) &&
            snap.CpuPerformanceBoostPercent > 0.5)
        {
            _latestCpuBoostPercent = snap.CpuPerformanceBoostPercent;
        }

        // Gauge 1: CPU (via PerformanceCounter / PDH "% Processor Time")
        CpuLoadPercent = snap.CpuLoadPercent;
        CpuGaugePercentage = snap.CpuLoadPercent;
        CpuGaugeDisplay = $"{snap.CpuLoadPercent}%";

        // Gauge 2: RAM
        RamLoadPercent = snap.RamLoadPercent;
        RamGaugePercentage = snap.RamLoadPercent;
        RamGaugeDisplay = $"{snap.RamLoadPercent}%";
        RamUsageText = $"{snap.RamUsedGb:0.0} / {snap.RamTotalGb:0.0} GB ({snap.RamLoadPercent}%)";
        uint cachedRamMhz = _lastScanReport?.Ram.ConfiguredClockMhz ?? 0;
        RamStatusBadgeText = snap.RamLoadPercent >= 85
            ? "ALTA CARGA"
            : (cachedRamMhz is > 0 and <= 2400 ? "JEDEC BAIXO" : "ESTÁVEL");

        // Gauge 3: Temperatura Híbrida (NVAPI/ADLX -> LibreHardwareMonitor -> Último Válido -> % Boost CPU PDH)
        UpdateThermalAndGpuGaugeClean(
            gpuTempRaw: snap.GpuTemperatureCelsius,
            gpuLoadPct: snap.GpuLoadPercent,
            gpuSource: snap.GpuSensorSource,
            cpuTempRaw: snap.CpuTemperatureCelsius,
            cpuThermalSource: snap.CpuThermalSource,
            cpuBoostRaw: _latestCpuBoostPercent);

        // Atualiza alerta de Hz sem WMI caso o usuário altere a taxa de atualização do monitor no Windows
        if (_lastScanReport is not null &&
            snap.DisplayRefreshRateHz > 0 &&
            _lastScanReport.Display.RefreshRateHz != snap.DisplayRefreshRateHz)
        {
            NativeUserModeInterop.DisplayModeInfo liveMode = NativeUserModeInterop.QueryPrimaryDisplayMode();
            _lastScanReport = _lastScanReport with
            {
                Display = new DisplayHardwareInfo(liveMode.Width, liveMode.Height, liveMode.RefreshRateHz)
            };
            DisplaySpecText = _lastScanReport.Display.FormattedSummary;
            AutoCalibrationResult recal = _autoProfileEngine.Calibrate(_lastScanReport);
            HardwareAlerts.Clear();
            foreach (HardwareVisualAlert alert in recal.Alerts)
            {
                HardwareAlerts.Add(alert);
            }
            HasHardwareAlerts = HardwareAlerts.Count > 0;
        }

        ActivePowerPlan = snap.ActivePowerPlanName;
        TimerResolutionText = $"{snap.TimerResolutionMs:0.000} ms (ntdll)";
        IsLowLatencyTimerActive = snap.TimerResolutionMs <= 1.05 || _competitiveBoost.IsSessionActive;
        ActiveDnsSummary = snap.ActiveDnsSummary;

        if (snap.TrackedServices.Count > 0)
        {
            TrackedServices.Clear();
            foreach (ServiceLiveStatus svc in snap.TrackedServices)
            {
                TrackedServices.Add(svc);
            }
        }

        if (reloadBackupDiskState)
        {
            FactoryBackupState? reloadedBackup = _backupManager.LoadFactoryBackup();
            if (reloadedBackup is not null)
            {
                _factoryBackup = reloadedBackup;
                UpdateBackupDisplay(reloadedBackup);
            }
        }
    }

    /// <summary>
    /// Fallback limpo na UI: trata valores 0, NaN ou sensores indisponíveis exibindo graciosamente
    /// o último valor térmico válido ou a métrica dinâmica "% Boost CPU" (PDH), sem travar em "N/D".
    /// </summary>
    private void UpdateThermalAndGpuGaugeClean(
        double? gpuTempRaw,
        uint? gpuLoadPct,
        string gpuSource,
        double? cpuTempRaw,
        string cpuThermalSource,
        double cpuBoostRaw)
    {
        double safeBoost = (!double.IsNaN(cpuBoostRaw) && !double.IsInfinity(cpuBoostRaw) && cpuBoostRaw > 0.5)
            ? cpuBoostRaw
            : _latestCpuBoostPercent;

        double? validGpuTemp = IsValidUiTemperature(gpuTempRaw)
            ? Math.Round(gpuTempRaw!.Value, 0)
            : _lastUiValidGpuTempC;

        if (IsValidUiTemperature(gpuTempRaw))
        {
            _lastUiValidGpuTempC = validGpuTemp;
        }

        double? validCpuTemp = IsValidUiTemperature(cpuTempRaw)
            ? Math.Round(cpuTempRaw!.Value, 0)
            : _lastUiValidCpuTempC;

        if (IsValidUiTemperature(cpuTempRaw))
        {
            _lastUiValidCpuTempC = validCpuTemp;
        }

        string gpuSrcLabel = string.IsNullOrWhiteSpace(gpuSource) ? "NVAPI/ADLX" : gpuSource;
        string cpuPart = validCpuTemp.HasValue
            ? $"{validCpuTemp.Value:0}°C"
            : $"Boost {safeBoost:0}%";
        string gpuPart = validGpuTemp.HasValue
            ? (gpuLoadPct.HasValue ? $"{validGpuTemp.Value:0}°C ({gpuLoadPct.Value}%)" : $"{validGpuTemp.Value:0}°C")
            : (_isIntegratedGpuOnly ? "Integrada" : (gpuLoadPct.HasValue ? $"Uso {gpuLoadPct.Value}%" : "Padrão"));

        TurboLiveThermalSummary = $"Telemetria Atual — CPU: {cpuPart} (Limite 85°C) • GPU: {gpuPart} (Limite 83°C)";

        if (validGpuTemp.HasValue)
        {
            TempGaugeTitle = "TEMP GPU";
            TempGaugePercentage = Math.Clamp(validGpuTemp.Value, 0, 100);
            TempGaugeDisplay = $"{validGpuTemp.Value:0}°C";

            string loadTag = gpuLoadPct.HasValue ? $"GPU {gpuLoadPct.Value}% ({gpuSrcLabel})" : gpuSrcLabel;
            TempGaugeSubtitle = validCpuTemp.HasValue
                ? $"{loadTag} • CPU {validCpuTemp.Value:0}°C"
                : $"{loadTag} • Boost {safeBoost:0}%";
            IsTemperatureHigh = validGpuTemp.Value >= 78.0;
        }
        else if (validCpuTemp.HasValue)
        {
            string cpuSrcLabel = string.IsNullOrWhiteSpace(cpuThermalSource) ? "Sensor CPU" : cpuThermalSource;
            TempGaugeTitle = "TEMPERATURA";
            TempGaugePercentage = Math.Clamp(validCpuTemp.Value, 0, 100);
            TempGaugeDisplay = $"{validCpuTemp.Value:0}°C";
            TempGaugeSubtitle = gpuLoadPct.HasValue
                ? $"{cpuSrcLabel} • GPU {gpuLoadPct.Value}% • Boost {safeBoost:0}%"
                : $"{cpuSrcLabel} • Boost {safeBoost:0}%";
            IsTemperatureHigh = validCpuTemp.Value >= 78.0;
        }
        else
        {
            TempGaugeTitle = "BOOST CPU";
            TempGaugePercentage = Math.Clamp((safeBoost / 140.0) * 100.0, 5.0, 100.0);
            TempGaugeDisplay = $"{safeBoost:0}%";
            TempGaugeSubtitle = gpuLoadPct.HasValue
                ? $"% Boost CPU (PDH) • GPU {gpuLoadPct.Value}%"
                : "% Desempenho / Boost CPU (PDH)";
            IsTemperatureHigh = false;
        }
    }

    private static bool IsValidUiTemperature(double? temp)
        => temp.HasValue && !double.IsNaN(temp.Value) && !double.IsInfinity(temp.Value) && temp.Value >= 10.0 && temp.Value <= 125.0;

    private void NotifyCpuBoostLevelRadios()
    {
        OnPropertyChanged(nameof(IsCpuLevel0Selected));
        OnPropertyChanged(nameof(IsCpuLevel1Selected));
        OnPropertyChanged(nameof(IsCpuLevel2Selected));
        OnPropertyChanged(nameof(IsCpuBoostMaxLedActive));
        OnPropertyChanged(nameof(OptimizationStateText));
    }

    private void NotifyBentoGpuRadios()
    {
        OnPropertyChanged(nameof(IsBentoGpuOff));
        OnPropertyChanged(nameof(IsBentoGpuLight));
        OnPropertyChanged(nameof(IsBentoGpuMax));
        OnPropertyChanged(nameof(GpuBentoModeBadgeText));
    }

    private async Task ApplyBentoCpuBoostQuickAsync()
    {
        var level = (CpuBoostLevel)Math.Clamp(_selectedCpuBoostLevelIndex, 0, 2);
        TurboApplyResult res = await _turboMode.ApplyConfigurationAsync(
            level,
            _detectedGpuVendorId,
            _isIntegratedGpuOnly,
            !_isIntegratedGpuOnly && TurboUnlockGpuPowerLimit && GpuTurboEnabled,
            !_isIntegratedGpuOnly && TurboApplyGpuFanMin75 && GpuTurboEnabled);

        NotifyModulesSummary();
        SetBanner(res.Message, res.Success);
    }

    private async Task SetBentoGpuModeAsync(int modeIndex)
    {
        if (_isIntegratedGpuOnly)
        {
            _bentoGpuModeIndex = 0;
            NotifyBentoGpuRadios();
            SetBanner("GpuTurbo desabilitado automaticamente em sistemas apenas com GPU integrada.", ok: false);
            return;
        }

        _bentoGpuModeIndex = Math.Clamp(modeIndex, 0, 2);
        bool enableGpu = _bentoGpuModeIndex > 0;
        TurboUnlockGpuPowerLimit = enableGpu;
        TurboApplyGpuFanMin75 = _bentoGpuModeIndex == 2;

        _suppressToggleCallbacks = true;
        SetProperty(ref _gpuTurboEnabled, enableGpu, nameof(GpuTurboEnabled));
        _suppressToggleCallbacks = false;

        NotifyBentoGpuRadios();
        NotifyModulesSummary();

        IsBusy = true;
        try
        {
            OptimizationResult mmcssRes = await _optimizerService.SetGpuTurboAsync(enableGpu, _isIntegratedGpuOnly);
            _preferences.GpuTurboActive = mmcssRes.Success ? enableGpu : !enableGpu;
            _backupManager.SavePreferences(_preferences);

            var cpuLevel = (CpuBoostLevel)Math.Clamp(_selectedCpuBoostLevelIndex, 0, 2);
            TurboApplyResult sdkRes = await _turboMode.ApplyConfigurationAsync(
                cpuLevel,
                _detectedGpuVendorId,
                _isIntegratedGpuOnly,
                unlockGpuPowerLimit: enableGpu,
                applyGpuFanMin75: _bentoGpuModeIndex == 2);

            string label = _bentoGpuModeIndex == 2
                ? "GPU Turbo Máximo (MMCSS + Power Limit + Cooler 75%)"
                : (_bentoGpuModeIndex == 1 ? "GPU Turbo Leve (MMCSS + Power Limit)" : "GPU Turbo Desativado");
            SetBanner($"{label} • {sdkRes.Message}", mmcssRes.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenWindowsDisplaySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:display-advanced")
            {
                UseShellExecute = true
            });
            SetBanner("Configurações avançadas de tela do Windows abertas.", ok: true);
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("desk.cpl")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                LocalLogger.Warn($"Não foi possível abrir configurações de monitor: {ex.Message}");
                SetBanner("Não foi possível abrir o painel de tela do Windows.", ok: false);
            }
        }
    }

    private void BrowseTurboGameExecutable()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Selecionar Executável do Jogo (.exe)",
            Filter = "Executável de Jogo (*.exe)|*.exe"
        };

        if (dlg.ShowDialog() == true)
        {
            OptionalGameLaunchPath = dlg.FileName;
            SelectedTurboGameExe = Path.GetFileName(dlg.FileName);
            TurboSessionStatusText = $"Jogo selecionado: {SelectedTurboGameExe} (início automático habilitado).";
        }
    }

    private async Task ApplyTurboInWindowPreviewAsync()
    {
        string normalizedExe = CompetitiveBoost.NormalizeGameExeName(SelectedTurboGameExe);
        if (string.IsNullOrWhiteSpace(normalizedExe))
        {
            SetBanner("Informe o nome do executável do jogo (ex: cs2.exe).", ok: false);
            return;
        }

        IsBusy = true;
        try
        {
            var level = (CpuBoostLevel)Math.Clamp(_selectedCpuBoostLevelIndex, 0, 2);
            CompetitiveBoostResult boostRes = await _competitiveBoost.ActivateSessionAsync(
                normalizedExe,
                TurboLockTimer05Ms,
                TurboPauseDynamicServices,
                TurboApplySafeIfeo);

            TurboApplyResult turboRes = await _turboMode.ApplyConfigurationAsync(
                level,
                _detectedGpuVendorId,
                _isIntegratedGpuOnly,
                TurboUnlockGpuPowerLimit,
                TurboApplyGpuFanMin75);

            TurboSessionStatusText = $"Sessão de teste ativa ({boostRes.EffectiveTimerResolutionMs:0.000} ms) • {turboRes.Message}";
            TurboSessionStateChanged?.Invoke(true);
            SetBanner("Modo Turbo aplicado na sessão atual.", turboRes.Success);
            await RefreshHardwareSnapshotAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RollbackTurboInWindowPreview()
    {
        _turboMode.RollbackAll(_detectedGpuVendorId, _isIntegratedGpuOnly);
        _competitiveBoost.RollbackSession();
        TurboSessionStateChanged?.Invoke(false);
        TurboSessionStatusText = "Rollback manual executado • Timer, Serviços, CPU e GPU retornados ao padrão.";
        SetBanner("Sessão Modo Turbo revertida ao padrão.", ok: true);
        _ = RefreshHardwareSnapshotAsync();
    }

    private async Task ExecuteOptimizeAndPlayZero24hAsync(Window? ownerWindow)
    {
        string normalizedExe = CompetitiveBoost.NormalizeGameExeName(SelectedTurboGameExe);
        if (string.IsNullOrWhiteSpace(normalizedExe))
        {
            SetBanner("Informe ou selecione o .exe do jogo antes de clicar em 'Otimizar e Jogar'.", ok: false);
            return;
        }

        GamePresetProfile? matchingPreset = _presetProfiles.FirstOrDefault(p =>
            p.ExecutableName.Equals(normalizedExe, StringComparison.OrdinalIgnoreCase));

        string? launchTarget = string.IsNullOrWhiteSpace(OptionalGameLaunchPath) ? null : OptionalGameLaunchPath;
        string? launchArgs = null;

        if (matchingPreset is not null)
        {
            if (matchingPreset.KeepShaderCacheIntact)
            {
                CleanGpuShadersSelected = false;
            }

            PreLaunchPreparationResult prep = _gamePresetManager.PrepareAndBuildLaunchCommand(matchingPreset, _detectedTotalRamGb);
            if (string.IsNullOrWhiteSpace(launchTarget))
            {
                launchTarget = prep.LaunchFileName;
            }
            launchArgs = prep.LaunchArguments;
        }

        _hardwareMonitor.Dispose();
        IsBusy = true;

        var options = new WatchdogSessionOptions(
            TargetGameExecutable: normalizedExe,
            OptionalGameLaunchPath: launchTarget,
            EnableTimerLock05Ms: TurboLockTimer05Ms,
            PauseDynamicServices: TurboPauseDynamicServices,
            ApplyIfeoPriority: TurboApplySafeIfeo,
            CpuLevel: (CpuBoostLevel)Math.Clamp(_selectedCpuBoostLevelIndex, 0, 2),
            GpuVendorId: _detectedGpuVendorId,
            IsIntegratedGpuOnly: _isIntegratedGpuOnly,
            UnlockGpuPowerLimit: !_isIntegratedGpuOnly && TurboUnlockGpuPowerLimit,
            ApplyGpuFanMin75: !_isIntegratedGpuOnly && TurboApplyGpuFanMin75,
            OptionalGameLaunchArguments: launchArgs);

        await _safetyWatchdog.OptimizeAndPlayZero24hAsync(ownerWindow, options);
    }

    #region Aba Jogos & Presets (GamePresetManager)

    private void InitializeGamePresetsCollection()
    {
        _presetProfiles = _gamePresetManager.LoadOrInitializePresets();
        RebuildGamePresetsViewModels();
    }

    private void RebuildGamePresetsViewModels()
    {
        GamePresets.Clear();
        foreach (GamePresetProfile profile in _presetProfiles)
        {
            var itemVm = new GamePresetItemViewModel(
                model: profile,
                systemRamGb: _detectedTotalRamGb,
                isGpuTurboAllowedOnHardware: IsGpuTurboAllowed,
                onChangedSaveCallback: SavePresetsAndSyncExecutables,
                onResetCuratedCallback: item => _gamePresetManager.ResetToCuratedDefault(item.Model));

            GamePresets.Add(itemVm);
        }

        SyncManagedExecutablesFromPresets();
        UpdatePresetsHeaderSummary();
    }

    private void SavePresetsAndSyncExecutables()
    {
        _gamePresetManager.SavePresets(_presetProfiles);
        SyncManagedExecutablesFromPresets();
        UpdatePresetsHeaderSummary();
    }

    private void SyncManagedExecutablesFromPresets()
    {
        bool changed = false;
        foreach (GamePresetProfile p in _presetProfiles)
        {
            if (!_preferences.TargetGameExecutables.Any(e => e.Equals(p.ExecutableName, StringComparison.OrdinalIgnoreCase)))
            {
                _preferences.TargetGameExecutables.Add(p.ExecutableName);
                changed = true;
            }

            if (!ManagedExecutables.Any(e => e.Equals(p.ExecutableName, StringComparison.OrdinalIgnoreCase)))
            {
                ManagedExecutables.Add(p.ExecutableName);
            }
        }

        if (changed)
        {
            _backupManager.SavePreferences(_preferences);
        }
    }

    private void UpdatePresetsHeaderSummary()
    {
        int installedCount = _presetProfiles.Count(p => p.IsInstalled);
        int customCount = _presetProfiles.Count(p => p.IsCustomMode);
        PresetsHeaderSummaryText =
            $"{_presetProfiles.Count} perfis carregados ({installedCount} instalados detectados • {customCount} em modo Personalizado). Salvo em %LOCALAPPDATA%\\GMZOpt\\presets.json.";
    }

    private async Task ScanInstalledGamesUiAsync(bool silentBanner = false)
    {
        int found = await _gamePresetManager.ScanInstalledGamesAsync(_presetProfiles);
        foreach (GamePresetItemViewModel vm in GamePresets)
        {
            vm.RefreshAllProperties();
        }

        UpdatePresetsHeaderSummary();
        if (!silentBanner)
        {
            SetBanner($"Escaneamento concluído: {found} jogo(s) instalado(s) localizado(s) (Steam / Riot / Epic / Battle.net).", ok: true);
        }
    }

    private void AddExternalGamePresetDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Adicionar Executável de Jogo Externo (.exe)",
            Filter = "Executável (*.exe)|*.exe"
        };

        if (dlg.ShowDialog() != true) return;

        string cleanExe = CompetitiveBoost.NormalizeGameExeName(dlg.FileName);
        if (string.IsNullOrWhiteSpace(cleanExe)) return;

        GamePresetItemViewModel? existing = GamePresets.FirstOrDefault(g =>
            g.ExecutableName.Equals(cleanExe, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Model.DetectedInstallPath = dlg.FileName;
            existing.IsInstalled = true;
            SavePresetsAndSyncExecutables();
            SetBanner($"Caminho vinculado ao preset existente: {existing.DisplayName} ({cleanExe}).", ok: true);
            return;
        }

        var newProfile = new GamePresetProfile
        {
            DisplayName = Path.GetFileNameWithoutExtension(cleanExe),
            ExecutableName = cleanExe,
            ArchetypeName = "Custom_External",
            LauncherSource = "Externo (.exe)",
            IsBuiltIn = false,
            IsCustomMode = true,
            IsInstalled = true,
            DetectedInstallPath = dlg.FileName,
            CpuBoostLevel = 2,
            Timer05Ms = true,
            PauseServices = true,
            GpuTurboEnabled = IsGpuTurboAllowed,
            GpuTurboIntensity = IsGpuTurboAllowed ? GpuTurboIntensity.Leve : GpuTurboIntensity.Off
        };

        _presetProfiles.Add(newProfile);
        SavePresetsAndSyncExecutables();
        RebuildGamePresetsViewModels();
        SetBanner($"Jogo externo '{newProfile.DisplayName}' ({cleanExe}) adicionado ao presets.json.", ok: true);
    }

    private void RemoveCustomGamePreset(GamePresetItemViewModel? item)
    {
        if (item is null || item.IsBuiltIn) return;

        _presetProfiles.Remove(item.Model);
        GamePresets.Remove(item);
        SavePresetsAndSyncExecutables();
        SetBanner($"Preset personalizado '{item.DisplayName}' removido.", ok: true);
    }

    private void ExportPresetsToJsonDialog(GamePresetItemViewModel? singleItem)
    {
        string suggestedFileName = singleItem is not null
            ? $"GMZOpt_Preset_{Path.GetFileNameWithoutExtension(singleItem.ExecutableName)}.json"
            : "GMZOpt_Presets_Pack.json";

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Exportar Perfil de Jogo (.json) para Compartilhar no Discord",
            Filter = "Perfil GMZ Opt (*.json)|*.json",
            FileName = suggestedFileName
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            IEnumerable<GamePresetProfile> target = singleItem is not null
                ? new[] { singleItem.Model }
                : _presetProfiles;

            _gamePresetManager.ExportShareableJson(dlg.FileName, target);
            SetBanner("Perfil (.json) exportado com sucesso (0 dados pessoais — pronto para enviar no Discord).", ok: true);
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Falha ao exportar perfil JSON.", ex);
            SetBanner("Não foi possível exportar o arquivo .json.", ok: false);
        }
    }

    private void ImportPresetsFromJsonDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Importar Perfil (.json) Compartilhado",
            Filter = "Perfil GMZ Opt (*.json)|*.json"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            int count = _gamePresetManager.ImportShareableJson(dlg.FileName, _presetProfiles);
            RebuildGamePresetsViewModels();
            SetBanner(
                count > 0
                    ? $"{count} perfil(is) importado(s) e validado(s) com sucesso!"
                    : "Nenhum perfil válido encontrado no arquivo JSON selecionado.",
                count > 0);
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Falha ao importar perfil JSON.", ex);
            SetBanner("Arquivo JSON inválido ou incompatível.", ok: false);
        }
    }

    private void LoadPresetIntoTurboTab(GamePresetItemViewModel? item)
    {
        if (item is null) return;

        GamePresetProfile p = item.Model;
        SelectedTurboGameExe = p.ExecutableName;
        OptionalGameLaunchPath = p.DetectedInstallPath ?? string.Empty;

        _selectedCpuBoostLevelIndex = Math.Clamp(p.CpuBoostLevel, 0, 2);
        NotifyCpuBoostLevelRadios();

        TurboLockTimer05Ms = p.Timer05Ms;
        TurboPauseDynamicServices = p.PauseServices;
        TurboApplySafeIfeo = true;

        bool allowGpu = !_isIntegratedGpuOnly && p.GpuTurboEnabled && p.GpuTurboIntensity != GpuTurboIntensity.Off;
        TurboUnlockGpuPowerLimit = allowGpu;
        TurboApplyGpuFanMin75 = allowGpu && p.GpuTurboIntensity == GpuTurboIntensity.Ativo;

        if (p.KeepShaderCacheIntact)
        {
            CleanGpuShadersSelected = false;
        }

        CurrentSection = "Turbo";
        TurboSessionStatusText = $"Preset '{p.DisplayName}' ({p.ArchetypeName}) carregado e pronto para jogar.";
        SetBanner($"Preset de '{p.DisplayName}' aplicado na Aba Modo Turbo.", ok: true);
    }

    private async Task LaunchPresetWithWatchdogAsync(GamePresetItemViewModel? item)
    {
        if (item is null) return;

        GamePresetProfile p = item.Model;
        if (p.KeepShaderCacheIntact)
        {
            CleanGpuShadersSelected = false;
        }

        PreLaunchPreparationResult prep = _gamePresetManager.PrepareAndBuildLaunchCommand(p, _detectedTotalRamGb);

        bool allowGpu = !_isIntegratedGpuOnly && p.GpuTurboEnabled && p.GpuTurboIntensity != GpuTurboIntensity.Off;
        bool fan75 = allowGpu && p.GpuTurboIntensity == GpuTurboIntensity.Ativo;

        _hardwareMonitor.Dispose();
        IsBusy = true;

        var options = new WatchdogSessionOptions(
            TargetGameExecutable: p.ExecutableName,
            OptionalGameLaunchPath: prep.LaunchFileName,
            EnableTimerLock05Ms: p.Timer05Ms,
            PauseDynamicServices: p.PauseServices,
            ApplyIfeoPriority: true,
            CpuLevel: (CpuBoostLevel)Math.Clamp(p.CpuBoostLevel, 0, 2),
            GpuVendorId: _detectedGpuVendorId,
            IsIntegratedGpuOnly: _isIntegratedGpuOnly,
            UnlockGpuPowerLimit: allowGpu,
            ApplyGpuFanMin75: fan75,
            OptionalGameLaunchArguments: prep.LaunchArguments);

        Window? mainWin = Application.Current?.MainWindow;
        await _safetyWatchdog.OptimizeAndPlayZero24hAsync(mainWin, options);
    }

    #endregion

    #region Aba Teste de Hardware (HardwareBenchmark)

    private async Task ExecuteCpuThermalBenchmarkAsync()
    {
        _cpuBenchCts?.Dispose();
        _cpuBenchCts = new CancellationTokenSource();

        IsCpuBenchRunning = true;
        CpuBenchProgressPercent = 0;
        CpuBenchStatusText = "Iniciando carga multi-thread controlada (30s) • Monitorando corte térmico a 85 °C...";
        SetBanner("Executando Teste Rápido de CPU & Térmico (30s)...", ok: true);

        try
        {
            var progress = new Progress<CpuThermalBenchmarkProgress>(p =>
            {
                CpuBenchProgressPercent = p.ProgressPercent;
                CpuBenchStatusText =
                    $"Em execução: {p.ElapsedSeconds:0.0}s / 30s • Temperatura: {p.CurrentTemperatureText} (Pico: {p.PeakCelsius:0}°C)";
            });

            CpuThermalBenchmarkResult result = await _hardwareBenchmark.RunCpuAndThermalBenchmarkAsync(progress, _cpuBenchCts.Token);
            CpuBenchProgressPercent = result.CompletedFullDuration ? 100 : CpuBenchProgressPercent;
            CpuBenchStatusText = result.SummaryText;
            SetBanner(result.SummaryText, !result.AbortedByThermalLimit);
        }
        finally
        {
            IsCpuBenchRunning = false;
            await RefreshHardwareSnapshotAsync();
        }
    }

    private async Task ExecuteTimerJitterBenchmarkAsync()
    {
        IsTimerBenchRunning = true;
        TimerBenchSummaryText = "Medindo variação de latência com Stopwatch.GetTimestamp() antes e depois de 0.5 ms...";
        SetBanner("Executando Teste de Precisão do Timer (Jitter)...", ok: true);

        try
        {
            bool keepLocked = PowerOptimized || _competitiveBoost.IsSessionActive;
            TimerJitterBenchmarkResult res = await _hardwareBenchmark.RunTimerPrecisionBenchmarkAsync(keepLocked);

            TimerBenchBeforeText = $"Antes ({res.BeforeResolutionMs:0.00} ms): Wake {res.BeforeAverageWakeMs:0.00} ms • Jitter ±{res.BeforeJitterMs:0.000} ms";
            TimerBenchAfterText = $"Depois ({res.AfterResolutionMs:0.00} ms): Wake {res.AfterAverageWakeMs:0.00} ms • Jitter ±{res.AfterJitterMs:0.000} ms";
            TimerBenchSummaryText = res.SummaryText;
            SetBanner($"Teste de Timer Jitter concluído ({res.ImprovementPercent:0}% mais preciso com 0.5 ms).", ok: true);
        }
        finally
        {
            IsTimerBenchRunning = false;
            await RefreshHardwareSnapshotAsync();
        }
    }

    private async Task ExecuteSsdBenchmarkAsync()
    {
        IsSsdBenchRunning = true;
        SsdBenchProgressPercent = 0;
        SsdBenchSummaryText = "Gravando e lendo arquivo sequencial de 256 MB (FileOptions.WriteThrough)...";
        SetBanner("Executando Benchmark Sequencial SSD (256 MB)...", ok: true);

        try
        {
            var progress = new Progress<double>(pct => SsdBenchProgressPercent = pct);
            SsdBenchmarkResult res = await _hardwareBenchmark.RunSsdSequentialBenchmarkAsync(progress);

            if (res.Success)
            {
                SsdReadSpeedText = $"{res.SequentialReadMBps:0.0} MB/s";
                SsdWriteSpeedText = $"{res.SequentialWriteMBps:0.0} MB/s";
                SsdBenchProgressPercent = 100;
            }

            SsdBenchSummaryText = res.SummaryText;
            SetBanner(res.SummaryText, res.Success);
        }
        finally
        {
            IsSsdBenchRunning = false;
        }
    }

    #endregion

    #region Aba Rede & DNS (NetworkOptimizer — Sem Proxy)

    private async Task ExecuteDnsBenchmarkAsync()
    {
        IsDnsBenchRunning = true;
        SetBanner("Comparando resolução DNS real (UDP 53) entre Cloudflare, Google, Quad9 e DHCP ISP...", ok: true);

        try
        {
            IReadOnlyList<DnsBenchmarkEntry> results = await _networkOptimizer.BenchmarkDnsProvidersAsync();
            DnsBenchmarkItems.Clear();
            foreach (DnsBenchmarkEntry item in results)
            {
                DnsBenchmarkItems.Add(item);
            }

            DnsBenchmarkEntry? fastest = results.FirstOrDefault(r => r.IsRecommendedFastest);
            SetBanner(
                fastest is not null
                    ? $"Benchmark DNS concluído! Mais rápido: {fastest.DisplayName} ({fastest.AverageLatencyMs:0.0} ms)."
                    : "Benchmark DNS concluído.",
                ok: true);
        }
        finally
        {
            IsDnsBenchRunning = false;
        }
    }

    private async Task ExecuteApplyDnsOneClickAsync(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;

        IsBusy = true;
        OptimizationResult res = await _networkOptimizer.ApplyDnsOneClickAsync(providerId);
        SetBanner(res.Message, res.Success);
        await RefreshHardwareSnapshotAsync();
        IsBusy = false;
    }

    private async Task Execute30PingStabilityTestAsync()
    {
        IsPingTestRunning = true;
        PingTestProgressPercent = 0;
        PingStatusSummaryText = "Disparando 30 pings assíncronos...";
        SetBanner("Medindo Ping Médio, Jitter e Perda de Pacotes (30 amostras)...", ok: true);

        try
        {
            var progress = new Progress<PingSampleProgress>(p =>
            {
                PingTestProgressPercent = (p.SentCount / (double)p.TotalCount) * 100.0;
                PingAverageDisplay = $"{p.RunningAverageMs:0.0} ms";
                PingJitterDisplay = $"±{p.RunningJitterMs:0.00} ms";
                PingLossDisplay = $"{p.RunningLossPercent:0.0}%";
                PingStatusSummaryText = $"Pacote {p.SentCount}/{p.TotalCount} enviado...";
            });

            PingStabilityReport report = await _networkOptimizer.Run30PingStabilityTestAsync(PingTargetHostInput, progress);
            PingAverageDisplay = $"{report.AveragePingMs:0.0} ms";
            PingJitterDisplay = $"±{report.JitterMs:0.00} ms";
            PingLossDisplay = $"{report.PacketLossPercent:0.0}%";
            PingStatusSummaryText =
                $"Alvo {report.TargetHost}: {report.PacketsReceived}/{report.PacketsSent} recebidos • Min {report.MinPingMs:0} ms / Máx {report.MaxPingMs:0} ms.";

            SetBanner($"Ping médio: {PingAverageDisplay} | Jitter: {PingJitterDisplay} | Perda: {PingLossDisplay}.", report.PacketLossPercent < 5.0);
        }
        finally
        {
            IsPingTestRunning = false;
        }
    }

    private async Task ExecuteSpeedAndStabilityTestAsync()
    {
        IsSpeedTestRunning = true;
        SpeedTestProgressPercent = 0;
        SpeedTestSummaryText = "Medindo throughput e estabilidade de fluxo em memória (User-Mode)...";
        SetBanner("Executando Teste de Velocidade e Estabilidade de Conexão...", ok: true);

        try
        {
            var progress = new Progress<double>(pct => SpeedTestProgressPercent = pct);
            ConnectionSpeedStabilityResult result = await _networkOptimizer.RunConnectionSpeedAndStabilityTestAsync(progress);

            if (result.Success)
            {
                SpeedDownloadDisplay = $"{result.DownloadMbps:0.0} Mbps";
                SpeedHandshakeDisplay = $"{result.TlsHandshakeMs:0} ms";
                SpeedStabilityDisplay = $"{result.StabilityPercent:0.0}%";
            }

            SpeedTestSummaryText = result.SummaryText;
            SetBanner(result.SummaryText, result.Success);
        }
        finally
        {
            IsSpeedTestRunning = false;
        }
    }

    #endregion

    private void SyncUiFromPreferences()
    {
        _suppressToggleCallbacks = true;
        try
        {
            PowerOptimized = _preferences.PowerOptimized;
            ServicesOptimized = _preferences.ServicesOptimized;
            NetworkDnsOptimized = _preferences.NetworkDnsOptimized;
            SelectedDnsPreset = SystemOptimizerService.DnsPresets.ContainsKey(_preferences.SelectedDnsPreset)
                ? _preferences.SelectedDnsPreset
                : "Cloudflare (1.1.1.1)";
            GraphicsIfeoOptimized = _preferences.GraphicsIfeoOptimized;
            GpuTurboEnabled = !_isIntegratedGpuOnly && _preferences.GpuTurboActive;

            KeepInBackgroundTray = _preferences.KeepInBackgroundTray;
            StartWithWindows = _preferences.StartWithWindows || StartupTaskManager.IsStartupTaskRegistered();

            AutoPurgeOnGameStart = _preferences.AutoPurgeOnGameStart;
            AutoPurgeOnRamThreshold = _preferences.AutoPurgeOnRamThreshold;
            RamPurgeThresholdPercent = Math.Clamp(_preferences.RamPurgeThresholdPercent, 65, 95);

            RamAllowlistProcesses.Clear();
            foreach (string allowExe in _preferences.RamAllowlistProcesses)
            {
                RamAllowlistProcesses.Add(allowExe);
            }

            ManagedExecutables.Clear();
            foreach (string exe in _preferences.TargetGameExecutables)
            {
                ManagedExecutables.Add(exe);
            }

            if (string.IsNullOrWhiteSpace(SelectedTurboGameExe) && ManagedExecutables.Count > 0)
            {
                SelectedTurboGameExe = ManagedExecutables[0];
            }
        }
        finally
        {
            _suppressToggleCallbacks = false;
        }

        TrayVisibilityChanged?.Invoke(KeepInBackgroundTray);
        NotifyModulesSummary();
    }

    private void UpdateBackupDisplay(FactoryBackupState backup)
    {
        BackupCreatedAtText = backup.CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
        OriginalPowerBackupText = string.IsNullOrWhiteSpace(backup.OriginalPowerSchemeName)
            ? "Equilibrado"
            : backup.OriginalPowerSchemeName;
        RestorePointStatusText = backup.RestorePointStatus;
        BackupHashShort = string.IsNullOrWhiteSpace(backup.IntegritySha256)
            ? "N/A"
            : $"SHA-256: {backup.IntegritySha256[..16]}...";
    }

    private void LoadExistingAuditLogs()
    {
        try
        {
            if (File.Exists(SecurityCompliance.SanitizedLogFilePath))
            {
                foreach (string line in File.ReadLines(SecurityCompliance.SanitizedLogFilePath).TakeLast(60))
                {
                    AuditLogs.Add(line);
                }
            }
        }
        catch
        {
            // Ignora falha de leitura inicial
        }
    }

    private void OnEntryLogged(string entry)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            AuditLogs.Add(entry);
            while (AuditLogs.Count > 100)
            {
                AuditLogs.RemoveAt(0);
            }
        });
    }

    private void NotifyModulesSummary()
    {
        OnPropertyChanged(nameof(ActiveModulesCount));
        OnPropertyChanged(nameof(ActiveModulesSummary));
        OnPropertyChanged(nameof(BentoBreakersCounterText));
        OnPropertyChanged(nameof(NetworkBentoBadgeText));
        OnPropertyChanged(nameof(OptimizationScore));
        OnPropertyChanged(nameof(OptimizationScoreDisplay));
        OnPropertyChanged(nameof(OptimizationStateText));
    }

    private void SetBanner(string message, bool ok)
    {
        StatusBannerText = message;
        IsStatusOk = ok;
    }

    public void Dispose()
    {
        _hardwareMonitor.Dispose();
        LocalLogger.EntryLogged -= OnEntryLogged;

        if (!_safetyWatchdog.IsWatchdogRunning)
        {
            _cpuBenchCts?.Cancel();
            _cpuBenchCts?.Dispose();

            _memoryAutomationService.Dispose();

            if (_turboMode.IsTurboActive)
            {
                _turboMode.RollbackAll(_detectedGpuVendorId, _isIntegratedGpuOnly);
            }

            if (_competitiveBoost.IsSessionActive)
            {
                _competitiveBoost.RollbackSession();
            }

            _turboMode.Dispose();
        }
    }
}
