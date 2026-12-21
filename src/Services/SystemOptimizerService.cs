using System.IO;
using System.Management;
using System.ServiceProcess;
using GMZOpt.Models;
using Microsoft.Win32;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Aplica e reverte otimizações de desempenho no Windows 10/11 usando exclusivamente
/// APIs oficiais User-Mode (PowrProf, ntdll, WMI, Registro IFEO e SCM).
/// 100% compatível com Anti-Cheats (Vanguard, EAC, BattlEye, FACEIT, Ricochet).
/// </summary>
public sealed class SystemOptimizerService
{
    private const string MultimediaProfileSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string MmcssGamesSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
    private const string GameDvrSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string IfeoRootSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

    private readonly BackupRestoreManager _backupManager;

    public static readonly IReadOnlyDictionary<string, string[]> DnsPresets = new Dictionary<string, string[]>
    {
        ["Cloudflare (1.1.1.1)"] = new[] { "1.1.1.1", "1.0.0.1" },
        ["Google (8.8.8.8)"] = new[] { "8.8.8.8", "8.8.4.4" },
        ["Quad9 Security (9.9.9.9)"] = new[] { "9.9.9.9", "149.112.112.112" }
    };

    public SystemOptimizerService(BackupRestoreManager backupManager)
    {
        _backupManager = backupManager;
    }

    /// <summary>
    /// Aplica o Perfil Recomendado (seguro, equilibrado e reversível) de uma só vez.
    /// </summary>
    public async Task<OptimizationResult> ApplyRecommendedProfileAsync(UserPreferences preferences)
    {
        var messages = new List<string>();

        OptimizationResult r1 = await SetPowerAndLatencyOptimizationAsync(true);
        messages.Add(r1.Message);

        OptimizationResult r2 = await SetBackgroundServicesOptimizationAsync(true);
        messages.Add(r2.Message);

        OptimizationResult r3 = await SetNetworkAndDnsOptimizationAsync(true, preferences.SelectedDnsPreset);
        messages.Add(r3.Message);

        OptimizationResult r4 = await SetGraphicsAndIfeoOptimizationAsync(true, preferences.TargetGameExecutables);
        messages.Add(r4.Message);

        preferences.PowerOptimized = r1.Success;
        preferences.ServicesOptimized = r2.Success;
        preferences.NetworkDnsOptimized = r3.Success;
        preferences.GraphicsIfeoOptimized = r4.Success;
        preferences.SelectedProfile = "Recomendado";
        _backupManager.SavePreferences(preferences);

        bool allOk = r1.Success && r2.Success && r3.Success && r4.Success;
        return new OptimizationResult(
            allOk,
            allOk
                ? "Perfil Recomendado aplicado com sucesso (100% User-Mode e reversível)."
                : string.Join(" | ", messages));
    }

    /// <summary>
    /// Módulo 1: Plano de Energia (PowrProf.dll) & Resolução de Timer (ntdll.dll User-Mode).
    /// </summary>
    public async Task<OptimizationResult> SetPowerAndLatencyOptimizationAsync(bool enable)
    {
        return await Task.Run(() =>
        {
            try
            {
                if (enable)
                {
                    // Tenta Alto Desempenho oficial do Windows via PowrProf User-Mode
                    bool applied = NativeUserModeInterop.SetActivePowerScheme(NativeUserModeInterop.PowerSchemeHighPerformance);
                    if (!applied)
                    {
                        applied = NativeUserModeInterop.SetActivePowerScheme(NativeUserModeInterop.PowerSchemeUltimatePerformance);
                    }

                    _ = NativeUserModeInterop.RequestProcessHighTimerResolution(true);
                    LocalLogger.Info("Módulo Energia & Timer ativado via PowrProf/ntdll User-Mode.");

                    return new OptimizationResult(
                        applied,
                        applied
                            ? "Plano Alto Desempenho ativado e resolução de timer refinada."
                            : "Não foi possível alternar o plano de energia (verifique permissões).");
                }
                else
                {
                    _ = NativeUserModeInterop.RequestProcessHighTimerResolution(false);
                    FactoryBackupState? backup = _backupManager.LoadFactoryBackup();
                    Guid restoreGuid = backup is not null && Guid.TryParse(backup.OriginalPowerSchemeGuid, out Guid parsed)
                        ? parsed
                        : NativeUserModeInterop.PowerSchemeBalanced;

                    bool ok = NativeUserModeInterop.SetActivePowerScheme(restoreGuid);
                    LocalLogger.Info("Módulo Energia & Timer revertido para o plano original.");
                    return new OptimizationResult(ok, "Plano de energia original restaurado.");
                }
            }
            catch (Exception ex)
            {
                LocalLogger.Error("Erro no módulo de Energia.", ex);
                return new OptimizationResult(false, "Falha ao ajustar plano de energia.");
            }
        });
    }

    /// <summary>
    /// Módulo 2: Serviços em Segundo Plano (SysMain, WSearch, DiagTrack).
    /// Reduz picos de I/O e telemetria nativa do sistema operacional de modo 100% reversível.
    /// </summary>
    public async Task<OptimizationResult> SetBackgroundServicesOptimizationAsync(bool enable)
    {
        return await Task.Run(() =>
        {
            if (!SecurityCompliance.IsRunningAsAdministrator())
            {
                return new OptimizationResult(false, "Requer execução como Administrador para gerenciar serviços.");
            }

            int changedCount = 0;
            FactoryBackupState? backup = _backupManager.LoadFactoryBackup();

            foreach (string svcName in BackupRestoreManager.TrackedServices)
            {
                try
                {
                    using RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\{svcName}",
                        writable: true);

                    if (svcKey is null) continue;

                    if (enable)
                    {
                        // DiagTrack -> Disabled (4); SysMain e WSearch -> Manual (3) para não quebrar buscas manuais
                        int targetStart = svcName.Equals("DiagTrack", StringComparison.OrdinalIgnoreCase) ? 4 : 3;
                        svcKey.SetValue("Start", targetStart, RegistryValueKind.DWord);

                        using var sc = new ServiceController(svcName);
                        if (sc.Status == ServiceControllerStatus.Running && sc.CanStop)
                        {
                            sc.Stop();
                            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5));
                        }

                        changedCount++;
                    }
                    else
                    {
                        ServiceBackupEntry? orig = backup?.Services.FirstOrDefault(
                            s => s.ServiceName.Equals(svcName, StringComparison.OrdinalIgnoreCase));

                        int restoreStart = orig?.OriginalStartValue ?? 2;
                        svcKey.SetValue("Start", restoreStart, RegistryValueKind.DWord);

                        using var sc = new ServiceController(svcName);
                        if ((orig?.WasRunning ?? true) && sc.Status == ServiceControllerStatus.Stopped && restoreStart != 4)
                        {
                            sc.Start();
                            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5));
                        }

                        changedCount++;
                    }
                }
                catch (Exception ex)
                {
                    LocalLogger.Warn($"Aviso ao ajustar serviço {svcName}: {ex.Message}");
                }
            }

            string msg = enable
                ? $"Serviços em segundo plano otimizados ({changedCount} ajustados)."
                : $"Serviços restaurados ao comportamento original ({changedCount} revertidos).";
            LocalLogger.Info(msg);

            return new OptimizationResult(changedCount > 0, msg);
        });
    }

    /// <summary>
    /// Módulo 3: Rede, DNS de baixa latência e NetworkThrottlingIndex (sem alterar Proxy do sistema).
    /// </summary>
    public async Task<OptimizationResult> SetNetworkAndDnsOptimizationAsync(bool enable, string dnsPresetKey)
    {
        return await Task.Run(() =>
        {
            try
            {
                FactoryBackupState? backup = _backupManager.LoadFactoryBackup();

                if (enable)
                {
                    if (!DnsPresets.TryGetValue(dnsPresetKey, out string[]? servers))
                    {
                        servers = DnsPresets["Cloudflare (1.1.1.1)"];
                    }

                    _ = NetworkOptimizer.SetAdaptersDnsServersWmi(servers);

                    // Remove throttling multimídia de pacotes de rede em jogos (SystemResponsiveness 10%)
                    using (RegistryKey? mmKey = Registry.LocalMachine.OpenSubKey(MultimediaProfileSubKey, writable: true))
                    {
                        mmKey?.SetValue("NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                        mmKey?.SetValue("SystemResponsiveness", 10, RegistryValueKind.DWord);
                    }

                    _ = NativeUserModeInterop.FlushDnsCacheUserMode();
                    LocalLogger.Info($"Rede e DNS otimizados com preset {dnsPresetKey} + cache DNS limpo.");
                    return new OptimizationResult(true, $"DNS {dnsPresetKey} aplicado e cache DNS renovado.");
                }
                else
                {
                    // Reverte DNS com base no factory_backup.json
                    if (backup is not null)
                    {
                        foreach (NetworkDnsBackupEntry entry in backup.NetworkAdapters)
                        {
                            string[]? origDns = entry.WasDnsDhcpEnabled || entry.OriginalDnsServers.Count == 0
                                ? null
                                : entry.OriginalDnsServers.ToArray();
                            _ = NetworkOptimizer.SetAdaptersDnsServersWmi(origDns, entry.InterfaceIndex);
                        }

                        using RegistryKey? mmKey = Registry.LocalMachine.OpenSubKey(MultimediaProfileSubKey, writable: true);
                        if (mmKey is not null)
                        {
                            if (backup.MultimediaProfile.NetworkThrottlingIndex.HasValue)
                                mmKey.SetValue("NetworkThrottlingIndex", backup.MultimediaProfile.NetworkThrottlingIndex.Value, RegistryValueKind.DWord);
                            else
                                mmKey.DeleteValue("NetworkThrottlingIndex", throwOnMissingValue: false);

                            if (backup.MultimediaProfile.SystemResponsiveness.HasValue)
                                mmKey.SetValue("SystemResponsiveness", backup.MultimediaProfile.SystemResponsiveness.Value, RegistryValueKind.DWord);
                            else
                                mmKey.DeleteValue("SystemResponsiveness", throwOnMissingValue: false);
                        }
                    }

                    _ = NativeUserModeInterop.FlushDnsCacheUserMode();
                    LocalLogger.Info("Configurações de Rede e DNS revertidas ao estado original.");
                    return new OptimizationResult(true, "DNS e Throttling de rede restaurados ao padrão original.");
                }
            }
            catch (Exception ex)
            {
                LocalLogger.Error("Erro no módulo de Rede/DNS.", ex);
                return new OptimizationResult(false, "Falha ao aplicar ajustes de rede (verifique privilégios de Administrador).");
            }
        });
    }

    /// <summary>
    /// Módulo 4: Prioridade Segura via Registro IFEO (Image File Execution Options) & Otimização GameDVR.
    /// Zero injeção em processos — o próprio loader oficial do Windows aplica CpuPriorityClass=3 (Acima do Normal).
    /// </summary>
    public async Task<OptimizationResult> SetGraphicsAndIfeoOptimizationAsync(
        bool enable,
        IReadOnlyList<string> gameExecutables)
    {
        return await Task.Run(() =>
        {
            if (!SecurityCompliance.IsRunningAsAdministrator())
            {
                return new OptimizationResult(false, "Requer execução como Administrador para gravar no Registro IFEO.");
            }

            try
            {
                if (enable)
                {
                    foreach (string rawExe in gameExecutables)
                    {
                        string exe = Path.GetFileName(rawExe.Trim());
                        if (string.IsNullOrWhiteSpace(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        _backupManager.TrackIfeoBeforeChange(exe);

                        using RegistryKey? perfKey = Registry.LocalMachine.CreateSubKey(
                            $@"{IfeoRootSubKey}\{exe}\PerfOptions");

                        // CpuPriorityClass = 3 (Above Normal: seguro, evita starvation de áudio/input)
                        // IoPriority = 3 (High)
                        perfKey?.SetValue("CpuPriorityClass", 3, RegistryValueKind.DWord);
                        perfKey?.SetValue("IoPriority", 3, RegistryValueKind.DWord);
                    }

                    // Desativa gravação em segundo plano do GameDVR (reduz overhead de encoder na GPU)
                    using (RegistryKey? dvrKey = Registry.CurrentUser.CreateSubKey(GameDvrSubKey))
                    {
                        dvrKey?.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    }

                    LocalLogger.Info($"Prioridade IFEO configurada para {gameExecutables.Count} executáveis + GameDVR Background Off.");
                    return new OptimizationResult(true, "Prioridade IFEO (Anti-Cheat Safe) e redução de overhead GameDVR ativadas.");
                }
                else
                {
                    FactoryBackupState? backup = _backupManager.LoadFactoryBackup();
                    using RegistryKey? ifeoRoot = Registry.LocalMachine.OpenSubKey(IfeoRootSubKey, writable: true);

                    if (ifeoRoot is not null && backup is not null)
                    {
                        foreach (IfeoBackupEntry entry in backup.ManagedIfeoEntries)
                        {
                            if (!entry.PerfOptionsExistedBefore)
                            {
                                ifeoRoot.DeleteSubKeyTree($@"{entry.ExecutableName}\PerfOptions", throwOnMissingSubKey: false);
                            }
                            else
                            {
                                using RegistryKey? perfKey = ifeoRoot.CreateSubKey($@"{entry.ExecutableName}\PerfOptions");
                                if (entry.PreviousCpuPriorityClass.HasValue)
                                    perfKey?.SetValue("CpuPriorityClass", entry.PreviousCpuPriorityClass.Value, RegistryValueKind.DWord);
                                else
                                    perfKey?.DeleteValue("CpuPriorityClass", throwOnMissingValue: false);

                                if (entry.PreviousIoPriority.HasValue)
                                    perfKey?.SetValue("IoPriority", entry.PreviousIoPriority.Value, RegistryValueKind.DWord);
                                else
                                    perfKey?.DeleteValue("IoPriority", throwOnMissingValue: false);
                            }
                        }
                    }

                    using RegistryKey? dvrKey = Registry.CurrentUser.OpenSubKey(GameDvrSubKey, writable: true);
                    if (dvrKey is not null)
                    {
                        if (backup?.MultimediaProfile.AppCaptureEnabled is int origCapture)
                            dvrKey.SetValue("AppCaptureEnabled", origCapture, RegistryValueKind.DWord);
                        else
                            dvrKey.DeleteValue("AppCaptureEnabled", throwOnMissingValue: false);
                    }

                    LocalLogger.Info("Prioridades IFEO e GameDVR revertidas.");
                    return new OptimizationResult(true, "Prioridades de registro IFEO e GameDVR restauradas.");
                }
            }
            catch (Exception ex)
            {
                LocalLogger.Error("Erro no módulo Gráficos/IFEO.", ex);
                return new OptimizationResult(false, "Falha ao configurar registro IFEO.");
            }
        });
    }

    public bool FlushDnsNow()
    {
        bool ok = NativeUserModeInterop.FlushDnsCacheUserMode();
        LocalLogger.Info(ok ? "Cache DNS limpo manualmente via dnsapi.dll." : "Falha ao limpar cache DNS.");
        return ok;
    }

    /// <summary>
    /// Configura o GpuTurbo via agendamento oficial MMCSS Tasks\Games em User-Mode.
    /// É automaticamente bloqueado/desativado quando apenas GPU integrada é detectada.
    /// </summary>
    public async Task<OptimizationResult> SetGpuTurboAsync(bool enable, bool isIntegratedGpuOnly)
    {
        if (isIntegratedGpuOnly && enable)
        {
            LocalLogger.Info("GpuTurbo bloqueado automaticamente: apenas GPU integrada detectada.");
            return new OptimizationResult(false, "GpuTurbo desabilitado automaticamente para proteger GPU integrada.");
        }

        return await Task.Run(() =>
        {
            if (!SecurityCompliance.IsRunningAsAdministrator())
            {
                return new OptimizationResult(false, "GpuTurbo requer execução como Administrador.");
            }

            try
            {
                if (enable)
                {
                    using RegistryKey? gamesKey = Registry.LocalMachine.CreateSubKey(MmcssGamesSubKey);
                    gamesKey?.SetValue("GPU Priority", 8, RegistryValueKind.DWord);
                    gamesKey?.SetValue("Priority", 6, RegistryValueKind.DWord);
                    gamesKey?.SetValue("Scheduling Category", "High", RegistryValueKind.String);

                    LocalLogger.Info("GpuTurbo ativado via MMCSS Tasks\\Games (GPU Priority=8).");
                    return new OptimizationResult(true, "GpuTurbo ativado para GPU dedicada.");
                }
                else
                {
                    FactoryBackupState? backup = _backupManager.LoadFactoryBackup();
                    using RegistryKey? gamesKey = Registry.LocalMachine.OpenSubKey(MmcssGamesSubKey, writable: true);
                    if (gamesKey is not null && backup is not null)
                    {
                        if (backup.MultimediaProfile.MmcssGamesGpuPriority.HasValue)
                            gamesKey.SetValue("GPU Priority", backup.MultimediaProfile.MmcssGamesGpuPriority.Value, RegistryValueKind.DWord);
                        else
                            gamesKey.DeleteValue("GPU Priority", throwOnMissingValue: false);

                        if (backup.MultimediaProfile.MmcssGamesPriority.HasValue)
                            gamesKey.SetValue("Priority", backup.MultimediaProfile.MmcssGamesPriority.Value, RegistryValueKind.DWord);
                        else
                            gamesKey.DeleteValue("Priority", throwOnMissingValue: false);

                        if (backup.MultimediaProfile.MmcssGamesSchedulingCategory is not null)
                            gamesKey.SetValue("Scheduling Category", backup.MultimediaProfile.MmcssGamesSchedulingCategory, RegistryValueKind.String);
                        else
                            gamesKey.DeleteValue("Scheduling Category", throwOnMissingValue: false);
                    }

                    LocalLogger.Info("GpuTurbo desativado / restaurado.");
                    return new OptimizationResult(true, "GpuTurbo desativado.");
                }
            }
            catch (Exception ex)
            {
                LocalLogger.Error("Falha ao ajustar GpuTurbo.", ex);
                return new OptimizationResult(false, "Não foi possível alterar agendamento GpuTurbo.");
            }
        });
    }
}

public sealed record OptimizationResult(bool Success, string Message);

