using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Motor de Automação de Memória RAM e Lista de Permissões (Allowlist) em estrito User-Mode:
/// - Rotina Automática 1: Executa Purge da Standby List (NtSetSystemInformation) ao detectar início de processo de jogo.
/// - Rotina Automática 2: Executa Purge da Standby List quando o uso de RAM ultrapassa o percentual configurado (c/ cooldown).
/// - Otimização opcional de Working Set de apps ociosos respeitando rigorosamente a Lista de Permissões (Discord, OBS, Browser)
///   e JAMAIS tocando em processos de jogos, Anti-Cheats ou serviços do sistema (Zero SetPriorityClass / Zero SetProcessAffinityMask).
/// </summary>
public sealed class MemoryAutomationService : IDisposable
{
    private static readonly TimeSpan ThresholdCooldown = TimeSpan.FromMinutes(3);

    // Processos críticos do sistema e anti-cheats que jamais são tocados em qualquer hipótese
    private static readonly HashSet<string> HardProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services", "lsass",
        "svchost", "winlogon", "dwm", "explorer", "audiodg", "fontdrvhost", "sihost",
        "taskhostw", "ctfmon", "SecurityHealthService", "MsMpEng", "GMZOpt",
        "vgk", "vgc", "RiotClientServices", "EasyAntiCheat", "EasyAntiCheat_EOS",
        "BEService", "BEDaisy", "faceitclient", "faceitservice", "Ricochet"
    };

    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly HashSet<string> _currentlyRunningGames = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastThresholdPurgeUtc = DateTime.MinValue;
    private bool _disposed;

    public string LastAutomationEventText { get; private set; } = "Nenhuma limpeza automática disparada nesta sessão.";
    public int SessionPurgeCount { get; private set; }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Avaliado periodicamente pelo loop leve da aplicação quando uma das rotinas automáticas está ativa.
    /// </summary>
    public MemoryAutomationTickResult EvaluateAutomationTick(
        bool autoPurgeOnGameStart,
        bool autoPurgeOnRamThreshold,
        int ramThresholdPercent,
        IReadOnlyCollection<string> trackedGameExecutables)
    {
        if (_disposed || (!autoPurgeOnGameStart && !autoPurgeOnRamThreshold))
        {
            return new MemoryAutomationTickResult(false, string.Empty);
        }

        // 1. Detectar início de processo de jogo (transição de não-rodando -> rodando, sem OpenProcess no jogo)
        if (autoPurgeOnGameStart && trackedGameExecutables.Count > 0)
        {
            string? newlyStartedGame = DetectNewlyStartedGameSafe(trackedGameExecutables);
            if (!string.IsNullOrEmpty(newlyStartedGame))
            {
                bool ok = NativeUserModeInterop.PurgeStandbyListOnly();
                if (ok)
                {
                    SessionPurgeCount++;
                    string msg = $"[{DateTime.Now:HH:mm:ss}] Standby List limpa automaticamente ao detectar início de '{newlyStartedGame}'.";
                    LastAutomationEventText = msg;
                    LocalLogger.Info($"Automação RAM: Standby List limpa no início do jogo {newlyStartedGame}.");
                    return new MemoryAutomationTickResult(true, msg);
                }
            }
        }
        else
        {
            _currentlyRunningGames.Clear();
        }

        // 2. Verificar se o uso físico de RAM ultrapassou o limite configurado (respeitando cooldown de 3 min)
        if (autoPurgeOnRamThreshold)
        {
            int clampedThreshold = Math.Clamp(ramThresholdPercent, 60, 98);
            (uint currentRamLoad, _, _) = NativeUserModeInterop.QueryMemoryUsage();

            if (currentRamLoad >= clampedThreshold &&
                (DateTime.UtcNow - _lastThresholdPurgeUtc) >= ThresholdCooldown)
            {
                _lastThresholdPurgeUtc = DateTime.UtcNow;
                bool ok = NativeUserModeInterop.PurgeStandbyListOnly();
                if (ok)
                {
                    SessionPurgeCount++;
                    string msg = $"[{DateTime.Now:HH:mm:ss}] Standby List limpa automaticamente (RAM atingiu {currentRamLoad}% ≥ {clampedThreshold}%).";
                    LastAutomationEventText = msg;
                    LocalLogger.Info($"Automação RAM: Standby List limpa por limite de uso ({currentRamLoad}% >= {clampedThreshold}%).");
                    return new MemoryAutomationTickResult(true, msg);
                }
            }
        }

        return new MemoryAutomationTickResult(false, string.Empty);
    }

    public OptimizationResult ExecuteManualStandbyPurge()
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(false, "Requer Administrador para limpar a Standby List.");
        }

        (_, double usedBefore, _) = NativeUserModeInterop.QueryMemoryUsage();
        bool ok = NativeUserModeInterop.PurgeStandbyListOnly();
        if (ok)
        {
            SessionPurgeCount++;
            string stamp = $"[{DateTime.Now:HH:mm:ss}] Purge manual da Standby List concluído (Working Sets intactos).";
            LastAutomationEventText = stamp;
            LocalLogger.Info($"Memória: Purge manual da Standby List executado (RAM ativa antes: {usedBefore:0.1} GB).");
            return new OptimizationResult(true, "Standby List limpa via NtSetSystemInformation (apps abertos preservados)!");
        }

        return new OptimizationResult(false, "Não foi possível limpar a Standby List.");
    }

    /// <summary>
    /// Reduz o Working Set apenas de processos secundários da sessão do usuário atual,
    /// ignorando estritamente todos os aplicativos da Lista de Permissões (Discord, OBS, Navegador),
    /// todos os jogos cadastrados e todos os processos do sistema / Anti-Cheats.
    /// </summary>
    public async Task<OptimizationResult> TrimIdleAppsRespectingAllowlistAsync(
        IReadOnlyCollection<string> allowlistExecutables,
        IReadOnlyCollection<string> gameExecutables)
    {
        return await Task.Run(() =>
        {
            var allowSet = new HashSet<string>(
                allowlistExecutables.Select(e => Path.GetFileNameWithoutExtension(e.Trim())),
                StringComparer.OrdinalIgnoreCase);

            var gameSet = new HashSet<string>(
                gameExecutables.Select(e => Path.GetFileNameWithoutExtension(e.Trim())),
                StringComparer.OrdinalIgnoreCase);

            int currentSessionId;
            using (var self = Process.GetCurrentProcess())
            {
                currentSessionId = self.SessionId;
            }

            (_, double usedBefore, _) = NativeUserModeInterop.QueryMemoryUsage();
            int trimmedCount = 0;
            int protectedSkipped = 0;

            Process[] allProcesses = Process.GetProcesses();
            foreach (Process proc in allProcesses)
            {
                try
                {
                    if (proc.SessionId != currentSessionId)
                    {
                        continue;
                    }

                    string name = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(name) ||
                        HardProtectedProcesses.Contains(name) ||
                        gameSet.Contains(name))
                    {
                        continue;
                    }

                    if (allowSet.Contains(name))
                    {
                        protectedSkipped++;
                        continue;
                    }

                    // Abre handle estrito de cota (0x0100 | 0x1000) em vez de proc.Handle (que usa PROCESS_ALL_ACCESS)
                    IntPtr hQuota = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, proc.Id);
                    if (hQuota != IntPtr.Zero)
                    {
                        try
                        {
                            if (K32EmptyWorkingSet(hQuota))
                            {
                                trimmedCount++;
                            }
                        }
                        finally
                        {
                            _ = CloseHandle(hQuota);
                        }
                    }
                }
                catch
                {
                    // Ignora processos protegidos sem elevar privilégios invasivos
                }
                finally
                {
                    try { proc.Dispose(); } catch { /* Ignora */ }
                }
            }

            _ = NativeUserModeInterop.PurgeStandbyListOnly();
            SessionPurgeCount++;

            (_, double usedAfter, _) = NativeUserModeInterop.QueryMemoryUsage();
            double deltaMb = Math.Max(0, (usedBefore - usedAfter) * 1024.0);

            string summary =
                $"Memória otimizada (~{deltaMb:0} MB liberados • {trimmedCount} apps ociosos ajustados • {protectedSkipped} na Lista de Permissões preservados).";
            LastAutomationEventText = $"[{DateTime.Now:HH:mm:ss}] {summary}";
            LocalLogger.Info(summary);

            return new OptimizationResult(true, summary);
        });
    }

    private string? DetectNewlyStartedGameSafe(IReadOnlyCollection<string> trackedGameExecutables)
    {
        string? newlyDetected = null;
        var activeNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Process[]? snapshot = null;
        try
        {
            snapshot = Process.GetProcesses();
            var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in snapshot)
            {
                try { runningNames.Add(p.ProcessName); } catch { /* Ignora */ }
            }

            foreach (string exe in trackedGameExecutables)
            {
                string noExt = Path.GetFileNameWithoutExtension(exe);
                if (!string.IsNullOrWhiteSpace(noExt) && runningNames.Contains(noExt))
                {
                    activeNow.Add(exe);
                    if (!_currentlyRunningGames.Contains(exe) && newlyDetected is null)
                    {
                        newlyDetected = exe;
                    }
                }
            }
        }
        catch
        {
            // Ignora falha transitória
        }
        finally
        {
            if (snapshot is not null)
            {
                foreach (Process p in snapshot)
                {
                    try { p.Dispose(); } catch { /* Ignora */ }
                }
            }
        }

        _currentlyRunningGames.Clear();
        foreach (string g in activeNow)
        {
            _currentlyRunningGames.Add(g);
        }

        return newlyDetected;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

public sealed record MemoryAutomationTickResult(bool Triggered, string EventMessage);
