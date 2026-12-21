using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Threading;
using GMZOpt.Models;
using Microsoft.Win32;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Serviço assíncrono dedicado de monitoramento híbrido de hardware (Zero Telemetria LGPD / Baixo Overhead):
/// 1. Identificação estática cacheada em memória (WMI executado apenas uma vez na inicialização).
/// 2. Uso e Desempenho/Boost da CPU via PerformanceCounter / PDH nativo ("Processor Information" ->
///    "% Processor Time" e "% Processor Performance") + fallback Win32 GetSystemTimes sem WMI.
/// 3. Temperatura e Uso da GPU priorizando APIs nativas do driver (NVAPI para NVIDIA / ADLX para AMD),
///    com fallback seletivo via LibreHardwareMonitorLib habilitando somente IsGpuEnabled / IsCpuEnabled necessários
///    (sem varrer placa-mãe, controladores, rede ou discos continuamente).
/// 4. Coleta em background fora da UI thread com PeriodicTimer (1200 ms), pausa automática quando minimizado
///    ou oculto no System Tray e publicação via Dispatcher.InvokeAsync.
/// </summary>
public sealed class HardwareMonitorService : IDisposable
{
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(1200);

    private readonly object _sensorLock = new();
    private readonly object _loopStateLock = new();

    private TurboMode? _turboMode;

    // Cache estático de identificação (preenchido 1 única vez na inicialização)
    private bool _staticIdentityCached;
    private string _cachedOsCaption = "Microsoft Windows";
    private string _cachedCpuName = "Processador Compatível x64";
    private int _cachedCores = Environment.ProcessorCount;
    private int _cachedThreads = Environment.ProcessorCount;
    private string _cachedGpuName = "GPU DirectX";
    private uint _cachedGpuVendorId;
    private bool _cachedIsIntegratedGpuOnly;
    private double _cachedGpuDedicatedVramGb;
    private double _cachedGpuSharedVramGb;

    // Contadores PDH nativos persistentes (liberados em Dispose)
    private bool _pdhInitialized;
    private PerformanceCounter? _cpuTimeCounter;
    private PerformanceCounter? _cpuPerformanceCounter;

    // Fallback leve Win32 GetSystemTimes para % CPU caso contadores PDH estejam corrompidos no Windows
    private ulong _prevIdleTicks;
    private ulong _prevKernelTicks;
    private ulong _prevUserTicks;

    // Fallback 100% User-Mode PDH GPU Engine (Zero Ring-0 / Zero driver .sys)
    private List<PerformanceCounter>? _pdhGpu3DCounters;
    private bool _pdhGpuUnavailable;
    private int _pdhGpuRefreshTicks;

    // Últimos valores válidos para fallback limpo caso algum sensor retorne 0, NaN ou indisponível
    private uint _lastValidCpuLoadPercent;
    private double _lastValidCpuBoostPercent = 100.0;
    private double? _lastValidCpuTempCelsius;
    private string _lastCpuThermalSource = string.Empty;

    private double? _lastValidGpuTempCelsius;
    private uint? _lastValidGpuLoadPercent;
    private string _lastGpuSensorSource = string.Empty;

    // Cache leve para metadados não-críticos (DNS via NetworkInterface sem WMI e Serviços)
    private int _tickCounter;
    private string _cachedDnsSummary = "Automático (DHCP)";
    private IReadOnlyList<ServiceLiveStatus> _cachedServices = Array.Empty<ServiceLiveStatus>();

    // Controle do loop assíncrono com PeriodicTimer (1200 ms) e pausa na bandeja
    private CancellationTokenSource? _workerCts;
    private CancellationTokenSource? _activeTickCancelCts;
    private TaskCompletionSource<bool> _resumeGate = CreateCompletedGate();
    private Task? _workerTask;
    private volatile bool _isPaused;
    private volatile bool _disposed;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out ulong lpIdleTime,
        out ulong lpKernelTime,
        out ulong lpUserTime);

    /// <summary>
    /// Injeta o relatório estático escaneado uma única vez no startup e a ponte de driver (NVAPI/ADLX),
    /// evitando qualquer nova chamada WMI durante o monitoramento contínuo.
    /// </summary>
    public void PrimeStaticHardwareContext(HardwareScanReport scanReport, TurboMode turboMode)
    {
        lock (_sensorLock)
        {
            _turboMode = turboMode;
            _cachedCpuName = scanReport.Cpu.ModelName;
            _cachedCores = scanReport.Cpu.PhysicalCores;
            _cachedThreads = scanReport.Cpu.LogicalThreads;
            _cachedGpuName = scanReport.Gpu.Name;
            _cachedGpuVendorId = scanReport.Gpu.VendorId;
            _cachedIsIntegratedGpuOnly = scanReport.Gpu.IsIntegratedOnly;
            _cachedGpuDedicatedVramGb = scanReport.Gpu.DedicatedVramGb;
            _cachedGpuSharedVramGb = scanReport.Gpu.SharedVramGb;
            _cachedOsCaption = ReadOsCaptionFromRegistryOnce();
            _staticIdentityCached = true;

            if (scanReport.Thermal.IsSensorAvailable && IsValidTemperature(scanReport.Thermal.Celsius))
            {
                _lastValidCpuTempCelsius = scanReport.Thermal.Celsius;
                _lastCpuThermalSource = scanReport.Thermal.SourceDescription;
            }
        }
    }

    /// <summary>
    /// Inicia a thread/task dedicada com PeriodicTimer (1200 ms) fora da thread de UI,
    /// publicando cada leitura na interface via Dispatcher.InvokeAsync.
    /// </summary>
    public void StartPeriodicMonitoring(Action<SystemStatusSnapshot> onSnapshotPublished, bool startPaused = false)
    {
        if (_disposed) return;

        lock (_loopStateLock)
        {
            if (_workerTask is not null)
            {
                SetPaused(startPaused);
                return;
            }

            _isPaused = startPaused;
            _resumeGate = startPaused ? CreatePendingGate() : CreateCompletedGate();
            _workerCts = new CancellationTokenSource();
            CancellationToken token = _workerCts.Token;

            _workerTask = Task.Run(() => RunPeriodicLoopAsync(onSnapshotPublished, token), CancellationToken.None);
        }
    }

    /// <summary>
    /// Pausa ou retoma imediatamente o PeriodicTimer quando a janela é minimizada ou oculta no System Tray.
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (_disposed) return;

        lock (_loopStateLock)
        {
            if (_isPaused == paused)
            {
                return;
            }

            _isPaused = paused;
            if (paused)
            {
                _resumeGate = CreatePendingGate();
                try
                {
                    _activeTickCancelCts?.Cancel();
                }
                catch
                {
                    // Ignora cancelamento concorrente
                }
            }
            else
            {
                _resumeGate.TrySetResult(true);
            }
        }
    }

    public async Task<SystemStatusSnapshot> CaptureSnapshotAsync(bool forceMetadataRefresh = false)
    {
        if (_disposed)
        {
            return new SystemStatusSnapshot();
        }

        return await Task.Run(() => CaptureSnapshotCore(forceMetadataRefresh)).ConfigureAwait(false);
    }

    private async Task RunPeriodicLoopAsync(Action<SystemStatusSnapshot> onSnapshotPublished, CancellationToken appStopToken)
    {
        // Pré-aquece contadores PDH fora da UI thread
        lock (_sensorLock)
        {
            EnsureStaticIdentityOnceNoLock();
            EnsurePdhCountersInitializedNoLock();
        }

        while (!appStopToken.IsCancellationRequested)
        {
            try
            {
                // Se a janela estiver minimizada ou oculta no System Tray, aguarda sem consumir ticks nem CPU
                if (_isPaused)
                {
                    Task gateTask;
                    lock (_loopStateLock)
                    {
                        gateTask = _resumeGate.Task;
                    }

                    await gateTask.WaitAsync(appStopToken).ConfigureAwait(false);
                    if (appStopToken.IsCancellationRequested || _isPaused)
                    {
                        continue;
                    }
                }

                // Ao iniciar ou ao retomar da bandeja, publica uma amostra imediata e inicia o PeriodicTimer de 1200 ms
                PublishSnapshotToUi(CaptureSnapshotCore(forceMetadataRefresh: false), onSnapshotPublished);

                CancellationTokenSource tickCts;
                lock (_loopStateLock)
                {
                    _activeTickCancelCts?.Dispose();
                    _activeTickCancelCts = CancellationTokenSource.CreateLinkedTokenSource(appStopToken);
                    tickCts = _activeTickCancelCts;
                }

                using var periodicTimer = new PeriodicTimer(SampleInterval);
                while (!_isPaused && !tickCts.Token.IsCancellationRequested)
                {
                    bool hasNext = await periodicTimer.WaitForNextTickAsync(tickCts.Token).ConfigureAwait(false);
                    if (!hasNext || _isPaused || appStopToken.IsCancellationRequested)
                    {
                        break;
                    }

                    SystemStatusSnapshot snapshot = CaptureSnapshotCore(forceMetadataRefresh: false);
                    PublishSnapshotToUi(snapshot, onSnapshotPublished);
                }
            }
            catch (OperationCanceledException)
            {
                if (appStopToken.IsCancellationRequested)
                {
                    break;
                }
                // Cancelamento causado apenas por SetPaused(true); volta ao topo para aguardar _resumeGate
            }
            catch (Exception ex)
            {
                LocalLogger.Warn($"Aviso no ciclo de monitoramento híbrido: {ex.Message}");
                try
                {
                    await Task.Delay(SampleInterval, appStopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static void PublishSnapshotToUi(SystemStatusSnapshot snapshot, Action<SystemStatusSnapshot> callback)
    {
        Application? app = Application.Current;
        if (app?.Dispatcher is { HasShutdownStarted: false } dispatcher)
        {
            _ = dispatcher.InvokeAsync(() =>
            {
                if (!dispatcher.HasShutdownStarted)
                {
                    callback(snapshot);
                }
            }, DispatcherPriority.Background);
        }
    }

    private SystemStatusSnapshot CaptureSnapshotCore(bool forceMetadataRefresh)
    {
        lock (_sensorLock)
        {
            if (_disposed)
            {
                return new SystemStatusSnapshot();
            }

            EnsureStaticIdentityOnceNoLock();
            EnsurePdhCountersInitializedNoLock();

            int tick = _tickCounter++;

            // 1. CPU Usage (%) e CPU Performance / Boost (%) via PDH PerformanceCounter (Zero WMI)
            uint cpuLoad = ReadCpuLoadPercentNoLock();
            double cpuBoostPct = ReadCpuBoostPerformancePercentNoLock();

            // 2. Temperatura da CPU via PDH Zona Térmica (Zero WMI contínuo)
            double? cpuTemp = null;
            string cpuThermalSrc = string.Empty;
            ThermalSensorReading pdhThermal = HardwareScanner.QueryThermalReadingUserMode();
            if (pdhThermal.IsSensorAvailable && IsValidTemperature(pdhThermal.Celsius))
            {
                cpuTemp = pdhThermal.Celsius;
                cpuThermalSrc = pdhThermal.SourceDescription;
            }

            // 3. Temperatura e Uso da GPU: Prioridade absoluta para APIs nativas do driver (NVAPI / ADLX)
            double? gpuTemp = null;
            uint? gpuLoad = null;
            string gpuSource = string.Empty;

            if (_turboMode is not null)
            {
                GpuDriverTelemetry nativeGpu = _turboMode.QueryNativeDriverGpuTelemetry(
                    _cachedGpuVendorId,
                    _cachedIsIntegratedGpuOnly);

                if (IsValidTemperature(nativeGpu.TemperatureCelsius))
                {
                    gpuTemp = nativeGpu.TemperatureCelsius;
                    gpuSource = nativeGpu.SourceName;
                }

                if (nativeGpu.UsagePercent.HasValue && nativeGpu.UsagePercent.Value <= 100)
                {
                    gpuLoad = nativeGpu.UsagePercent.Value;
                    if (string.IsNullOrEmpty(gpuSource))
                    {
                        gpuSource = nativeGpu.SourceName;
                    }
                }
            }

            // 4. Fallback 100% User-Mode via PDH "GPU Engine" (Zero Ring-0 / Anti-Cheat Safe) quando o driver não retornar carga
            if (!gpuLoad.HasValue && !_pdhGpuUnavailable)
            {
                uint? pdhGpuLoad = QueryUserModePdhGpu3DLoadNoLock();
                if (pdhGpuLoad.HasValue)
                {
                    gpuLoad = pdhGpuLoad.Value;
                    if (string.IsNullOrEmpty(gpuSource))
                    {
                        gpuSource = "PDH 3D";
                    }
                }
            }

            // 5. Fallback gracioso para o último valor válido caso algum sensor retorne 0, NaN ou indisponível
            if (IsValidTemperature(gpuTemp))
            {
                _lastValidGpuTempCelsius = Math.Round(gpuTemp!.Value, 0);
                if (!string.IsNullOrEmpty(gpuSource))
                {
                    _lastGpuSensorSource = gpuSource;
                }
            }
            else if (_lastValidGpuTempCelsius.HasValue)
            {
                gpuTemp = _lastValidGpuTempCelsius;
                gpuSource = string.IsNullOrEmpty(_lastGpuSensorSource) ? "Cache" : _lastGpuSensorSource;
            }

            if (gpuLoad.HasValue && gpuLoad.Value <= 100)
            {
                _lastValidGpuLoadPercent = gpuLoad.Value;
            }
            else if (_lastValidGpuLoadPercent.HasValue)
            {
                gpuLoad = _lastValidGpuLoadPercent;
            }

            if (IsValidTemperature(cpuTemp))
            {
                _lastValidCpuTempCelsius = Math.Round(cpuTemp!.Value, 0);
                if (!string.IsNullOrEmpty(cpuThermalSrc))
                {
                    _lastCpuThermalSource = cpuThermalSrc;
                }
            }
            else if (_lastValidCpuTempCelsius.HasValue)
            {
                cpuTemp = _lastValidCpuTempCelsius;
                cpuThermalSrc = string.IsNullOrEmpty(_lastCpuThermalSource) ? "Cache" : _lastCpuThermalSource;
            }

            // 6. Memória RAM, Energia, Timer Resolution e Monitor (Win32 User-Mode direto, Zero WMI)
            (uint ramLoad, double ramUsed, double ramTotal) = NativeUserModeInterop.QueryMemoryUsage();
            (_, string powerPlanName) = NativeUserModeInterop.GetActivePowerScheme();
            (double currentTimerMs, _, _) = NativeUserModeInterop.QuerySystemTimerResolution();
            NativeUserModeInterop.DisplayModeInfo displayMode = NativeUserModeInterop.QueryPrimaryDisplayMode();

            // 7. Metadados leves (DNS via NetworkInterface sem WMI e Serviços a cada ~6s ou sob demanda)
            if (forceMetadataRefresh || tick == 0 || tick % 5 == 0)
            {
                _cachedDnsSummary = QueryActiveDnsViaNetworkInterface();
                _cachedServices = QueryTrackedServices();
            }

            return new SystemStatusSnapshot
            {
                OsCaption = _cachedOsCaption,
                CpuName = _cachedCpuName,
                CpuCores = _cachedCores,
                CpuThreads = _cachedThreads,
                CpuLoadPercent = cpuLoad,
                CpuPerformanceBoostPercent = cpuBoostPct,
                CpuTemperatureCelsius = cpuTemp,
                CpuThermalSource = cpuThermalSrc,
                GpuName = _cachedGpuName,
                GpuDedicatedVramGb = _cachedGpuDedicatedVramGb,
                GpuSharedVramGb = _cachedGpuSharedVramGb,
                GpuTemperatureCelsius = gpuTemp,
                GpuLoadPercent = gpuLoad,
                GpuSensorSource = gpuSource,
                RamLoadPercent = ramLoad,
                RamUsedGb = ramUsed,
                RamTotalGb = ramTotal,
                DisplayRefreshRateHz = displayMode.RefreshRateHz,
                DisplaySummary = $"{displayMode.Width}x{displayMode.Height} @ {displayMode.RefreshRateHz} Hz",
                ActivePowerPlanName = powerPlanName,
                TimerResolutionMs = currentTimerMs,
                ActiveDnsSummary = _cachedDnsSummary,
                TrackedServices = _cachedServices
            };
        }
    }

    #region Contadores PDH Nativos (Processor Information) & GetSystemTimes

    private void EnsurePdhCountersInitializedNoLock()
    {
        if (_pdhInitialized)
        {
            return;
        }

        _pdhInitialized = true;

        // Inicializa baseline GetSystemTimes
        if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            _prevIdleTicks = idle;
            _prevKernelTicks = kernel;
            _prevUserTicks = user;
        }

        // 1. Processor Information -> % Processor Time (_Total)
        _cpuTimeCounter = TryCreatePerformanceCounter(new[]
        {
            ("Processor Information", "% Processor Time", "_Total"),
            ("Informações do Processador", "% Tempo de Processador", "_Total"),
            ("Informações do processador", "% tempo de processador", "_Total"),
            ("Processor", "% Processor Time", "_Total"),
            ("Processador", "% Tempo de Processador", "_Total")
        });

        // 2. Processor Information -> % Processor Performance (_Total)
        _cpuPerformanceCounter = TryCreatePerformanceCounter(new[]
        {
            ("Processor Information", "% Processor Performance", "_Total"),
            ("Informações do Processador", "% de Desempenho do Processador", "_Total"),
            ("Informações do processador", "% de desempenho do processador", "_Total")
        });
    }

    private static PerformanceCounter? TryCreatePerformanceCounter(
        (string Category, string Counter, string Instance)[] candidates)
    {
        foreach ((string category, string counter, string instance) in candidates)
        {
            try
            {
                if (PerformanceCounterCategory.Exists(category))
                {
                    var pc = new PerformanceCounter(category, counter, instance, readOnly: true);
                    _ = pc.NextValue(); // Primeira leitura de priming do PDH
                    return pc;
                }
            }
            catch
            {
                // Tenta próximo candidato localizado
            }
        }

        return null;
    }

    private uint ReadCpuLoadPercentNoLock()
    {
        // Prioriza PDH nativo ("Processor Information\% Processor Time\_Total")
        if (_cpuTimeCounter is not null)
        {
            try
            {
                float raw = _cpuTimeCounter.NextValue();
                if (!float.IsNaN(raw) && !float.IsInfinity(raw) && raw >= 0f)
                {
                    _lastValidCpuLoadPercent = (uint)Math.Clamp(Math.Round(raw), 0, 100);
                    return _lastValidCpuLoadPercent;
                }
            }
            catch
            {
                try { _cpuTimeCounter.Dispose(); } catch { /* Ignora */ }
                _cpuTimeCounter = null;
            }
        }

        // Fallback Win32 GetSystemTimes (Zero WMI, sub-microssegundo)
        if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            ulong idleDelta = idle - _prevIdleTicks;
            ulong kernelDelta = kernel - _prevKernelTicks;
            ulong userDelta = user - _prevUserTicks;

            _prevIdleTicks = idle;
            _prevKernelTicks = kernel;
            _prevUserTicks = user;

            ulong totalSys = kernelDelta + userDelta;
            if (totalSys > 0 && totalSys >= idleDelta)
            {
                double busyRatio = (double)(totalSys - idleDelta) / totalSys;
                if (!double.IsNaN(busyRatio) && !double.IsInfinity(busyRatio))
                {
                    _lastValidCpuLoadPercent = (uint)Math.Clamp(Math.Round(busyRatio * 100.0), 0, 100);
                    return _lastValidCpuLoadPercent;
                }
            }
        }

        return _lastValidCpuLoadPercent;
    }

    private double ReadCpuBoostPerformancePercentNoLock()
    {
        if (_cpuPerformanceCounter is not null)
        {
            try
            {
                float raw = _cpuPerformanceCounter.NextValue();
                if (!float.IsNaN(raw) && !float.IsInfinity(raw) && raw > 0.5f)
                {
                    _lastValidCpuBoostPercent = Math.Round(Math.Clamp(raw, 1.0, 250.0), 0);
                    return _lastValidCpuBoostPercent;
                }
            }
            catch
            {
                try { _cpuPerformanceCounter.Dispose(); } catch { /* Ignora */ }
                _cpuPerformanceCounter = null;
            }
        }

        return _lastValidCpuBoostPercent;
    }

    #endregion

    #region Fallback 100% User-Mode PDH GPU Engine (Zero Ring-0)

    private uint? QueryUserModePdhGpu3DLoadNoLock()
    {
        try
        {
            if (_pdhGpu3DCounters is null || (++_pdhGpuRefreshTicks % 30 == 0))
            {
                DisposePdhGpuCountersNoLock();

                string? catName = PerformanceCounterCategory.Exists("GPU Engine")
                    ? "GPU Engine"
                    : (PerformanceCounterCategory.Exists("Mecanismo de GPU") ? "Mecanismo de GPU" : null);

                if (catName is null)
                {
                    _pdhGpuUnavailable = true;
                    return null;
                }

                var cat = new PerformanceCounterCategory(catName);
                string counterName = cat.CounterExists("Utilization Percentage")
                    ? "Utilization Percentage"
                    : "Porcentagem de Utilização";

                string[] instances = cat.GetInstanceNames()
                    .Where(n => n.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
                    .Take(24)
                    .ToArray();

                _pdhGpu3DCounters = new List<PerformanceCounter>(instances.Length);
                foreach (string inst in instances)
                {
                    try
                    {
                        var pc = new PerformanceCounter(catName, counterName, inst, readOnly: true);
                        _ = pc.NextValue();
                        _pdhGpu3DCounters.Add(pc);
                    }
                    catch
                    {
                        // Instância encerrada
                    }
                }
            }

            if (_pdhGpu3DCounters is { Count: > 0 })
            {
                double total3D = 0.0;
                for (int i = _pdhGpu3DCounters.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        float v = _pdhGpu3DCounters[i].NextValue();
                        if (!float.IsNaN(v) && !float.IsInfinity(v) && v > 0f)
                        {
                            total3D += v;
                        }
                    }
                    catch
                    {
                        try { _pdhGpu3DCounters[i].Dispose(); } catch { /* Ignora */ }
                        _pdhGpu3DCounters.RemoveAt(i);
                    }
                }

                return (uint)Math.Clamp(Math.Round(total3D), 0, 100);
            }
        }
        catch
        {
            _pdhGpuUnavailable = true;
            DisposePdhGpuCountersNoLock();
        }

        return null;
    }

    private void DisposePdhGpuCountersNoLock()
    {
        if (_pdhGpu3DCounters is null) return;
        foreach (PerformanceCounter pc in _pdhGpu3DCounters)
        {
            try { pc.Dispose(); } catch { /* Ignora */ }
        }
        _pdhGpu3DCounters.Clear();
        _pdhGpu3DCounters = null;
    }

    #endregion

    #region Identidade Estática Única & Utilitários Sem WMI Contínuo

    private void EnsureStaticIdentityOnceNoLock()
    {
        if (_staticIdentityCached)
        {
            return;
        }

        _staticIdentityCached = true;
        _cachedOsCaption = ReadOsCaptionFromRegistryOnce();
    }

    private static string ReadOsCaptionFromRegistryOnce()
    {
        try
        {
            using RegistryKey? cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
            if (cv is not null)
            {
                string productName = (cv.GetValue("ProductName") as string)?.Trim() ?? "Microsoft Windows";
                string buildStr = (cv.GetValue("CurrentBuildNumber") as string)?.Trim() ?? string.Empty;
                if (int.TryParse(buildStr, out int buildNum) && buildNum >= 22000 &&
                    productName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                {
                    productName = productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
                }

                return string.IsNullOrEmpty(buildStr) ? productName : $"{productName} (Build {buildStr})";
            }
        }
        catch
        {
            // Fallback para Environment.OSVersion
        }

        return $"Microsoft Windows NT {Environment.OSVersion.Version}";
    }

    private static string QueryActiveDnsViaNetworkInterface()
    {
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties ipProps = nic.GetIPProperties();
                if (ipProps.GatewayAddresses.Count == 0)
                {
                    continue;
                }

                List<string> ipv4Dns = ipProps.DnsAddresses
                    .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                    .Select(ip => ip.ToString())
                    .ToList();

                if (ipv4Dns.Count > 0)
                {
                    string primary = ipv4Dns[0];
                    return primary switch
                    {
                        "1.1.1.1" or "1.0.0.1" => $"Cloudflare ({string.Join(", ", ipv4Dns.Take(2))})",
                        "8.8.8.8" or "8.8.4.4" => $"Google DNS ({string.Join(", ", ipv4Dns.Take(2))})",
                        "9.9.9.9" or "149.112.112.112" => $"Quad9 ({string.Join(", ", ipv4Dns.Take(2))})",
                        _ => $"Ativo ({string.Join(", ", ipv4Dns.Take(2))})"
                    };
                }
            }
        }
        catch
        {
            // Fallback seguro
        }

        return "Automático (DHCP)";
    }

    private static IReadOnlyList<ServiceLiveStatus> QueryTrackedServices()
    {
        var metadata = new (string Name, string Title)[]
        {
            ("SysMain", "SysMain (Superfetch / Pré-carregamento em Disco)"),
            ("WSearch", "Windows Search (Indexação Contínua)"),
            ("DiagTrack", "DiagTrack (Experiências Conectadas e Telemetria OS)")
        };

        var list = new List<ServiceLiveStatus>(metadata.Length);

        foreach ((string name, string title) in metadata)
        {
            try
            {
                using RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{name}",
                    writable: false);

                if (svcKey is null)
                {
                    list.Add(new ServiceLiveStatus(name, title, "Não Instalado", false, "N/A"));
                    continue;
                }

                int startVal = svcKey.GetValue("Start") is int s ? s : 3;
                string startText = startVal switch
                {
                    2 => "Automático",
                    3 => "Manual",
                    4 => "Desativado",
                    _ => $"Modo {startVal}"
                };

                using var sc = new ServiceController(name);
                bool running = sc.Status == ServiceControllerStatus.Running;
                string statusText = running ? "Em Execução" : "Pausado / Parado";

                list.Add(new ServiceLiveStatus(name, title, statusText, running, startText));
            }
            catch
            {
                list.Add(new ServiceLiveStatus(name, title, "Acesso Restrito", false, "Desconhecido"));
            }
        }

        return list;
    }

    private static bool IsValidTemperature(double? value)
        => value.HasValue &&
           !double.IsNaN(value.Value) &&
           !double.IsInfinity(value.Value) &&
           value.Value >= 10.0 &&
           value.Value <= 125.0;

    private static TaskCompletionSource<bool> CreatePendingGate()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<bool> CreateCompletedGate()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult(true);
        return tcs;
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_loopStateLock)
        {
            _isPaused = true;
            _resumeGate.TrySetResult(false);

            try { _activeTickCancelCts?.Cancel(); } catch { /* Ignora */ }
            try { _workerCts?.Cancel(); } catch { /* Ignora */ }
        }

        try
        {
            _workerTask?.Wait(TimeSpan.FromMilliseconds(450));
        }
        catch
        {
            // Ignora término da task de background
        }

        lock (_loopStateLock)
        {
            _activeTickCancelCts?.Dispose();
            _activeTickCancelCts = null;
            _workerCts?.Dispose();
            _workerCts = null;
        }

        lock (_sensorLock)
        {
            try { _cpuTimeCounter?.Dispose(); } catch { /* Ignora */ }
            _cpuTimeCounter = null;

            try { _cpuPerformanceCounter?.Dispose(); } catch { /* Ignora */ }
            _cpuPerformanceCounter = null;

            DisposePdhGpuCountersNoLock();
        }

        HardwareScanner.ReleaseStaticCounters();
    }
}
