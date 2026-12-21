using System.Diagnostics;
using System.IO;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Gerencia o registro e remoção da tarefa agendada oficial no Windows Task Scheduler (schtasks.exe)
/// para iniciar o GMZ Opt no logon do usuário com privilégios elevados (/RL HIGHEST) e argumento "--minimized".
/// </summary>
public static class StartupTaskManager
{
    public const string ScheduledTaskName = "GMZOpt_AutoStart";

    public static bool IsStartupTaskRegistered()
    {
        try
        {
            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{ScheduledTaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (proc is null) return false;
            proc.WaitForExit(3500);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static OptimizationResult SetStartupTaskEnabled(bool enable)
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(
                false,
                "Requer privilégios de Administrador para gerenciar tarefas no Agendador do Windows.");
        }

        try
        {
            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    using var current = Process.GetCurrentProcess();
                    exePath = current.MainModule?.FileName;
                }

                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    return new OptimizationResult(false, "Não foi possível localizar o caminho do executável atual.");
                }

                // Escapa aspas internas para /TR "\"C:\...\GMZOpt.exe\" --minimized"
                string taskRunCommand = $"\\\"{exePath}\\\" --minimized";
                string args = $"/Create /TN \"{ScheduledTaskName}\" /TR \"{taskRunCommand}\" /SC ONLOGON /RL HIGHEST /F";

                using Process? proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });

                proc?.WaitForExit(5000);
                bool ok = proc?.ExitCode == 0;

                if (ok)
                {
                    LocalLogger.Info("Tarefa agendada 'GMZOpt_AutoStart' registrada no logon (Highest, --minimized).");
                    return new OptimizationResult(true, "Inicialização automática registrada no Agendador de Tarefas (--minimized).");
                }

                return new OptimizationResult(false, "O Agendador de Tarefas recusou a criação da tarefa.");
            }
            else
            {
                if (!IsStartupTaskRegistered())
                {
                    return new OptimizationResult(true, "Inicialização automática com o Windows desativada.");
                }

                using Process? proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Delete /TN \"{ScheduledTaskName}\" /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });

                proc?.WaitForExit(4000);
                bool ok = proc?.ExitCode == 0 || !IsStartupTaskRegistered();
                LocalLogger.Info("Tarefa agendada 'GMZOpt_AutoStart' removida.");
                return new OptimizationResult(ok, "Inicialização automática removida do Agendador de Tarefas.");
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Falha ao configurar tarefa agendada de inicialização.", ex);
            return new OptimizationResult(false, "Erro ao executar schtasks.exe.");
        }
    }
}
