using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using GMZOpt.Helpers;
using GMZOpt.Services;

namespace GMZOpt.ViewModels;

/// <summary>
/// ViewModel de um argumento de inicialização recomendado dentro do card de um jogo,
/// com cópia segura via Clipboard.SetText(...), feedback visual ("✓ Copiado!") e inserção rápida no card.
/// </summary>
public sealed class RecommendedLaunchArgItemViewModel : ObservableObject
{
    private readonly Action<string> _insertIntoCardCallback;
    private string _copyButtonText = "📋 Copiar";
    private bool _isCopiedFeedbackActive;
    private string _insertButtonText = "+ Usar no Card";

    public RecommendedLaunchArgItemViewModel(
        RecommendedLaunchArgumentInfo info,
        Action<string> insertIntoCardCallback)
    {
        CommandFlag = info.CommandFlag;
        ReasonText = info.ReasonText;
        CautionText = info.CautionText;
        _insertIntoCardCallback = insertIntoCardCallback;

        CopyFlagCommand = new RelayCommand(_ => ExecuteSafeCopy());
        InsertIntoCardCommand = new RelayCommand(_ => ExecuteInsertIntoCard());
    }

    public string CommandFlag { get; }
    public string ReasonText { get; }
    public string CautionText { get; }
    public bool HasCaution => !string.IsNullOrWhiteSpace(CautionText);

    public RelayCommand CopyFlagCommand { get; }
    public RelayCommand InsertIntoCardCommand { get; }

    public string CopyButtonText
    {
        get => _copyButtonText;
        set => SetProperty(ref _copyButtonText, value);
    }

    public bool IsCopiedFeedbackActive
    {
        get => _isCopiedFeedbackActive;
        set => SetProperty(ref _isCopiedFeedbackActive, value);
    }

    public string InsertButtonText
    {
        get => _insertButtonText;
        set => SetProperty(ref _insertButtonText, value);
    }

    private async void ExecuteSafeCopy()
    {
        bool copied = false;

        try
        {
            Clipboard.SetText(CommandFlag);
            copied = true;
        }
        catch (COMException)
        {
            // Caso outro processo esteja segurando momentaneamente a área de transferência do Windows
            try
            {
                await Task.Delay(60);
                Clipboard.SetDataObject(CommandFlag, copy: false);
                copied = true;
            }
            catch (Exception retryEx)
            {
                LocalLogger.Warn($"Aviso ao copiar argumento para a área de transferência: {retryEx.Message}");
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Aviso ao acessar Clipboard: {ex.Message}");
        }

        if (copied)
        {
            IsCopiedFeedbackActive = true;
            CopyButtonText = "✓ Copiado!";
            await Task.Delay(2000);
            CopyButtonText = "📋 Copiar";
            IsCopiedFeedbackActive = false;
        }
        else
        {
            CopyButtonText = "Ocupado";
            await Task.Delay(1500);
            CopyButtonText = "📋 Copiar";
        }
    }

    private async void ExecuteInsertIntoCard()
    {
        _insertIntoCardCallback(CommandFlag);
        InsertButtonText = "✓ Inserido!";
        await Task.Delay(1800);
        InsertButtonText = "+ Usar no Card";
    }
}

/// <summary>
/// ViewModel individual de cada card da Aba 4 (Jogos &amp; Presets), permitindo alternar em tempo real
/// entre "Preset Pronto" e "Personalizado", visualizar/copiar argumentos recomendados e acionar otimização.
/// </summary>
public sealed class GamePresetItemViewModel : ObservableObject
{
    private readonly Action _onChangedSaveCallback;
    private readonly Action<GamePresetItemViewModel> _onResetCuratedCallback;
    private double _systemRamGb;
    private bool _isGpuTurboAllowedOnHardware = true;
    private bool _isRecommendedArgsExpanded;

    public GamePresetItemViewModel(
        GamePresetProfile model,
        double systemRamGb,
        bool isGpuTurboAllowedOnHardware,
        Action onChangedSaveCallback,
        Action<GamePresetItemViewModel> onResetCuratedCallback)
    {
        Model = model;
        _systemRamGb = systemRamGb;
        _isGpuTurboAllowedOnHardware = isGpuTurboAllowedOnHardware;
        _onChangedSaveCallback = onChangedSaveCallback;
        _onResetCuratedCallback = onResetCuratedCallback;

        RecommendedArguments = new ObservableCollection<RecommendedLaunchArgItemViewModel>();
        ToggleRecommendedArgsCommand = new RelayCommand(_ => IsRecommendedArgsExpanded = !IsRecommendedArgsExpanded);

        RebuildRecommendedArguments();
    }

    public GamePresetProfile Model { get; }
    public ObservableCollection<RecommendedLaunchArgItemViewModel> RecommendedArguments { get; }
    public RelayCommand ToggleRecommendedArgsCommand { get; }

    public static IReadOnlyList<string> CpuLevelOptions { get; } = new[]
    {
        "0 • Base Clock Frio",
        "1 • Padrão Windows",
        "2 • Boost Máximo Competitivo"
    };

    public static IReadOnlyList<string> GpuTurboOptions { get; } = new[]
    {
        "Desativado (Off)",
        "GPU Turbo Leve",
        "GPU Turbo Ativo"
    };

    public string DisplayName => Model.DisplayName;
    public string ExecutableName => Model.ExecutableName;
    public string ArchetypeName => Model.ArchetypeName;
    public string LauncherBadge => string.IsNullOrWhiteSpace(Model.LauncherSource) ? "Jogo Local" : Model.LauncherSource;
    public bool IsBuiltIn => Model.IsBuiltIn;
    public bool CanRemoveCard => !Model.IsBuiltIn;
    public bool IsRustCard => GamePresetManager.IsRustExecutable(Model.ExecutableName);

    public bool IsRecommendedArgsExpanded
    {
        get => _isRecommendedArgsExpanded;
        set
        {
            if (SetProperty(ref _isRecommendedArgsExpanded, value))
            {
                OnPropertyChanged(nameof(RecommendedArgsToggleLabel));
            }
        }
    }

    public string RecommendedArgsToggleLabel => IsRecommendedArgsExpanded
        ? $"▾ Ocultar Argumentos Recomendados ({RecommendedArguments.Count})"
        : $"💡 Argumentos Recomendados ({RecommendedArguments.Count})";

    public bool IsInstalled
    {
        get => Model.IsInstalled;
        set
        {
            if (Model.IsInstalled != value)
            {
                Model.IsInstalled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(InstalledBadgeText));
            }
        }
    }

    public string InstalledBadgeText => Model.IsInstalled ? "INSTALADO" : "NÃO DETECTADO";

    public bool IsGpuTurboAllowedOnHardware => _isGpuTurboAllowedOnHardware && IsCustomMode;

    public bool IsCustomMode
    {
        get => Model.IsCustomMode;
        set
        {
            if (Model.IsCustomMode == value) return;

            Model.IsCustomMode = value;
            if (!value && Model.IsBuiltIn)
            {
                _onResetCuratedCallback(this);
            }

            RefreshAllProperties();
            _onChangedSaveCallback();
        }
    }

    public string ModeSwitchLabel => IsCustomMode ? "Modo: Personalizado" : "Modo: Preset Pronto";

    public int CpuBoostLevelIndex
    {
        get => Math.Clamp(Model.CpuBoostLevel, 0, 2);
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (Model.CpuBoostLevel != clamped)
            {
                Model.CpuBoostLevel = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummarySpecsText));
                _onChangedSaveCallback();
            }
        }
    }

    public bool Timer05Ms
    {
        get => Model.Timer05Ms;
        set
        {
            if (Model.Timer05Ms != value)
            {
                Model.Timer05Ms = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummarySpecsText));
                _onChangedSaveCallback();
            }
        }
    }

    public bool PauseServices
    {
        get => Model.PauseServices;
        set
        {
            if (Model.PauseServices != value)
            {
                Model.PauseServices = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummarySpecsText));
                _onChangedSaveCallback();
            }
        }
    }

    public int GpuTurboOptionIndex
    {
        get => !Model.GpuTurboEnabled ? 0 : (Model.GpuTurboIntensity == GpuTurboIntensity.Ativo ? 2 : 1);
        set
        {
            int idx = !_isGpuTurboAllowedOnHardware ? 0 : Math.Clamp(value, 0, 2);
            Model.GpuTurboEnabled = idx > 0;
            Model.GpuTurboIntensity = idx switch
            {
                2 => GpuTurboIntensity.Ativo,
                1 => GpuTurboIntensity.Leve,
                _ => GpuTurboIntensity.Off
            };
            OnPropertyChanged();
            OnPropertyChanged(nameof(SummarySpecsText));
            _onChangedSaveCallback();
        }
    }

    public bool KeepShaderCacheIntact
    {
        get => Model.KeepShaderCacheIntact;
        set
        {
            if (Model.KeepShaderCacheIntact != value)
            {
                Model.KeepShaderCacheIntact = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasShaderProtectionBadge));
                OnPropertyChanged(nameof(SummarySpecsText));
                _onChangedSaveCallback();
            }
        }
    }

    public bool HasShaderProtectionBadge => Model.KeepShaderCacheIntact;

    public bool PurgeStandbyListBeforeLaunch
    {
        get => Model.PurgeStandbyListBeforeLaunch;
        set
        {
            if (Model.PurgeStandbyListBeforeLaunch != value)
            {
                Model.PurgeStandbyListBeforeLaunch = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummarySpecsText));
                _onChangedSaveCallback();
            }
        }
    }

    public bool EnableRustAntiStutter
    {
        get => Model.EnableRustAntiStutter;
        set
        {
            if (Model.EnableRustAntiStutter != value)
            {
                Model.EnableRustAntiStutter = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RustAntiStutterPreviewText));
                _onChangedSaveCallback();
            }
        }
    }

    public string CustomLaunchArguments
    {
        get => Model.CustomLaunchArguments;
        set
        {
            string clean = GamePresetManager.SanitizeLaunchArguments(value);
            if (Model.CustomLaunchArguments != clean)
            {
                Model.CustomLaunchArguments = clean;
                OnPropertyChanged();
                _onChangedSaveCallback();
            }
        }
    }

    public string SummarySpecsText
    {
        get
        {
            string cpuTag = Model.CpuBoostLevel switch
            {
                0 => "CPU Base Frio (0)",
                1 => "CPU Padrão (1)",
                _ => "CPU Boost Max (2)"
            };

            string timerTag = Model.Timer05Ms ? "Timer 0.5ms" : "Timer Padrão";
            string svcTag = Model.PauseServices ? "Pausar Serviços" : "Serviços Padrão";

            string gpuTag;
            if (!_isGpuTurboAllowedOnHardware)
            {
                gpuTag = "GPU Turbo Off (Integrada)";
            }
            else if (!Model.GpuTurboEnabled || Model.GpuTurboIntensity == GpuTurboIntensity.Off)
            {
                gpuTag = "GPU Turbo: Off";
            }
            else
            {
                gpuTag = Model.GpuTurboIntensity == GpuTurboIntensity.Ativo
                    ? "GPU Turbo Ativo"
                    : "GPU Turbo Leve";
            }

            string extra = Model.PurgeStandbyListBeforeLaunch ? " • Standby Purge Pré-Jogo" : string.Empty;
            return $"{cpuTag} • {timerTag} • {svcTag} • {gpuTag}{extra}";
        }
    }

    public string RustAntiStutterPreviewText
    {
        get
        {
            if (!IsRustCard) return string.Empty;
            string gcFlags = GamePresetManager.ComputeRustGcArguments(_systemRamGb);
            string gcDesc = string.IsNullOrEmpty(gcFlags)
                ? "RAM < 16 GB (Buffer GC padrão mantido)"
                : $"Injeção automática: {gcFlags}";

            return $"🛡️ Módulo Rust Anti-Stutter (EAC Safe): {gcDesc} • Purge Standby List (NtSetSystemInformation) apenas antes do jogo • Sem ProcessorAffinity.";
        }
    }

    public void AppendRecommendedFlagToCard(string flagToInsert)
    {
        if (string.IsNullOrWhiteSpace(flagToInsert)) return;

        if (!IsCustomMode)
        {
            IsCustomMode = true;
        }

        string current = CustomLaunchArguments.Trim();
        if (!current.Contains(flagToInsert, StringComparison.OrdinalIgnoreCase))
        {
            CustomLaunchArguments = string.IsNullOrEmpty(current)
                ? flagToInsert
                : $"{current} {flagToInsert}";
        }
    }

    public void UpdateHardwareContext(double systemRamGb, bool isGpuTurboAllowed)
    {
        bool ramChanged = Math.Abs(_systemRamGb - systemRamGb) > 0.5;
        _systemRamGb = systemRamGb;
        _isGpuTurboAllowedOnHardware = isGpuTurboAllowed;

        if (ramChanged)
        {
            RebuildRecommendedArguments();
        }

        RefreshAllProperties();
    }

    private void RebuildRecommendedArguments()
    {
        RecommendedArguments.Clear();
        IReadOnlyList<RecommendedLaunchArgumentInfo> items =
            GamePresetManager.GetRecommendedLaunchArguments(Model.ExecutableName, _systemRamGb);

        foreach (RecommendedLaunchArgumentInfo info in items)
        {
            RecommendedArguments.Add(new RecommendedLaunchArgItemViewModel(info, AppendRecommendedFlagToCard));
        }

        OnPropertyChanged(nameof(RecommendedArgsToggleLabel));
    }

    public void RefreshAllProperties()
    {
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(InstalledBadgeText));
        OnPropertyChanged(nameof(LauncherBadge));
        OnPropertyChanged(nameof(IsCustomMode));
        OnPropertyChanged(nameof(ModeSwitchLabel));
        OnPropertyChanged(nameof(IsGpuTurboAllowedOnHardware));
        OnPropertyChanged(nameof(CpuBoostLevelIndex));
        OnPropertyChanged(nameof(Timer05Ms));
        OnPropertyChanged(nameof(PauseServices));
        OnPropertyChanged(nameof(GpuTurboOptionIndex));
        OnPropertyChanged(nameof(KeepShaderCacheIntact));
        OnPropertyChanged(nameof(HasShaderProtectionBadge));
        OnPropertyChanged(nameof(PurgeStandbyListBeforeLaunch));
        OnPropertyChanged(nameof(EnableRustAntiStutter));
        OnPropertyChanged(nameof(CustomLaunchArguments));
        OnPropertyChanged(nameof(SummarySpecsText));
        OnPropertyChanged(nameof(RustAntiStutterPreviewText));
        OnPropertyChanged(nameof(RecommendedArgsToggleLabel));
    }
}
