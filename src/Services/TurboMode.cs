using System.IO;
using System.Runtime.InteropServices;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

public enum CpuBoostLevel
{
    /// <summary>Nível 0: Base Clock Frio (PERFBOOSTMODE = 0, Core Parking moderado)</summary>
    BaseClockCool = 0,

    /// <summary>Nível 1: Padrão Windows (Agendamento original equilibrado)</summary>
    WindowsDefault = 1,

    /// <summary>Nível 2: Boost Máximo Competitivo (PERFBOOSTMODE = 4 e CPMINCORES = 100%)</summary>
    MaxCompetitiveBoost = 2
}

/// <summary>
/// Controle de Boost CPU &amp; GPU (/src/Core/TurboMode.cs) conectado à Aba 3 (Modo Turbo):
/// - Rótulo dinâmico "AMD Precision Boost (PBO)" ou "Intel Turbo Boost".
/// - Alternância em 3 níveis de PERFBOOSTMODE e CPMINCORES (Core Parking) via powrprof.dll.
/// - Controle User-Mode de GPU dedicada via APIs oficiais (NVAPI nvapi64.dll ou AMD ADLX/ADL amdadlx64.dll / atiadlxx.dll)
///   para Power Limit destravado, curva/rotação mínima de ventoinha em 75% (opcional), leitura térmica da GPU
///   e emergência de ventoinha a 100% no Kill-Switch Térmico.
/// </summary>
public sealed class TurboMode : IDisposable
{
    private readonly object _sync = new();

    private bool _baselineCaptured;
    private Guid _baselineSchemeGuid;
    private uint _baselinePerfBoostAc = 2;
    private uint _baselinePerfBoostDc = 2;
    private uint _baselineMinCoresAc = 50;
    private uint _baselineMinCoresDc = 50;

    private readonly OfficialGpuApiBridge _gpuBridge = new();
    private bool _disposed;

    public CpuBoostLevel CurrentCpuLevel { get; private set; } = CpuBoostLevel.WindowsDefault;
    public bool IsGpuPowerUnlocked { get; private set; }
    public bool IsGpuFan75Active { get; private set; }
    public bool IsTurboActive =>
        CurrentCpuLevel == CpuBoostLevel.MaxCompetitiveBoost || IsGpuPowerUnlocked || IsGpuFan75Active;

    /// <summary>
    /// Retorna o rótulo dinâmico oficial conforme o fabricante da CPU detectado pelo HardwareScanner.
    /// </summary>
    public static string GetDynamicCpuBoostLabel(string? cpuVendor)
    {
        if (string.Equals(cpuVendor, "AMD", StringComparison.OrdinalIgnoreCase))
        {
            return "AMD Precision Boost (PBO)";
        }

        if (string.Equals(cpuVendor, "Intel", StringComparison.OrdinalIgnoreCase))
        {
            return "Intel Turbo Boost";
        }

        return "Intel Turbo Boost / AMD PBO";
    }

    public string DetectOfficialGpuSdkStatus(uint vendorId, bool isIntegratedOnly)
    {
        if (isIntegratedOnly)
        {
            return "Desabilitado (Apenas GPU Integrada)";
        }

        return _gpuBridge.ProbeSdkStatus(vendorId);
    }

    /// <summary>
    /// Consulta a temperatura atual da GPU dedicada (°C) via NVAPI ou ADLX/ADL em User-Mode.
    /// Retorna null se apenas integrada ou se o driver não reportar sensor.
    /// </summary>
    public double? QueryDedicatedGpuTemperatureCelsius(uint vendorId, bool isIntegratedOnly)
    {
        if (isIntegratedOnly)
        {
            return null;
        }

        return _gpuBridge.TryReadGpuTemperatureCelsius(vendorId);
    }

    /// <summary>
    /// Consulta simultaneamente temperatura (°C) e uso do núcleo (%) da GPU via APIs nativas do driver
    /// (NVAPI nvapi64.dll para NVIDIA e ADLX/ADL2 amdadlx64.dll / atiadlxx.dll para AMD).
    /// </summary>
    public GpuDriverTelemetry QueryNativeDriverGpuTelemetry(uint vendorId, bool isIntegratedOnly)
    {
        if (isIntegratedOnly && vendorId != HardwareScanner.VendorAmd && vendorId != HardwareScanner.VendorNvidia)
        {
            return new GpuDriverTelemetry(null, null, string.Empty);
        }

        double? temp = _gpuBridge.TryReadGpuTemperatureCelsius(vendorId);
        uint? load = _gpuBridge.TryReadGpuCoreUsagePercent(vendorId);
        string src = vendorId == HardwareScanner.VendorNvidia
            ? "NVAPI"
            : (vendorId == HardwareScanner.VendorAmd ? "ADLX" : string.Empty);

        return new GpuDriverTelemetry(temp, load, (temp.HasValue || load.HasValue) ? src : string.Empty);
    }

    /// <summary>
    /// Aplica o nível de Boost de CPU (0, 1 ou 2) via powrprof.dll e, opcionalmente,
    /// Power Limit destravado e ventoinha mínima em 75% na GPU dedicada via NVAPI / ADLX.
    /// </summary>
    public async Task<TurboApplyResult> ApplyConfigurationAsync(
        CpuBoostLevel cpuLevel,
        uint gpuVendorId,
        bool isIntegratedGpuOnly,
        bool unlockGpuPowerLimit,
        bool applyGpuFanMin75)
    {
        return await Task.Run(() =>
        {
            var messages = new List<string>();
            bool cpuOk;

            lock (_sync)
            {
                EnsureBaselineCaptured();

                // 1. CPU: PERFBOOSTMODE e CPMINCORES via powrprof.dll
                cpuOk = ApplyCpuBoostLevelInternal(cpuLevel);
                CurrentCpuLevel = cpuLevel;

                messages.Add(cpuLevel switch
                {
                    CpuBoostLevel.BaseClockCool =>
                        "CPU Nível 0 aplicado: Base Clock Frio (PERFBOOSTMODE=0).",
                    CpuBoostLevel.WindowsDefault =>
                        "CPU Nível 1 aplicado: Padrão Windows restaurado.",
                    CpuBoostLevel.MaxCompetitiveBoost =>
                        "CPU Nível 2 aplicado: Boost Máximo Competitivo (PERFBOOSTMODE=4, CPMINCORES=100%).",
                    _ => "Configuração de CPU atualizada."
                });

                // 2. GPU Dedicada: Power Limit & Ventoinha 75% (NVAPI / ADLX)
                if (isIntegratedGpuOnly)
                {
                    IsGpuPowerUnlocked = false;
                    IsGpuFan75Active = false;
                    if (unlockGpuPowerLimit || applyGpuFanMin75)
                    {
                        messages.Add("Controles de GPU ignorados automaticamente (apenas GPU integrada).");
                    }
                }
                else
                {
                    if (unlockGpuPowerLimit)
                    {
                        bool pwrOk = _gpuBridge.TrySetMaxSafePowerLimit(gpuVendorId, enableMax: true, out string pwrNote);
                        IsGpuPowerUnlocked = pwrOk;
                        messages.Add(pwrNote);
                    }
                    else if (IsGpuPowerUnlocked)
                    {
                        _ = _gpuBridge.TrySetMaxSafePowerLimit(gpuVendorId, enableMax: false, out _);
                        IsGpuPowerUnlocked = false;
                    }

                    if (applyGpuFanMin75)
                    {
                        bool fanOk = _gpuBridge.TrySetManualFanPercent(gpuVendorId, 75, out string fanNote);
                        IsGpuFan75Active = fanOk;
                        messages.Add(fanNote);
                    }
                    else if (IsGpuFan75Active)
                    {
                        _ = _gpuBridge.TryRestoreAutoFan(gpuVendorId);
                        IsGpuFan75Active = false;
                    }
                }
            }

            string combined = string.Join(" ", messages);
            LocalLogger.Info($"TurboMode configurado: {combined}");
            return new TurboApplyResult(cpuOk, combined);
        });
    }

    /// <summary>
    /// Acionado pelo Kill-Switch Térmico (CPU &gt;= 85°C ou GPU &gt;= 83°C):
    /// Desativa imediatamente o Modo Turbo, zera limites/offsets e coloca ventoinhas em 100%.
    /// </summary>
    public void ActivateThermalEmergencyCutoff(uint gpuVendorId, bool isIntegratedGpuOnly)
    {
        lock (_sync)
        {
            EnsureBaselineCaptured();

            // Reduz imediatamente a CPU para Nível 0 (Base Clock Frio: PERFBOOSTMODE = 0) para cortar dissipação térmica
            _ = ApplyCpuBoostLevelInternal(CpuBoostLevel.BaseClockCool);
            CurrentCpuLevel = CpuBoostLevel.BaseClockCool;

            if (!isIntegratedGpuOnly)
            {
                // Zera Power Limit extra de volta ao padrão 100% da VBIOS
                _ = _gpuBridge.TrySetMaxSafePowerLimit(gpuVendorId, enableMax: false, out _);
                IsGpuPowerUnlocked = false;

                // Coloca ventoinhas da GPU em 100%
                _ = _gpuBridge.TrySetManualFanPercent(gpuVendorId, 100, out string fanNote);
                IsGpuFan75Active = false;
                LocalLogger.Warn($"KILL-SWITCH TÉRMICO: Turbo desativado, offsets zerados e ventoinhas a 100% ({fanNote}).");
            }
            else
            {
                LocalLogger.Warn("KILL-SWITCH TÉRMICO: CPU reduzida imediatamente para Base Clock Frio (PERFBOOSTMODE=0).");
            }
        }
    }

    /// <summary>
    /// Retorna a curva de ventoinha para o controle automático do firmware após os 30s de resfriamento de emergência.
    /// </summary>
    public void EndThermalEmergencyFanBoost(uint gpuVendorId, bool isIntegratedGpuOnly)
    {
        if (isIntegratedGpuOnly) return;

        lock (_sync)
        {
            _ = _gpuBridge.TryRestoreAutoFan(gpuVendorId);
            LocalLogger.Info("Kill-Switch Térmico: período de 30s a 100% concluído; ventoinha retornada ao modo Automático.");
        }
    }

    /// <summary>
    /// Reverte CPU (PERFBOOSTMODE, CPMINCORES, Plano de Energia) e GPU (Power Limit 100% + Ventoinha Automática).
    /// </summary>
    public void RollbackAll(uint gpuVendorId, bool isIntegratedGpuOnly)
    {
        lock (_sync)
        {
            if (_baselineCaptured)
            {
                _ = NativeUserModeInterop.WriteProcessorPowerSetting(
                    _baselineSchemeGuid,
                    NativeUserModeInterop.PowerSettingPerfBoostMode,
                    _baselinePerfBoostAc,
                    _baselinePerfBoostDc);

                _ = NativeUserModeInterop.WriteProcessorPowerSetting(
                    _baselineSchemeGuid,
                    NativeUserModeInterop.PowerSettingCoreParkingMinCores,
                    _baselineMinCoresAc,
                    _baselineMinCoresDc);

                _ = NativeUserModeInterop.SetActivePowerScheme(_baselineSchemeGuid);
            }

            CurrentCpuLevel = CpuBoostLevel.WindowsDefault;

            if (!isIntegratedGpuOnly)
            {
                if (IsGpuPowerUnlocked)
                {
                    _ = _gpuBridge.TrySetMaxSafePowerLimit(gpuVendorId, enableMax: false, out _);
                    IsGpuPowerUnlocked = false;
                }

                _ = _gpuBridge.TryRestoreAutoFan(gpuVendorId);
                IsGpuFan75Active = false;
            }

            LocalLogger.Info("TurboMode: Auto-Rollback de CPU e GPU concluído.");
        }
    }

    private void EnsureBaselineCaptured()
    {
        if (_baselineCaptured) return;

        (Guid activeScheme, _) = NativeUserModeInterop.GetActivePowerScheme();
        _baselineSchemeGuid = activeScheme;

        var boost = NativeUserModeInterop.ReadProcessorPowerSetting(
            activeScheme,
            NativeUserModeInterop.PowerSettingPerfBoostMode,
            defaultFallback: 2);

        var parking = NativeUserModeInterop.ReadProcessorPowerSetting(
            activeScheme,
            NativeUserModeInterop.PowerSettingCoreParkingMinCores,
            defaultFallback: 50);

        _baselinePerfBoostAc = boost.AcValue;
        _baselinePerfBoostDc = boost.DcValue;
        _baselineMinCoresAc = parking.AcValue;
        _baselineMinCoresDc = parking.DcValue;
        _baselineCaptured = true;
    }

    private bool ApplyCpuBoostLevelInternal(CpuBoostLevel level)
    {
        (Guid currentScheme, _) = NativeUserModeInterop.GetActivePowerScheme();
        Guid targetScheme = currentScheme;

        uint boostVal;
        uint minCoresVal;

        switch (level)
        {
            case CpuBoostLevel.BaseClockCool:
                // Nível 0: PERFBOOSTMODE = 0 (Disabled / Base Clock Frio), CPMINCORES = 20%
                boostVal = 0;
                minCoresVal = 20;
                break;

            case CpuBoostLevel.MaxCompetitiveBoost:
                // Nível 2: PERFBOOSTMODE = 4 (Efficient Aggressive) e CPMINCORES = 100% (Zero Core Parking)
                if (NativeUserModeInterop.SetActivePowerScheme(NativeUserModeInterop.PowerSchemeHighPerformance))
                {
                    targetScheme = NativeUserModeInterop.PowerSchemeHighPerformance;
                }
                boostVal = 4;
                minCoresVal = 100;
                break;

            default:
                // Nível 1: Padrão Windows (Baseline capturado)
                targetScheme = _baselineCaptured ? _baselineSchemeGuid : currentScheme;
                _ = NativeUserModeInterop.SetActivePowerScheme(targetScheme);
                bool bOk = NativeUserModeInterop.WriteProcessorPowerSetting(
                    targetScheme,
                    NativeUserModeInterop.PowerSettingPerfBoostMode,
                    _baselinePerfBoostAc,
                    _baselinePerfBoostDc);
                bool pOk = NativeUserModeInterop.WriteProcessorPowerSetting(
                    targetScheme,
                    NativeUserModeInterop.PowerSettingCoreParkingMinCores,
                    _baselineMinCoresAc,
                    _baselineMinCoresDc);
                return bOk && pOk;
        }

        bool ok1 = NativeUserModeInterop.WriteProcessorPowerSetting(
            targetScheme,
            NativeUserModeInterop.PowerSettingPerfBoostMode,
            boostVal,
            boostVal);

        bool ok2 = NativeUserModeInterop.WriteProcessorPowerSetting(
            targetScheme,
            NativeUserModeInterop.PowerSettingCoreParkingMinCores,
            minCoresVal,
            minCoresVal);

        return ok1 && ok2;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _gpuBridge.Dispose();
        _disposed = true;
    }

    /// <summary>
    /// Ponte dinâmica User-Mode para as DLLs oficiais de driver já instaladas no sistema:
    /// - NVIDIA NVAPI (nvapi64.dll)
    /// - AMD ADLX / ADL2 (amdadlx64.dll / atiadlxx.dll)
    /// Nenhum driver .sys de kernel é instalado ou carregado.
    /// </summary>
    private sealed class OfficialGpuApiBridge : IDisposable
    {
        // IDs oficiais de interface do NVAPI (nvapi_QueryInterface)
        private const uint NvIdInitialize = 0x0150E828;
        private const uint NvIdEnumPhysicalGpus = 0xE5AC921F;
        private const uint NvIdGetThermalSettings = 0xE3640A56;
        private const uint NvIdGetDynamicPstatesInfoEx = 0x60DED2ED;
        private const uint NvIdClientPowerPoliciesGetInfo = 0x34206D86;
        private const uint NvIdClientPowerPoliciesSetStatus = 0xAD95F5ED;
        private const uint NvIdSetCoolerLevels = 0x891FA0AE;

        private IntPtr _nvApiModule;
        private IntPtr _nvPrimaryGpuHandle;
        private bool _nvInitialized;
        private NvQueryInterfaceDelegate? _nvQuery;
        private uint _nvDefaultPowerMilliPercent = 100000;
        private uint _nvMaxPowerMilliPercent = 100000;

        private IntPtr _adlxModule;
        private IntPtr _adlModule;
        private IntPtr _adlContext;
        private bool _amdInitialized;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr NvQueryInterfaceDelegate(uint interfaceId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvInitializeDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvEnumPhysicalGpusDelegate([Out] IntPtr[] handles, out int count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvGetThermalSettingsDelegate(IntPtr gpuHandle, uint sensorIndex, ref NvGpuThermalSettingsV2 settings);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvGetDynamicPstatesInfoExDelegate(IntPtr gpuHandle, ref NvDynamicPstatesInfoExV1 pstatesInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvPowerGetInfoDelegate(IntPtr gpuHandle, ref NvPowerPoliciesInfoV1 info);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvPowerSetStatusDelegate(IntPtr gpuHandle, ref NvPowerPoliciesStatusV1 status);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvSetCoolerLevelsDelegate(IntPtr gpuHandle, uint coolerIndex, ref NvSetCoolerLevelsV1 levels);

        // AMD ADL2 User-Mode Delegates (atiadlxx.dll)
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr AdlMainMallocCallback(int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2MainControlCreateDelegate(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2MainControlDestroyDelegate(IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2Overdrive5TempGetDelegate(IntPtr context, int adapterIndex, int thermalControllerIndex, ref AdlTemperature temp);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2OverdriveNTempGetDelegate(IntPtr context, int adapterIndex, int temperatureType, out int tempValue);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2Overdrive5CurrentActivityGetDelegate(IntPtr context, int adapterIndex, ref AdlPmActivity activity);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2Overdrive5FanSpeedSetDelegate(IntPtr context, int adapterIndex, int thermalControllerIndex, ref AdlFanSpeedValue fanValue);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2Overdrive5FanToDefaultDelegate(IntPtr context, int adapterIndex, int thermalControllerIndex);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2OverdriveNPowerLimitGetDelegate(IntPtr context, int adapterIndex, out int maxPowerAdjust, out int minPowerAdjust, out int currentPower);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2OverdriveNPowerLimitSetDelegate(IntPtr context, int adapterIndex, int targetPowerAdjust);

        private static readonly AdlMainMallocCallback AdlAllocPin = size => Marshal.AllocHGlobal(Math.Max(16, size));

#pragma warning disable CS0649
        [StructLayout(LayoutKind.Sequential)]
        private struct NvThermalSensorEntry
        {
            public int Controller;
            public int DefaultMinTemp;
            public int DefaultMaxTemp;
            public int CurrentTemp;
            public uint Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvGpuThermalSettingsV2
        {
            public uint Version;
            public uint Count;
            public NvThermalSensorEntry Sensor0;
            public NvThermalSensorEntry Sensor1;
            public NvThermalSensorEntry Sensor2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvPowerPolicyInfoEntry
        {
            public uint PState;
            public uint MinPower;
            public uint DefPower;
            public uint MaxPower;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvPowerPoliciesInfoV1
        {
            public uint Version;
            public byte Valid;
            public byte Count;
            public ushort Reserved;
            public NvPowerPolicyInfoEntry Entry0;
            public NvPowerPolicyInfoEntry Entry1;
            public NvPowerPolicyInfoEntry Entry2;
            public NvPowerPolicyInfoEntry Entry3;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvPowerPolicyStatusEntry
        {
            public uint PState;
            public uint Power;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvPowerPoliciesStatusV1
        {
            public uint Version;
            public uint Count;
            public NvPowerPolicyStatusEntry Entry0;
            public NvPowerPolicyStatusEntry Entry1;
            public NvPowerPolicyStatusEntry Entry2;
            public NvPowerPolicyStatusEntry Entry3;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvCoolerLevelEntry
        {
            public uint CurrentLevel;
            public uint CurrentPolicy;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvSetCoolerLevelsV1
        {
            public uint Version;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 20)]
            public NvCoolerLevelEntry[] Levels;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlTemperature
        {
            public int Size;
            public int TemperatureMilliCelsius;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvDynamicPstateDomainEntry
        {
            public uint IsPresent;
            public uint Percentage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvDynamicPstatesInfoExV1
        {
            public uint Version;
            public uint Flags;
            public NvDynamicPstateDomainEntry Domain0; // GPU Core
            public NvDynamicPstateDomainEntry Domain1; // Frame Buffer
            public NvDynamicPstateDomainEntry Domain2; // Video Engine
            public NvDynamicPstateDomainEntry Domain3; // Bus Interface
            public NvDynamicPstateDomainEntry Domain4;
            public NvDynamicPstateDomainEntry Domain5;
            public NvDynamicPstateDomainEntry Domain6;
            public NvDynamicPstateDomainEntry Domain7;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlPmActivity
        {
            public int Size;
            public int EngineClock;
            public int MemoryClock;
            public int Vddc;
            public int ActivityPercent;
            public int CurrentPerformanceLevel;
            public int CurrentBusSpeed;
            public int CurrentBusLanes;
            public int MaximumBusLanes;
            public int Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlFanSpeedValue
        {
            public int Size;
            public int SpeedType; // 1 = ADL_DL_FANCTRL_SPEED_TYPE_PERCENT
            public int FanSpeed;
            public int Flags;     // 1 = ADL_DL_FANCTRL_FLAG_USER_DEFINED_SPEED
        }
#pragma warning restore CS0649

        public string ProbeSdkStatus(uint vendorId)
        {
            if (vendorId == HardwareScanner.VendorNvidia)
            {
                return EnsureNvApiInitialized()
                    ? "NVAPI Oficial Conectada (nvapi64.dll User-Mode)"
                    : "Driver NVIDIA detectado (NVAPI em modo somente leitura)";
            }

            if (vendorId == HardwareScanner.VendorAmd)
            {
                bool hasAdlx = EnsureAmdInitialized(out bool adlxPresent);
                if (hasAdlx)
                {
                    return adlxPresent
                        ? "AMD ADLX / ADL Oficial Conectada (amdadlx64.dll User-Mode)"
                        : "AMD ADL2 Oficial Conectada (atiadlxx.dll User-Mode)";
                }

                return "Driver AMD detectado (ADLX não disponível neste perfil)";
            }

            return "GPU Dedicada (Controle de VBIOS Gerenciado pelo Firmware)";
        }

        public double? TryReadGpuTemperatureCelsius(uint vendorId)
        {
            try
            {
                if (vendorId == HardwareScanner.VendorNvidia && EnsureNvApiInitialized())
                {
                    var fn = GetNvDelegate<NvGetThermalSettingsDelegate>(NvIdGetThermalSettings);
                    if (fn is not null)
                    {
                        var settings = new NvGpuThermalSettingsV2
                        {
                            Version = (uint)(Marshal.SizeOf<NvGpuThermalSettingsV2>() | (2 << 16))
                        };

                        if (fn(_nvPrimaryGpuHandle, 0, ref settings) == 0 && settings.Count > 0)
                        {
                            int temp = settings.Sensor0.CurrentTemp;
                            if (temp is >= 10 and <= 125)
                            {
                                return temp;
                            }
                        }
                    }
                }
                else if (vendorId == HardwareScanner.VendorAmd && EnsureAmdInitialized(out _) && _adlModule != IntPtr.Zero)
                {
                    if (NativeLibrary.TryGetExport(_adlModule, "ADL2_Overdrive5_Temperature_Get", out IntPtr fnPtr))
                    {
                        var fn = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive5TempGetDelegate>(fnPtr);
                        var temp = new AdlTemperature { Size = Marshal.SizeOf<AdlTemperature>() };
                        if (fn(_adlContext, 0, 0, ref temp) == 0)
                        {
                            double celsius = temp.TemperatureMilliCelsius / 1000.0;
                            if (celsius is >= 10.0 and <= 125.0)
                            {
                                return Math.Round(celsius, 0);
                            }
                        }
                    }

                    if (NativeLibrary.TryGetExport(_adlModule, "ADL2_OverdriveN_Temperature_Get", out IntPtr odnTempPtr))
                    {
                        var odnFn = Marshal.GetDelegateForFunctionPointer<Adl2OverdriveNTempGetDelegate>(odnTempPtr);
                        if (odnFn(_adlContext, 0, 1, out int rawTemp) == 0 && rawTemp > 0)
                        {
                            double celsius = rawTemp > 250 ? rawTemp / 1000.0 : rawTemp;
                            if (celsius is >= 10.0 and <= 125.0)
                            {
                                return Math.Round(celsius, 0);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignora leitura indisponível sem quebrar o watchdog
            }

            return null;
        }

        public uint? TryReadGpuCoreUsagePercent(uint vendorId)
        {
            try
            {
                if (vendorId == HardwareScanner.VendorNvidia && EnsureNvApiInitialized())
                {
                    var fn = GetNvDelegate<NvGetDynamicPstatesInfoExDelegate>(NvIdGetDynamicPstatesInfoEx);
                    if (fn is not null)
                    {
                        var pstates = new NvDynamicPstatesInfoExV1
                        {
                            Version = (uint)(Marshal.SizeOf<NvDynamicPstatesInfoExV1>() | (1 << 16))
                        };

                        if (fn(_nvPrimaryGpuHandle, ref pstates) == 0 &&
                            pstates.Domain0.IsPresent != 0 &&
                            pstates.Domain0.Percentage <= 100)
                        {
                            return pstates.Domain0.Percentage;
                        }
                    }
                }
                else if (vendorId == HardwareScanner.VendorAmd && EnsureAmdInitialized(out _) && _adlModule != IntPtr.Zero)
                {
                    if (NativeLibrary.TryGetExport(_adlModule, "ADL2_Overdrive5_CurrentActivity_Get", out IntPtr actPtr))
                    {
                        var actFn = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive5CurrentActivityGetDelegate>(actPtr);
                        var activity = new AdlPmActivity { Size = Marshal.SizeOf<AdlPmActivity>() };
                        if (actFn(_adlContext, 0, ref activity) == 0 && activity.ActivityPercent is >= 0 and <= 100)
                        {
                            return (uint)activity.ActivityPercent;
                        }
                    }
                }
            }
            catch
            {
                // Fallback delegado ao LibreHardwareMonitorLib
            }

            return null;
        }

        public bool TrySetMaxSafePowerLimit(uint vendorId, bool enableMax, out string statusNote)
        {
            try
            {
                if (vendorId == HardwareScanner.VendorNvidia && EnsureNvApiInitialized())
                {
                    var getInfo = GetNvDelegate<NvPowerGetInfoDelegate>(NvIdClientPowerPoliciesGetInfo);
                    var setStatus = GetNvDelegate<NvPowerSetStatusDelegate>(NvIdClientPowerPoliciesSetStatus);

                    if (getInfo is not null && setStatus is not null)
                    {
                        var info = new NvPowerPoliciesInfoV1
                        {
                            Version = (uint)(Marshal.SizeOf<NvPowerPoliciesInfoV1>() | (1 << 16))
                        };

                        if (getInfo(_nvPrimaryGpuHandle, ref info) == 0 &&
                            info.Count > 0 &&
                            info.Entry0.DefPower >= 50000 &&
                            info.Entry0.MaxPower >= info.Entry0.DefPower &&
                            info.Entry0.MaxPower <= 150000)
                        {
                            _nvDefaultPowerMilliPercent = info.Entry0.DefPower;
                            _nvMaxPowerMilliPercent = info.Entry0.MaxPower;

                            uint targetPower = enableMax ? _nvMaxPowerMilliPercent : _nvDefaultPowerMilliPercent;
                            var status = new NvPowerPoliciesStatusV1
                            {
                                Version = (uint)(Marshal.SizeOf<NvPowerPoliciesStatusV1>() | (1 << 16)),
                                Count = 1,
                                Entry0 = new NvPowerPolicyStatusEntry
                                {
                                    PState = info.Entry0.PState,
                                    Power = targetPower
                                }
                            };

                            if (setStatus(_nvPrimaryGpuHandle, ref status) == 0)
                            {
                                double pct = Math.Round(targetPower / 1000.0, 0);
                                statusNote = $"NVAPI Power Limit ajustado para {pct:0}%.";
                                return true;
                            }
                        }
                    }

                    statusNote = "NVAPI: Power Limit bloqueado pela VBIOS desta GPU (comum em notebooks).";
                    return false;
                }

                if (vendorId == HardwareScanner.VendorAmd && EnsureAmdInitialized(out _) && _adlModule != IntPtr.Zero)
                {
                    if (NativeLibrary.TryGetExport(_adlModule, "ADL2_OverdriveN_PowerLimit_Get", out IntPtr getPtr) &&
                        NativeLibrary.TryGetExport(_adlModule, "ADL2_OverdriveN_PowerLimit_Set", out IntPtr setPtr))
                    {
                        var getFn = Marshal.GetDelegateForFunctionPointer<Adl2OverdriveNPowerLimitGetDelegate>(getPtr);
                        var setFn = Marshal.GetDelegateForFunctionPointer<Adl2OverdriveNPowerLimitSetDelegate>(setPtr);

                        if (getFn(_adlContext, 0, out int maxAdjust, out _, out _) == 0 && maxAdjust >= 0 && maxAdjust <= 50)
                        {
                            int target = enableMax ? maxAdjust : 0;
                            if (setFn(_adlContext, 0, target) == 0)
                            {
                                statusNote = enableMax
                                    ? $"AMD ADLX/ODN Power Limit destravado (+{target}%)."
                                    : "AMD Power Limit restaurado (0%).";
                                return true;
                            }
                        }
                    }

                    statusNote = "AMD ADLX: Power Limit gerenciado automaticamente pelo firmware.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                LocalLogger.Warn($"Aviso ao ajustar Power Limit da GPU: {ex.Message}");
            }

            statusNote = "Power Limit mantido no padrão seguro da VBIOS.";
            return false;
        }

        public bool TrySetManualFanPercent(uint vendorId, int percent, out string statusNote)
        {
            int clamped = Math.Clamp(percent, 30, 100);
            try
            {
                if (vendorId == HardwareScanner.VendorNvidia && EnsureNvApiInitialized())
                {
                    var setCooler = GetNvDelegate<NvSetCoolerLevelsDelegate>(NvIdSetCoolerLevels);
                    if (setCooler is not null)
                    {
                        var entries = new NvCoolerLevelEntry[20];
                        entries[0] = new NvCoolerLevelEntry
                        {
                            CurrentLevel = (uint)clamped,
                            CurrentPolicy = 1 // Manual User-Mode policy
                        };

                        var payload = new NvSetCoolerLevelsV1
                        {
                            Version = (uint)(164 | (1 << 16)),
                            Levels = entries
                        };

                        if (setCooler(_nvPrimaryGpuHandle, 0, ref payload) == 0)
                        {
                            statusNote = $"NVAPI: Ventoinha da GPU fixada em {clamped}%.";
                            return true;
                        }
                    }

                    statusNote = $"NVAPI: Controle manual de ventoinha ({clamped}%) bloqueado pelo firmware.";
                    return false;
                }

                if (vendorId == HardwareScanner.VendorAmd && EnsureAmdInitialized(out _) && _adlModule != IntPtr.Zero)
                {
                    if (NativeLibrary.TryGetExport(_adlModule, "ADL2_Overdrive5_FanSpeed_Set", out IntPtr fanPtr))
                    {
                        var setFan = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive5FanSpeedSetDelegate>(fanPtr);
                        var val = new AdlFanSpeedValue
                        {
                            Size = Marshal.SizeOf<AdlFanSpeedValue>(),
                            SpeedType = 1, // Percent
                            FanSpeed = clamped,
                            Flags = 1
                        };

                        if (setFan(_adlContext, 0, 0, ref val) == 0)
                        {
                            statusNote = $"AMD ADLX/ADL: Ventoinha da GPU ajustada em {clamped}%.";
                            return true;
                        }
                    }

                    statusNote = $"AMD ADLX: Curva de ventoinha ({clamped}%) controlada pela BIOS.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                LocalLogger.Warn($"Aviso ao ajustar ventoinha da GPU: {ex.Message}");
            }

            statusNote = "Ventoinha mantida na curva automática de fábrica.";
            return false;
        }

        public bool TryRestoreAutoFan(uint vendorId)
        {
            try
            {
                if (vendorId == HardwareScanner.VendorNvidia && EnsureNvApiInitialized())
                {
                    var setCooler = GetNvDelegate<NvSetCoolerLevelsDelegate>(NvIdSetCoolerLevels);
                    if (setCooler is not null)
                    {
                        var entries = new NvCoolerLevelEntry[20];
                        entries[0] = new NvCoolerLevelEntry
                        {
                            CurrentLevel = 0,
                            CurrentPolicy = 0x20 // Firmware Automatic Curve
                        };

                        var payload = new NvSetCoolerLevelsV1
                        {
                            Version = (uint)(164 | (1 << 16)),
                            Levels = entries
                        };

                        return setCooler(_nvPrimaryGpuHandle, 0, ref payload) == 0;
                    }
                }
                else if (vendorId == HardwareScanner.VendorAmd && EnsureAmdInitialized(out _) && _adlModule != IntPtr.Zero)
                {
                    if (NativeLibrary.TryGetExport(_adlModule, "ADL2_Overdrive5_FanSpeedToDefault_Set", out IntPtr defPtr))
                    {
                        var restoreFn = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive5FanToDefaultDelegate>(defPtr);
                        return restoreFn(_adlContext, 0, 0) == 0;
                    }
                }
            }
            catch
            {
                // Ignora falha silenciosamente no rollback
            }

            return false;
        }

        private bool EnsureNvApiInitialized()
        {
            if (_nvInitialized)
            {
                return _nvPrimaryGpuHandle != IntPtr.Zero;
            }

            _nvInitialized = true;
            try
            {
                if (!NativeLibrary.TryLoad("nvapi64.dll", out _nvApiModule))
                {
                    return false;
                }

                if (!NativeLibrary.TryGetExport(_nvApiModule, "nvapi_QueryInterface", out IntPtr queryExport))
                {
                    return false;
                }

                _nvQuery = Marshal.GetDelegateForFunctionPointer<NvQueryInterfaceDelegate>(queryExport);

                var initFn = GetNvDelegate<NvInitializeDelegate>(NvIdInitialize);
                if (initFn is null || initFn() != 0)
                {
                    return false;
                }

                var enumFn = GetNvDelegate<NvEnumPhysicalGpusDelegate>(NvIdEnumPhysicalGpus);
                if (enumFn is null)
                {
                    return false;
                }

                var handles = new IntPtr[64];
                if (enumFn(handles, out int count) == 0 && count > 0)
                {
                    _nvPrimaryGpuHandle = handles[0];
                    return true;
                }
            }
            catch
            {
                _nvPrimaryGpuHandle = IntPtr.Zero;
            }

            return false;
        }

        private T? GetNvDelegate<T>(uint interfaceId) where T : Delegate
        {
            if (_nvQuery is null) return null;
            IntPtr fnPtr = _nvQuery(interfaceId);
            return fnPtr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
        }

        private bool EnsureAmdInitialized(out bool adlxLoaded)
        {
            if (_amdInitialized)
            {
                adlxLoaded = _adlxModule != IntPtr.Zero;
                return _adlxModule != IntPtr.Zero || _adlContext != IntPtr.Zero;
            }

            _amdInitialized = true;
            _ = NativeLibrary.TryLoad("amdadlx64.dll", out _adlxModule);
            adlxLoaded = _adlxModule != IntPtr.Zero;

            try
            {
                if (NativeLibrary.TryLoad("atiadlxx.dll", out _adlModule) &&
                    NativeLibrary.TryGetExport(_adlModule, "ADL2_Main_Control_Create", out IntPtr createPtr))
                {
                    var createFn = Marshal.GetDelegateForFunctionPointer<Adl2MainControlCreateDelegate>(createPtr);
                    if (createFn(AdlAllocPin, 1, out _adlContext) != 0)
                    {
                        _adlContext = IntPtr.Zero;
                    }
                }
            }
            catch
            {
                _adlContext = IntPtr.Zero;
            }

            return adlxLoaded || _adlContext != IntPtr.Zero;
        }

        public void Dispose()
        {
            try
            {
                if (_adlContext != IntPtr.Zero && _adlModule != IntPtr.Zero &&
                    NativeLibrary.TryGetExport(_adlModule, "ADL2_Main_Control_Destroy", out IntPtr destroyPtr))
                {
                    var destroyFn = Marshal.GetDelegateForFunctionPointer<Adl2MainControlDestroyDelegate>(destroyPtr);
                    _ = destroyFn(_adlContext);
                    _adlContext = IntPtr.Zero;
                }
            }
            catch
            {
                // Ignora cleanup
            }
        }
    }
}

public sealed record TurboApplyResult(bool Success, string Message);

public sealed record GpuDriverTelemetry(
    double? TemperatureCelsius,
    uint? UsagePercent,
    string SourceName);

