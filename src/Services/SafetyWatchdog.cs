using System.IO;
using System.Diagnostics;
using System.Runtime;
using System.Windows;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Guardião de Segurança Térmica e Ciclo "Zero Processo 24h" (/src/Core/SafetyWatchdog.cs):
/// - Ao acionar "Otimizar e Jogar", fecha e descarrega a janela WPF, compactando o processo para &lt; 8 MB de RAM.
/// - Monitora o executável do jogo a cada 3 segundos (sem abrir handles OpenProcess protegidos por Anti-Cheat).
/// - Kill-Switch Térmico: se CPU &gt;= 85 °C ou GPU &gt;= 83 °C, desativa imediatamente o Modo Turbo,
///   zera limites/offsets e coloca as ventoinhas em 100% por 30 segundos.
/// - Assim que o processo do jogo encerra, executa o Auto-Rollback completo e finaliza com Environment.Exit(0).
/// </summary>
public sealed class SafetyWatchdog
{
    public const double CpuThermalCutoffCelsius = 85.0;
    public const double GpuThermalCutoffCelsius = 83.0;
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan EmergencyFanDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxWaitForGameLaunch = TimeSpan.FromMinutes(3);

    private readonly CompetitiveBoost _competitiveBoost;
    private readonly TurboMode _turboMode;

    private int _rollbackExecutedFlag;
    private bool _thermalKillSwitchTriggered;

    public SafetyWatchdog(
        CompetitiveBoost competitiveBoost,
        TurboMode turboMode)
    {
        _competitiveBoost = competitiveBoost;
        _turboMode = turboMode;
    }

    public bool IsWatchdogRunning { get; private set; }
    public bool WasKillSwitchTriggered => _thermalKillSwitchTriggered;

    /// <summary>
    /// Aplica CompetitiveBoost + TurboMode, fecha a janela WPF para entrar em modo micro-processo (&lt; 8 MB RAM),
    /// monitora temperaturas e ciclo de vida do jogo a cada 3s, e executa Auto-Rollback + Environment.Exit(0) ao fechar.
    /// </summary>
    public async Task OptimizeAndPlayZero24hAsync(
        Window? wpfWindowToClose,
        WatchdogSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string exeName = CompetitiveBoost.NormalizeGameExeName(options.TargetGameExecutable);
        if (string.IsNullOrWhiteSpace(exeName))
        {
            throw new ArgumentException("Informe o executável do jogo (ex: cs2.exe).", nameof(options));
        }

        string processNameNoExt = Path.GetFileNameWithoutExtension(exeName);

        // 1. Ativa Baixa Latência Competitiva (Timer 0.5 ms, Serviços Dinâmicos, IFEO CpuPriorityClass=3)
        _ = await _competitiveBoost.ActivateSessionAsync(
            targetGameExe: exeName,
            lockTimer05Ms: options.EnableTimerLock05Ms,
            pauseBackgroundServices: options.PauseDynamicServices,
            applySafeIfeoPriority: options.ApplyIfeoPriority);

        // 2. Aplica Controle de Boost CPU & GPU (powrprof.dll + NVAPI/ADLX)
        _ = await _turboMode.ApplyConfigurationAsync(
            cpuLevel: options.CpuLevel,
            gpuVendorId: options.GpuVendorId,
            isIntegratedGpuOnly: options.IsIntegratedGpuOnly,
            unlockGpuPowerLimit: options.UnlockGpuPowerLimit,
            applyGpuFanMin75: options.ApplyGpuFanMin75);

        // Garante rollback em caso de encerramento abrupto do Windows
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            ExecuteFullRollbackOnce(options.GpuVendorId, options.IsIntegratedGpuOnly);

        // Se o usuário ou o GamePresetManager definiu executável/launcher + argumentos (ex: Rust -gc.buffer), inicia-o sem ProcessorAffinity
        TryLaunchGameIfFullPathProvided(options.OptionalGameLaunchPath, options.OptionalGameLaunchArguments);

        IsWatchdogRunning = true;
        LocalLogger.Info(
            $"Ciclo 'Zero Processo 24h' iniciado para '{exeName}'. Fechando UI WPF e entrando em modo micro-processo (< 8 MB RAM)...");

        // 3. Fecha e libera completamente a árvore visual WPF, compactando LOH/GC e enxugando o Working Set (< 8 MB RAM)
        TransitionToMicroProcess(wpfWindowToClose);

        // 4. Loop assíncrono leve (a cada 3 segundos) em background antes do Environment.Exit(0)
        _ = Task.Run(() => RunWatchdogLoopAsync(processNameNoExt, options));
    }

    private static void TransitionToMicroProcess(Window? wpfWindowToClose)
    {
        Application? app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                // Impede que o fechamento da MainWindow mate o processo antes do jogo terminar
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                if (wpfWindowToClose is not null)
                {
                    wpfWindowToClose.DataContext = null;
                    wpfWindowToClose.Content = null;
                    wpfWindowToClose.Hide();
                    wpfWindowToClose.Close();
                }
            });
        }

        // Compacta o heap gerenciado e reduz o Working Set no kernel do Windows para < 8 MB RAM
        CompactManagedAndNativeMemory();
    }

    private static void CompactManagedAndNativeMemory()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            NativeUserModeInterop.TrimCurrentProcessWorkingSet();
        }
        catch
        {
            // Ignora falha silenciosamente
        }
    }

    private async Task RunWatchdogLoopAsync(string processNameNoExt, WatchdogSessionOptions options)
    {
        DateTime startedWaitingUtc = DateTime.UtcNow;
        DateTime? emergencyFanEndUtc = null;
        bool gameDetectedAtLeastOnce = IsGameProcessRunningSafe(processNameNoExt);
        int consecutiveAbsentTicks = 0;
        int tickCounter = 0;

        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            while (await timer.WaitForNextTickAsync())
            {
                tickCounter++;

                // A cada 5 ciclos (15s), mantém o Working Set enxuto (< 8 MB RAM)
                if (tickCounter % 5 == 0)
                {
                    NativeUserModeInterop.TrimCurrentProcessWorkingSet();
                }

                // 1. Verificar fim da janela de 30s das ventoinhas a 100% após Kill-Switch Térmico
                if (emergencyFanEndUtc.HasValue && DateTime.UtcNow >= emergencyFanEndUtc.Value)
                {
                    _turboMode.EndThermalEmergencyFanBoost(options.GpuVendorId, options.IsIntegratedGpuOnly);
                    emergencyFanEndUtc = null;
                }

                // 2. Monitoramento Térmico (Kill-Switch: CPU >= 85 °C ou GPU >= 83 °C)
                if (!_thermalKillSwitchTriggered)
                {
                    ThermalSensorReading cpuThermal = HardwareScanner.QueryThermalReadingUserMode();
                    double? gpuCelsius = _turboMode.QueryDedicatedGpuTemperatureCelsius(
                        options.GpuVendorId,
                        options.IsIntegratedGpuOnly);

                    bool cpuOverheat = cpuThermal.IsSensorAvailable && cpuThermal.Celsius >= CpuThermalCutoffCelsius;
                    bool gpuOverheat = gpuCelsius.HasValue && gpuCelsius.Value >= GpuThermalCutoffCelsius;

                    if (cpuOverheat || gpuOverheat)
                    {
                        _thermalKillSwitchTriggered = true;
                        string reason = cpuOverheat
                            ? $"CPU atingiu {cpuThermal.Celsius:0}°C (limite {CpuThermalCutoffCelsius:0}°C)"
                            : $"GPU atingiu {gpuCelsius!.Value:0}°C (limite {GpuThermalCutoffCelsius:0}°C)";

                        LocalLogger.Warn(
                            $"Kill-Switch Térmico acionado ({reason})! Desativando Modo Turbo e forçando ventoinhas a 100% por 30s.");

                        _turboMode.ActivateThermalEmergencyCutoff(options.GpuVendorId, options.IsIntegratedGpuOnly);
                        emergencyFanEndUtc = DateTime.UtcNow.Add(EmergencyFanDuration);
                    }
                }

                // 3. Monitoramento do processo do jogo (sem OpenProcess)
                bool isRunningNow = IsGameProcessRunningSafe(processNameNoExt);

                if (isRunningNow)
                {
                    gameDetectedAtLeastOnce = true;
                    consecutiveAbsentTicks = 0;
                    continue;
                }

                if (gameDetectedAtLeastOnce)
                {
                    // Confirma ausência por 2 ciclos consecutivos (evita falso-positivo em transição de launcher/splash)
                    consecutiveAbsentTicks++;
                    if (consecutiveAbsentTicks >= 2)
                    {
                        LocalLogger.Info($"Jogo '{processNameNoExt}.exe' encerrado. Executando Auto-Rollback completo...");
                        break;
                    }
                }
                else
                {
                    // Caso o jogo nunca seja aberto dentro da janela máxima (3 min), reverte e encerra (Zero Processo 24h)
                    if ((DateTime.UtcNow - startedWaitingUtc) >= MaxWaitForGameLaunch)
                    {
                        LocalLogger.Info(
                            $"Jogo '{processNameNoExt}.exe' não detectado em {MaxWaitForGameLaunch.TotalMinutes:0} min. Revertendo e encerrando.");
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Error("SafetyWatchdog: exceção no loop de monitoramento; iniciando Auto-Rollback de segurança.", ex);
        }
        finally
        {
            // Se ainda estava nos 30s de ventoinha 100%, aguarda ou restaura curva automática com segurança
            if (emergencyFanEndUtc.HasValue && DateTime.UtcNow < emergencyFanEndUtc.Value)
            {
                TimeSpan remaining = emergencyFanEndUtc.Value - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero && remaining <= EmergencyFanDuration)
                {
                    try { await Task.Delay(remaining); } catch { /* Ignora */ }
                }
            }

            ExecuteFullRollbackOnce(options.GpuVendorId, options.IsIntegratedGpuOnly);
            LocalLogger.Info("Ciclo 'Zero Processo 24h' finalizado. Encerrando GMZOpt (Environment.Exit(0)).");
            Environment.Exit(0);
        }
    }

    public void ExecuteFullRollbackOnce(uint gpuVendorId, bool isIntegratedGpuOnly)
    {
        if (Interlocked.Exchange(ref _rollbackExecutedFlag, 1) != 0)
        {
            return;
        }

        try
        {
            _turboMode.RollbackAll(gpuVendorId, isIntegratedGpuOnly);
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Aviso durante rollback TurboMode: {ex.Message}");
        }

        try
        {
            _competitiveBoost.RollbackSession();
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Aviso durante rollback CompetitiveBoost: {ex.Message}");
        }

        IsWatchdogRunning = false;
    }

    /// <summary>
    /// Consulta a tabela de processos do sistema sem chamar OpenProcess no jogo (100% seguro para Vanguard/EAC/BattlEye).
    /// </summary>
    public static bool IsGameProcessRunningSafe(string processNameWithoutExtension)
    {
        if (string.IsNullOrWhiteSpace(processNameWithoutExtension))
        {
            return false;
        }

        Process[]? processes = null;
        try
        {
            processes = Process.GetProcessesByName(processNameWithoutExtension);
            return processes.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (processes is not null)
            {
                foreach (Process p in processes)
                {
                    try { p.Dispose(); } catch { /* Ignora */ }
                }
            }
        }
    }

    private static void TryLaunchGameIfFullPathProvided(string? optionalPath, string? optionalArguments)
    {
        if (string.IsNullOrWhiteSpace(optionalPath))
        {
            return;
        }

        string trimmed = optionalPath.Trim().Trim('"');
        try
        {
            if (trimmed.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(trimmed))
            {
                // Jamais toca em ProcessorAffinity (100% compatível com EasyAntiCheat / Vanguard / BattlEye)
                using Process? started = Process.Start(new ProcessStartInfo
                {
                    FileName = trimmed,
                    Arguments = optionalArguments ?? string.Empty,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Não foi possível iniciar atalho opcional do jogo automaticamente: {ex.Message}");
        }
    }
}

public sealed record WatchdogSessionOptions(
    string TargetGameExecutable,
    string? OptionalGameLaunchPath,
    bool EnableTimerLock05Ms,
    bool PauseDynamicServices,
    bool ApplyIfeoPriority,
    CpuBoostLevel CpuLevel,
    uint GpuVendorId,
    bool IsIntegratedGpuOnly,
    bool UnlockGpuPowerLimit,
    bool ApplyGpuFanMin75,
    string? OptionalGameLaunchArguments = null);

