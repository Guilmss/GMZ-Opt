using System.Diagnostics;
using System.Management;
using System.ServiceProcess;
using GMZOpt.Models;
using Microsoft.Win32;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

public enum SystemTweakId
{
    DisableDeliveryOptimization,
    DisableNicPowerSaving,
    DisableNtfsLastAccess,
    FastKeyboardRepeat,
    DisableXboxGameBarCapture,
    MmcssGamesPriority,
    TcpAckFrequencyOne,
    TcpNoDelayOne
}

/// <summary>
/// Executa e reverte individualmente (ou via perfis rápidos Padrão / Alto Desempenho / Personalizado)
/// os ajustes da Grelha de Sistema V2 em estrito User-Mode, preservando e lendo o estado original em factory_backup.json.
/// </summary>
public sealed class SystemTweaksService
{
    private const string TcpipInterfacesSubKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    private readonly BackupRestoreManager _backupManager;

    public SystemTweaksService(BackupRestoreManager backupManager)
    {
        _backupManager = backupManager;
    }

    public static IReadOnlyList<SystemTweakDefinition> GetDefinitions() => new List<SystemTweakDefinition>
    {
        new(
            SystemTweakId.DisableDeliveryOptimization,
            "Desativar Otimização de Entrega do Windows (DoSvc)",
            "Impede que o Windows utilize sua banda de upload em segundo plano para enviar blocos de atualização P2P a outros PCs.",
            "Não recomendado se: você possui vários computadores na mesma rede local e depende do compartilhamento P2P doméstico para baixar atualizações grandes do Windows/Xbox App mais rápido."),

        new(
            SystemTweakId.DisableNicPowerSaving,
            "Desligar Economia de Energia do Adaptador de Rede",
            "Configura PnPCapabilities no adaptador ativo para evitar micro-suspensões de energia (EEE / Low Power State) na placa de rede.",
            "Não recomendado se: você utiliza notebook frequentemente fora da tomada buscando duração máxima de bateria ou depende de recursos específicos de Wake-on-LAN."),

        new(
            SystemTweakId.DisableNtfsLastAccess,
            "Desligar Registro de Último Acesso do NTFS",
            "Executa 'fsutil behavior set disablelastaccess 1', eliminando gravações extras de metadados a cada leitura de arquivo em SSDs/NVMe.",
            "Não recomendado se: você executa softwares corporativos de arquivamento ou auditoria forense que exigem o carimbo exato de data/hora da última leitura de cada arquivo."),

        new(
            SystemTweakId.FastKeyboardRepeat,
            "Reduzir Atraso de Repetição do Teclado (HKCU)",
            "Define KeyboardDelay=0 e KeyboardSpeed=31 no perfil do usuário atual para resposta imediata de movimentação e atalhos.",
            "Não recomendado se: você prefere digitação pausada no trabalho diário ou costuma manter teclas pressionadas acidentalmente ao escrever textos longos."),

        new(
            SystemTweakId.DisableXboxGameBarCapture,
            "Desligar Gravações em Segundo Plano da Xbox Game Bar",
            "Define AppCaptureEnabled=0 e GameDVR_Enabled=0, liberando o encoder da GPU e evitando perda de quadros por buffer contínuo.",
            "Não recomendado se: você usa diariamente o atalho Win+Alt+G da Xbox Game Bar para salvar clipes instantâneos dos últimos 30 segundos."),

        new(
            SystemTweakId.MmcssGamesPriority,
            "Prioridade Multimídia Oficial MMCSS para Jogos",
            "Configura Tasks\\Games no Registro oficial do Windows (GPU Priority=8, Priority=6, Scheduling=High, SystemResponsiveness=10%).",
            "Não recomendado se: você realiza streaming com codificação por software na CPU (x264) no mesmo PC e nota queda de quadros no OBS quando a CPU atinge 100%."),

        new(
            SystemTweakId.TcpAckFrequencyOne,
            "Rede Granular: Confirmação Imediata TCP (TcpAckFrequency = 1)",
            "Elimina o atraso padrão de até 200 ms do Delayed ACK no Windows, confirmando pacotes de estado de jogo instantaneamente.",
            "Não recomendado se: você joga roteando internet móvel (4G/5G) com franquia de dados muito restrita, pois aumenta sutilmente a contagem de pequenos pacotes ACK."),

        new(
            SystemTweakId.TcpNoDelayOne,
            "Rede Granular: Desativar Nagle's Algorithm (TCPNoDelay = 1)",
            "Impede o empacotamento/retenção em buffer de pacotes TCP pequenos, reduzindo micro-atrasos de comandos em jogos online.",
            "Não recomendado se: a máquina é dedicada exclusivamente a servidor de arquivos pesados (NAS/SMB) sem uso para jogos de tempo real.")
    };

    public async Task<OptimizationResult> ApplySingleTweakAsync(SystemTweakId id, bool enable)
    {
        return await Task.Run(() =>
        {
            FactoryBackupState? backup = _backupManager.LoadFactoryBackup();

            try
            {
                return id switch
                {
                    SystemTweakId.DisableDeliveryOptimization => SetDeliveryOptimizationDisabled(enable, backup),
                    SystemTweakId.DisableNicPowerSaving => SetNicPowerSavingDisabled(enable, backup),
                    SystemTweakId.DisableNtfsLastAccess => SetNtfsLastAccessDisabled(enable, backup),
                    SystemTweakId.FastKeyboardRepeat => SetFastKeyboardRepeat(enable, backup),
                    SystemTweakId.DisableXboxGameBarCapture => SetXboxGameBarCaptureDisabled(enable, backup),
                    SystemTweakId.MmcssGamesPriority => SetMmcssGamesPriority(enable, backup),
                    SystemTweakId.TcpAckFrequencyOne => SetGranularTcpParameter("TcpAckFrequency", enable, backup),
                    SystemTweakId.TcpNoDelayOne => SetGranularTcpParameter("TCPNoDelay", enable, backup),
                    _ => new OptimizationResult(false, "Ajuste desconhecido.")
                };
            }
            catch (Exception ex)
            {
                LocalLogger.Error($"Erro ao aplicar ajuste {id}.", ex);
                return new OptimizationResult(false, $"Falha ao alterar {id} (verifique permissões administrativas).");
            }
        });
    }

    private static OptimizationResult SetDeliveryOptimizationDisabled(bool disable, FactoryBackupState? backup)
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(false, "Requer Administrador para configurar Otimização de Entrega (DoSvc).");
        }

        if (disable)
        {
            using (RegistryKey? policyKey = Registry.LocalMachine.CreateSubKey(BackupRestoreManager.DeliveryOptPolicySubKey))
            {
                // DODownloadMode = 0 (HTTP only, sem P2P em segundo plano)
                policyKey?.SetValue("DODownloadMode", 0, RegistryValueKind.DWord);
            }

            using (RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DoSvc", writable: true))
            {
                svcKey?.SetValue("Start", 3, RegistryValueKind.DWord); // Manual
            }

            try
            {
                using var sc = new ServiceController("DoSvc");
                if (sc.Status == ServiceControllerStatus.Running && sc.CanStop)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(4));
                }
            }
            catch
            {
                // Serviço pode estar ocioso ou protegido temporariamente
            }

            LocalLogger.Info("Ajuste aplicado: Otimização de Entrega P2P (DoSvc) desativada.");
            return new OptimizationResult(true, "Otimização de Entrega P2P (DoSvc) desativada.");
        }
        else
        {
            using (RegistryKey? policyKey = Registry.LocalMachine.OpenSubKey(BackupRestoreManager.DeliveryOptPolicySubKey, writable: true))
            {
                if (policyKey is not null)
                {
                    BackupRestoreManager.RestoreOrDeleteDword(policyKey, "DODownloadMode", backup?.SystemTweaks.OriginalDoDownloadModePolicy);
                }
            }

            if (backup?.SystemTweaks.DoSvcExists == true)
            {
                using RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DoSvc", writable: true);
                svcKey?.SetValue("Start", backup.SystemTweaks.DoSvcOriginalStart, RegistryValueKind.DWord);
            }

            LocalLogger.Info("Ajuste revertido: Otimização de Entrega restaurada ao padrão original.");
            return new OptimizationResult(true, "Otimização de Entrega restaurada ao padrão original.");
        }
    }

    private static OptimizationResult SetNicPowerSavingDisabled(bool disablePowerSaving, FactoryBackupState? backup)
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(false, "Requer Administrador para configurar energia do adaptador de rede.");
        }

        Dictionary<string, (string SubKeyPath, int? PnPCap)> nicMap = BackupRestoreManager.MapAdapterClassPowerSettings();
        int modified = 0;

        using var searcher = new ManagementObjectSearcher(
            "SELECT SettingID FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");

        foreach (ManagementObject mo in searcher.Get().OfType<ManagementObject>())
        {
            string? guid = (mo["SettingID"] as string)?.Trim();
            if (string.IsNullOrWhiteSpace(guid) || !nicMap.TryGetValue(guid, out var classInfo))
            {
                continue;
            }

            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(classInfo.SubKeyPath, writable: true);
            if (classKey is null) continue;

            if (disablePowerSaving)
            {
                // 0x18 (24 decimal) desativa 'Permitir que o computador desligue este dispositivo para economizar energia'
                classKey.SetValue("PnPCapabilities", 24, RegistryValueKind.DWord);
                modified++;
            }
            else
            {
                int? orig = backup?.NetworkAdapters
                    .FirstOrDefault(a => a.InterfaceGuid.Equals(guid, StringComparison.OrdinalIgnoreCase))
                    ?.OriginalPnPCapabilities;

                BackupRestoreManager.RestoreOrDeleteDword(classKey, "PnPCapabilities", orig);
                modified++;
            }
        }

        if (modified == 0)
        {
            return new OptimizationResult(false, "Nenhum adaptador físico compatível encontrado para PnPCapabilities.");
        }

        string msg = disablePowerSaving
            ? "Economia de energia do adaptador de rede desligada (PnPCapabilities=24)."
            : "Gerenciamento de energia do adaptador de rede restaurado.";
        LocalLogger.Info(msg);
        return new OptimizationResult(true, msg);
    }

    private static OptimizationResult SetNtfsLastAccessDisabled(bool disableLastAccess, FactoryBackupState? backup)
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(false, "Requer Administrador para executar fsutil disablelastaccess.");
        }

        int mode = disableLastAccess ? 1 : (backup?.SystemTweaks.OriginalNtfsDisableLastAccessUpdate ?? 2);
        using Process? proc = Process.Start(new ProcessStartInfo
        {
            FileName = "fsutil.exe",
            Arguments = $"behavior set disablelastaccess {mode}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });

        proc?.WaitForExit(3500);
        bool ok = proc?.ExitCode == 0;
        string msg = disableLastAccess
            ? "Registro de último acesso NTFS desativado (fsutil disablelastaccess 1)."
            : "Comportamento original de último acesso NTFS restaurado.";

        if (ok) LocalLogger.Info(msg);
        return new OptimizationResult(ok, ok ? msg : "Não foi possível alterar configuração NTFS via fsutil.");
    }

    private static OptimizationResult SetFastKeyboardRepeat(bool enableFast, FactoryBackupState? backup)
    {
        string targetDelay = enableFast
            ? "0"
            : (string.IsNullOrWhiteSpace(backup?.SystemTweaks.OriginalKeyboardDelay) ? "1" : backup!.SystemTweaks.OriginalKeyboardDelay!);

        string targetSpeed = enableFast
            ? "31"
            : (string.IsNullOrWhiteSpace(backup?.SystemTweaks.OriginalKeyboardSpeed) ? "31" : backup!.SystemTweaks.OriginalKeyboardSpeed!);

        using RegistryKey? kbKey = Registry.CurrentUser.OpenSubKey(BackupRestoreManager.KeyboardControlSubKey, writable: true);
        if (kbKey is null)
        {
            return new OptimizationResult(false, "Não foi possível acessar HKCU\\Control Panel\\Keyboard.");
        }

        kbKey.SetValue("KeyboardDelay", targetDelay, RegistryValueKind.String);
        kbKey.SetValue("KeyboardSpeed", targetSpeed, RegistryValueKind.String);

        int d = int.TryParse(targetDelay, out int parsedD) ? parsedD : 1;
        int s = int.TryParse(targetSpeed, out int parsedS) ? parsedS : 31;
        NativeUserModeInterop.ApplyKeyboardParametersLive(d, s);

        string msg = enableFast
            ? "Repetição rápida do teclado ativada (KeyboardDelay=0, KeyboardSpeed=31)."
            : "Atraso e velocidade originais do teclado restaurados.";
        LocalLogger.Info(msg);
        return new OptimizationResult(true, msg);
    }

    private static OptimizationResult SetXboxGameBarCaptureDisabled(bool disableCapture, FactoryBackupState? backup)
    {
        if (disableCapture)
        {
            using (RegistryKey? dvrKey = Registry.CurrentUser.CreateSubKey(BackupRestoreManager.GameDvrSubKey))
            {
                dvrKey?.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
            }

            using (RegistryKey? gcsKey = Registry.CurrentUser.CreateSubKey(BackupRestoreManager.GameConfigStoreSubKey))
            {
                gcsKey?.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
            }

            LocalLogger.Info("Gravação em segundo plano da Xbox Game Bar desativada (AppCaptureEnabled=0).");
            return new OptimizationResult(true, "Gravações em segundo plano da Xbox Game Bar desligadas.");
        }
        else
        {
            using (RegistryKey? dvrKey = Registry.CurrentUser.OpenSubKey(BackupRestoreManager.GameDvrSubKey, writable: true))
            {
                if (dvrKey is not null)
                {
                    BackupRestoreManager.RestoreOrDeleteDword(dvrKey, "AppCaptureEnabled", backup?.MultimediaProfile.AppCaptureEnabled);
                }
            }

            using (RegistryKey? gcsKey = Registry.CurrentUser.OpenSubKey(BackupRestoreManager.GameConfigStoreSubKey, writable: true))
            {
                if (gcsKey is not null)
                {
                    BackupRestoreManager.RestoreOrDeleteDword(gcsKey, "GameDVR_Enabled", backup?.MultimediaProfile.GameDvrEnabled);
                }
            }

            LocalLogger.Info("Configuração original da Xbox Game Bar restaurada.");
            return new OptimizationResult(true, "Configuração original da Xbox Game Bar restaurada.");
        }
    }

    private static OptimizationResult SetMmcssGamesPriority(bool enablePriority, FactoryBackupState? backup)
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(false, "Requer Administrador para gravar perfil MMCSS no Registro.");
        }

        if (enablePriority)
        {
            using (RegistryKey? mmKey = Registry.LocalMachine.CreateSubKey(BackupRestoreManager.MultimediaProfileSubKey))
            {
                mmKey?.SetValue("SystemResponsiveness", 10, RegistryValueKind.DWord);
                mmKey?.SetValue("NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            }

            using (RegistryKey? gamesKey = Registry.LocalMachine.CreateSubKey(BackupRestoreManager.MmcssGamesSubKey))
            {
                gamesKey?.SetValue("GPU Priority", 8, RegistryValueKind.DWord);
                gamesKey?.SetValue("Priority", 6, RegistryValueKind.DWord);
                gamesKey?.SetValue("Scheduling Category", "High", RegistryValueKind.String);
                gamesKey?.SetValue("SFIO Priority", "High", RegistryValueKind.String);
            }

            LocalLogger.Info("Prioridade multimídia oficial MMCSS para jogos ativada no Registro.");
            return new OptimizationResult(true, "Prioridade multimídia MMCSS (Tasks\\Games) ativada.");
        }
        else
        {
            using (RegistryKey? mmKey = Registry.LocalMachine.OpenSubKey(BackupRestoreManager.MultimediaProfileSubKey, writable: true))
            {
                if (mmKey is not null)
                {
                    BackupRestoreManager.RestoreOrDeleteDword(mmKey, "SystemResponsiveness", backup?.MultimediaProfile.SystemResponsiveness);
                    BackupRestoreManager.RestoreOrDeleteDword(mmKey, "NetworkThrottlingIndex", backup?.MultimediaProfile.NetworkThrottlingIndex);
                }
            }

            using (RegistryKey? gamesKey = Registry.LocalMachine.OpenSubKey(BackupRestoreManager.MmcssGamesSubKey, writable: true))
            {
                if (gamesKey is not null)
                {
                    BackupRestoreManager.RestoreOrDeleteDword(gamesKey, "GPU Priority", backup?.MultimediaProfile.MmcssGamesGpuPriority);
                    BackupRestoreManager.RestoreOrDeleteDword(gamesKey, "Priority", backup?.MultimediaProfile.MmcssGamesPriority);
                    BackupRestoreManager.RestoreOrDeleteString(gamesKey, "Scheduling Category", backup?.MultimediaProfile.MmcssGamesSchedulingCategory);
                    BackupRestoreManager.RestoreOrDeleteString(gamesKey, "SFIO Priority", backup?.MultimediaProfile.MmcssGamesSfioPriority);
                }
            }

            LocalLogger.Info("Perfil MMCSS restaurado ao padrão original.");
            return new OptimizationResult(true, "Perfil multimídia MMCSS restaurado ao padrão original.");
        }
    }

    private static OptimizationResult SetGranularTcpParameter(string valueName, bool enableOne, FactoryBackupState? backup)
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return new OptimizationResult(false, $"Requer Administrador para ajustar {valueName}.");
        }

        int modified = 0;
        using var searcher = new ManagementObjectSearcher(
            "SELECT SettingID FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");

        foreach (ManagementObject mo in searcher.Get().OfType<ManagementObject>())
        {
            string? guid = (mo["SettingID"] as string)?.Trim();
            if (string.IsNullOrWhiteSpace(guid)) continue;

            using RegistryKey? tcpKey = Registry.LocalMachine.OpenSubKey($@"{TcpipInterfacesSubKey}\{guid}", writable: true);
            if (tcpKey is null) continue;

            if (enableOne)
            {
                tcpKey.SetValue(valueName, 1, RegistryValueKind.DWord);
                modified++;
            }
            else
            {
                NetworkDnsBackupEntry? origAdapter = backup?.NetworkAdapters
                    .FirstOrDefault(a => a.InterfaceGuid.Equals(guid, StringComparison.OrdinalIgnoreCase));

                int? origVal = valueName.Equals("TcpAckFrequency", StringComparison.OrdinalIgnoreCase)
                    ? origAdapter?.OriginalTcpAckFrequency
                    : origAdapter?.OriginalTcpNoDelay;

                BackupRestoreManager.RestoreOrDeleteDword(tcpKey, valueName, origVal);
                modified++;
            }
        }

        if (modified == 0)
        {
            return new OptimizationResult(false, "Nenhuma interface IP ativa encontrada.");
        }

        string msg = enableOne
            ? $"Parâmetro de rede {valueName} = 1 aplicado na interface ativa."
            : $"Parâmetro de rede {valueName} revertido ao estado original.";
        LocalLogger.Info(msg);
        return new OptimizationResult(true, msg);
    }
}

public sealed record SystemTweakDefinition(
    SystemTweakId Id,
    string Title,
    string Description,
    string NotRecommendedIfText);
