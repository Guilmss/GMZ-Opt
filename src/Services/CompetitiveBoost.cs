using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Motor de Baixa Latência Competitiva (/src/Core/CompetitiveBoost.cs) para sessões de jogo:
/// 1. Timer Resolution Lock: trava em 0.5 ms via NtSetTimerResolution (ntdll.dll) apenas durante a sessão.
/// 2. Serviços Dinâmicos: pausa/para temporariamente SysMain, WSearch e DiagTrack via ServiceController.
/// 3. Prioridade Segura: grava CpuPriorityClass = 3 em HKLM\...\Image File Execution Options\&lt;jogo&gt;.exe\PerfOptions
///    sem jamais chamar OpenProcess ou injetar DLLs (100% Anti-Cheat Safe).
/// </summary>
public sealed class CompetitiveBoost
{
    private const string IfeoRootSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private static readonly string[] DynamicServices = { "SysMain", "WSearch", "DiagTrack" };

    private readonly BackupRestoreManager _backupManager;
    private readonly object _sync = new();

    private bool _timerLocked;
    private readonly List<ServiceSessionAction> _serviceActions = new();
    private IfeoSessionSnapshot? _ifeoSnapshot;

    public CompetitiveBoost(BackupRestoreManager backupManager)
    {
        _backupManager = backupManager;
    }

    public bool IsSessionActive { get; private set; }
    public double EffectiveTimerMs { get; private set; } = 15.625;

    /// <summary>
    /// Ativa os ajustes competitivos de baixa latência exclusivamente para a sessão atual.
    /// </summary>
    public async Task<CompetitiveBoostResult> ActivateSessionAsync(
        string targetGameExe,
        bool lockTimer05Ms = true,
        bool pauseBackgroundServices = true,
        bool applySafeIfeoPriority = true)
    {
        return await Task.Run(() =>
        {
            var details = new List<string>();
            string normalizedExe = NormalizeGameExeName(targetGameExe);

            lock (_sync)
            {
                // 1. Timer Resolution Lock (0.5 ms via ntdll.dll NtSetTimerResolution)
                if (lockTimer05Ms)
                {
                    bool locked = NativeUserModeInterop.LockTimerResolution05Ms(true, out double actualMs);
                    _timerLocked = locked;
                    EffectiveTimerMs = actualMs;
                    details.Add(locked
                        ? $"Timer travado em {actualMs:0.000} ms (NtSetTimerResolution)."
                        : "Aviso: não foi possível travar Timer Resolution em 0.5 ms.");
                }

                // 2. Serviços Dinâmicos (SysMain, WSearch, DiagTrack via ServiceController)
                if (pauseBackgroundServices && SecurityCompliance.IsRunningAsAdministrator())
                {
                    _serviceActions.Clear();
                    int pausedCount = 0;

                    foreach (string svcName in DynamicServices)
                    {
                        try
                        {
                            using var sc = new ServiceController(svcName);
                            if (sc.Status == ServiceControllerStatus.Running)
                            {
                                if (sc.CanPauseAndContinue)
                                {
                                    sc.Pause();
                                    sc.WaitForStatus(ServiceControllerStatus.Paused, TimeSpan.FromSeconds(4));
                                    _serviceActions.Add(new ServiceSessionAction(svcName, WasPaused: true, WasStopped: false));
                                    pausedCount++;
                                }
                                else if (sc.CanStop)
                                {
                                    sc.Stop();
                                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5));
                                    _serviceActions.Add(new ServiceSessionAction(svcName, WasPaused: false, WasStopped: true));
                                    pausedCount++;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LocalLogger.Warn($"CompetitiveBoost: aviso ao pausar serviço {svcName}: {ex.Message}");
                        }
                    }

                    details.Add($"Serviços dinâmicos pausados na sessão: {pausedCount} de {DynamicServices.Length}.");
                }

                // 3. Prioridade Segura via Registro IFEO (CpuPriorityClass = 3, zero OpenProcess / zero DLL injection)
                if (applySafeIfeoPriority && !string.IsNullOrEmpty(normalizedExe) && SecurityCompliance.IsRunningAsAdministrator())
                {
                    try
                    {
                        _backupManager.TrackIfeoBeforeChange(normalizedExe);

                        bool existedBefore = false;
                        int? previousPriority = null;

                        using (RegistryKey? existingPerf = Registry.LocalMachine.OpenSubKey(
                            $@"{IfeoRootSubKey}\{normalizedExe}\PerfOptions",
                            writable: false))
                        {
                            if (existingPerf is not null)
                            {
                                existedBefore = true;
                                previousPriority = existingPerf.GetValue("CpuPriorityClass") as int?;
                            }
                        }

                        using (RegistryKey? perfKey = Registry.LocalMachine.CreateSubKey(
                            $@"{IfeoRootSubKey}\{normalizedExe}\PerfOptions"))
                        {
                            perfKey?.SetValue("CpuPriorityClass", 3, RegistryValueKind.DWord);
                        }

                        _ifeoSnapshot = new IfeoSessionSnapshot(normalizedExe, existedBefore, previousPriority);
                        details.Add($"Prioridade IFEO (CpuPriorityClass=3) gravada para {normalizedExe}.");
                    }
                    catch (Exception ex)
                    {
                        LocalLogger.Error($"CompetitiveBoost: falha ao gravar IFEO para {normalizedExe}.", ex);
                    }
                }

                IsSessionActive = true;
            }

            string summary = string.Join(" ", details);
            LocalLogger.Info($"CompetitiveBoost ativado: {summary}");
            return new CompetitiveBoostResult(true, EffectiveTimerMs, summary);
        });
    }

    /// <summary>
    /// Reverte integralmente todos os ajustes temporários da sessão competitiva (Auto-Rollback).
    /// </summary>
    public void RollbackSession()
    {
        lock (_sync)
        {
            // 1. Destrava Timer Resolution (ntdll.dll)
            if (_timerLocked)
            {
                _ = NativeUserModeInterop.LockTimerResolution05Ms(false, out double restoredMs);
                EffectiveTimerMs = restoredMs;
                _timerLocked = false;
            }

            // 2. Retoma serviços pausados/parados dinamicamente
            foreach (ServiceSessionAction action in _serviceActions)
            {
                try
                {
                    using var sc = new ServiceController(action.ServiceName);
                    if (action.WasPaused && sc.Status == ServiceControllerStatus.Paused)
                    {
                        sc.Continue();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(4));
                    }
                    else if (action.WasStopped && sc.Status == ServiceControllerStatus.Stopped)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5));
                    }
                }
                catch (Exception ex)
                {
                    LocalLogger.Warn($"CompetitiveBoost Rollback: aviso ao retomar {action.ServiceName}: {ex.Message}");
                }
            }
            _serviceActions.Clear();

            // 3. Reverte chave IFEO da sessão caso não estivesse fixada permanentemente antes
            if (_ifeoSnapshot is not null && SecurityCompliance.IsRunningAsAdministrator())
            {
                try
                {
                    using RegistryKey? ifeoRoot = Registry.LocalMachine.OpenSubKey(IfeoRootSubKey, writable: true);
                    if (ifeoRoot is not null)
                    {
                        if (!_ifeoSnapshot.ExistedBefore)
                        {
                            ifeoRoot.DeleteSubKeyTree($@"{_ifeoSnapshot.ExecutableName}\PerfOptions", throwOnMissingSubKey: false);
                            using RegistryKey? parentKey = ifeoRoot.OpenSubKey(_ifeoSnapshot.ExecutableName, writable: false);
                            if (parentKey is not null && parentKey.SubKeyCount == 0 && parentKey.ValueCount == 0)
                            {
                                parentKey.Close();
                                ifeoRoot.DeleteSubKey(_ifeoSnapshot.ExecutableName, throwOnMissingSubKey: false);
                            }
                        }
                        else
                        {
                            using RegistryKey? perfKey = ifeoRoot.CreateSubKey($@"{_ifeoSnapshot.ExecutableName}\PerfOptions");
                            if (_ifeoSnapshot.PreviousCpuPriorityClass.HasValue)
                            {
                                perfKey?.SetValue("CpuPriorityClass", _ifeoSnapshot.PreviousCpuPriorityClass.Value, RegistryValueKind.DWord);
                            }
                            else
                            {
                                perfKey?.DeleteValue("CpuPriorityClass", throwOnMissingValue: false);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LocalLogger.Warn($"CompetitiveBoost Rollback: aviso ao reverter IFEO: {ex.Message}");
                }

                _ifeoSnapshot = null;
            }

            IsSessionActive = false;
            LocalLogger.Info("CompetitiveBoost: rollback completo da sessão concluído.");
        }
    }

    public static string NormalizeGameExeName(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return string.Empty;
        }

        string fileName = Path.GetFileName(rawInput.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? fileName
            : fileName + ".exe";
    }

    private sealed record ServiceSessionAction(string ServiceName, bool WasPaused, bool WasStopped);
    private sealed record IfeoSessionSnapshot(string ExecutableName, bool ExistedBefore, int? PreviousCpuPriorityClass);
}

public sealed record CompetitiveBoostResult(
    bool Success,
    double EffectiveTimerResolutionMs,
    string Summary);

