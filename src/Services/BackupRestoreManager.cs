using System.Diagnostics;
using System.IO;
using System.Management;
using System.ServiceProcess;
using System.Text.Json;
using GMZOpt.Models;
using Microsoft.Win32;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Gerencia o snapshot original de fábrica (%LOCALAPPDATA%\GMZOpt\factory_backup.json),
/// a criação assíncrona de Ponto de Restauração do Windows na primeira execução
/// e a reversão completa de todas as configurações do Windows ("Restaurar Padrão Original"),
/// incluindo todos os ajustes da Grelha de Sistema V2 (DoSvc, NIC Power, NTFS, Teclado, Game Bar, MMCSS e TCP).
/// </summary>
public sealed class BackupRestoreManager
{
    public static readonly string[] TrackedServices = { "SysMain", "WSearch", "DiagTrack" };

    public const string NicClassGuidSubKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    public const string DeliveryOptPolicySubKey = @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization";
    public const string NtfsFileSystemSubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    public const string KeyboardControlSubKey = @"Control Panel\Keyboard";
    public const string MultimediaProfileSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    public const string MmcssGamesSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
    public const string GameConfigStoreSubKey = @"System\GameConfigStore";
    public const string GameDvrSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
    public const string IfeoRootSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public bool FactoryBackupExists => File.Exists(SecurityCompliance.FactoryBackupFilePath);

    public async Task<(FactoryBackupState State, bool WasCreatedNow)> EnsureFirstRunBackupAsync()
    {
        if (FactoryBackupExists)
        {
            FactoryBackupState? existing = LoadFactoryBackup();
            if (existing is not null)
            {
                if (!existing.SystemTweaks.CapturedV2)
                {
                    await Task.Run(() => PopulateV2SupplementalBackup(existing));
                    SaveFactoryBackup(existing);
                }
                return (existing, false);
            }
        }

        LocalLogger.Info("Primeira execução detectada (factory_backup.json ausente). Capturando estado original do Windows...");

        FactoryBackupState snapshot = await Task.Run(CaptureOriginalSystemState);
        SaveFactoryBackup(snapshot);

        _ = CreateWindowsRestorePointAsync(snapshot);

        return (snapshot, true);
    }

    public FactoryBackupState? LoadFactoryBackup()
    {
        try
        {
            string path = SecurityCompliance.FactoryBackupFilePath;
            if (!File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<FactoryBackupState>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Falha ao ler factory_backup.json.", ex);
            return null;
        }
    }

    public void SaveFactoryBackup(FactoryBackupState state)
    {
        string path = SecurityCompliance.FactoryBackupFilePath;
        SecurityCompliance.EnforceStorageBoundary(path);

        state.IntegritySha256 = string.Empty;
        string canonicalJson = JsonSerializer.Serialize(state, JsonOptions);
        state.IntegritySha256 = SecurityCompliance.ComputeSha256(canonicalJson);

        string finalJson = JsonSerializer.Serialize(state, JsonOptions);
        string tempPath = path + ".tmp";
        SecurityCompliance.EnforceStorageBoundary(tempPath);

        File.WriteAllText(tempPath, finalJson);
        File.Move(tempPath, path, overwrite: true);
    }

    public UserPreferences LoadPreferences()
    {
        try
        {
            string path = SecurityCompliance.PreferencesFilePath;
            if (!File.Exists(path))
            {
                return new UserPreferences();
            }

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<UserPreferences>(json, JsonOptions) ?? new UserPreferences();
        }
        catch
        {
            return new UserPreferences();
        }
    }

    public void SavePreferences(UserPreferences preferences)
    {
        string path = SecurityCompliance.PreferencesFilePath;
        SecurityCompliance.EnforceStorageBoundary(path);

        string json = JsonSerializer.Serialize(preferences, JsonOptions);
        File.WriteAllText(path, json);
    }

    public void TrackIfeoBeforeChange(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName)) return;

        FactoryBackupState? backup = LoadFactoryBackup();
        if (backup is null) return;

        if (backup.ManagedIfeoEntries.Any(e => e.ExecutableName.Equals(executableName, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var entry = new IfeoBackupEntry { ExecutableName = executableName };
        try
        {
            using RegistryKey? perfKey = Registry.LocalMachine.OpenSubKey($@"{IfeoRootSubKey}\{executableName}\PerfOptions", writable: false);
            if (perfKey is not null)
            {
                entry.PerfOptionsExistedBefore = true;
                entry.PreviousCpuPriorityClass = perfKey.GetValue("CpuPriorityClass") as int?;
                entry.PreviousIoPriority = perfKey.GetValue("IoPriority") as int?;
            }
        }
        catch
        {
            // Ignora se inacessível
        }

        backup.ManagedIfeoEntries.Add(entry);
        SaveFactoryBackup(backup);
    }

    public async Task<bool> CreateWindowsRestorePointAsync(FactoryBackupState? stateToUpdate = null)
    {
        return await Task.Run(() =>
        {
            bool created = false;
            string statusMessage;

            try
            {
                if (!SecurityCompliance.IsRunningAsAdministrator())
                {
                    statusMessage = "Ignorado (execução sem elevação administrativa).";
                    LocalLogger.Warn($"Ponto de Restauração: {statusMessage}");
                }
                else
                {
                    var scope = new ManagementScope(@"\\localhost\root\default");
                    scope.Connect();

                    using var restoreClass = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
                    using ManagementBaseObject inParams = restoreClass.GetMethodParameters("CreateRestorePoint");
                    inParams["Description"] = "GMZOpt - Backup Original Antes da Otimizacao";
                    inParams["RestorePointType"] = 12; // MODIFY_SETTINGS
                    inParams["EventType"] = 100;       // BEGIN_SYSTEM_CHANGE

                    using ManagementBaseObject? outParams = restoreClass.InvokeMethod("CreateRestorePoint", inParams, null);
                    uint returnValue = outParams?["ReturnValue"] is uint rv ? rv : 1u;

                    if (returnValue == 0)
                    {
                        created = true;
                        statusMessage = "Ponto de Restauração do Windows criado com sucesso.";
                        LocalLogger.Info(statusMessage);
                    }
                    else
                    {
                        statusMessage = $"Proteção do Sistema indisponível ou restrita pelo Windows (código {returnValue}). Backup JSON ativo.";
                        LocalLogger.Warn(statusMessage);
                    }
                }
            }
            catch (Exception ex)
            {
                statusMessage = "Proteção do Sistema desativada no Windows. Backup JSON local garantido.";
                LocalLogger.Warn($"Ponto de Restauração não criado: {ex.Message}");
            }

            if (stateToUpdate is not null)
            {
                stateToUpdate.RestorePointAttempted = true;
                stateToUpdate.RestorePointCreated = created;
                stateToUpdate.RestorePointStatus = statusMessage;
                try
                {
                    SaveFactoryBackup(stateToUpdate);
                }
                catch
                {
                    // Ignora conflito concorrente
                }
            }

            return created;
        });
    }

    public async Task<RestoreReport> RestoreFactoryDefaultsAsync(bool wipeLocalAppData)
    {
        return await Task.Run(() =>
        {
            var steps = new List<string>();
            var warnings = new List<string>();

            FactoryBackupState? backup = LoadFactoryBackup();
            if (backup is null)
            {
                warnings.Add("Arquivo factory_backup.json não encontrado. Revertendo para padrões seguros do Windows.");
                backup = BuildSafeWindowsFallbackState();
            }

            LocalLogger.Info("Iniciando restauração completa do padrão original de fábrica...");

            // 1. Restaurar Plano de Energia e Subconfigurações de CPU (PowrProf)
            if (Guid.TryParse(backup.OriginalPowerSchemeGuid, out Guid originalPowerGuid))
            {
                if (backup.OriginalPerfBoostModeAc.HasValue && backup.OriginalPerfBoostModeDc.HasValue)
                {
                    _ = NativeUserModeInterop.WriteProcessorPowerSetting(
                        originalPowerGuid,
                        NativeUserModeInterop.PowerSettingPerfBoostMode,
                        backup.OriginalPerfBoostModeAc.Value,
                        backup.OriginalPerfBoostModeDc.Value);
                }

                if (backup.OriginalCoreParkingMinCoresAc.HasValue && backup.OriginalCoreParkingMinCoresDc.HasValue)
                {
                    _ = NativeUserModeInterop.WriteProcessorPowerSetting(
                        originalPowerGuid,
                        NativeUserModeInterop.PowerSettingCoreParkingMinCores,
                        backup.OriginalCoreParkingMinCoresAc.Value,
                        backup.OriginalCoreParkingMinCoresDc.Value);
                }

                if (NativeUserModeInterop.SetActivePowerScheme(originalPowerGuid))
                {
                    steps.Add($"Plano de energia e boost/core parking restaurados: {backup.OriginalPowerSchemeName}");
                }
                else
                {
                    warnings.Add("Não foi possível restaurar o plano de energia original.");
                }
            }

            _ = NativeUserModeInterop.RequestProcessHighTimerResolution(false);

            // 2. Restaurar Serviços (SysMain, WSearch, DiagTrack)
            foreach (ServiceBackupEntry svc in backup.Services)
            {
                if (!svc.Exists) continue;

                try
                {
                    using RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\{svc.ServiceName}",
                        writable: true);

                    if (svcKey is not null)
                    {
                        svcKey.SetValue("Start", svc.OriginalStartValue, RegistryValueKind.DWord);
                        if (svc.OriginalDelayedAutoStart.HasValue)
                        {
                            svcKey.SetValue("DelayedAutostart", svc.OriginalDelayedAutoStart.Value, RegistryValueKind.DWord);
                        }
                    }

                    using var controller = new ServiceController(svc.ServiceName);
                    if (svc.WasRunning && controller.Status == ServiceControllerStatus.Stopped && svc.OriginalStartValue != 4)
                    {
                        controller.Start();
                        controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5));
                    }
                    else if (!svc.WasRunning && controller.Status == ServiceControllerStatus.Running && controller.CanStop)
                    {
                        controller.Stop();
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5));
                    }

                    steps.Add($"Serviço {svc.ServiceName} restaurado (Start={svc.OriginalStartValue}).");
                }
                catch (Exception ex)
                {
                    warnings.Add($"Aviso ao restaurar serviço {svc.ServiceName}: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
                }
            }

            // 3. Restaurar Rede / DNS / Nagle TCP / Economia de Energia NIC
            RestoreNetworkDnsAndAdapterSettings(backup.NetworkAdapters, steps, warnings);

            // 4. Restaurar Multimedia SystemProfile, MMCSS & GameDVR
            RestoreMultimediaAndGameDvr(backup.MultimediaProfile, steps, warnings);

            // 5. Restaurar Grelha de Ajustes de Sistema V2 (DoSvc, NTFS LastAccess, Teclado)
            RestoreV2SystemTweaks(backup.SystemTweaks, steps, warnings);

            // 6. Restaurar / Limpar entradas IFEO criadas pelo GMZOpt
            RestoreIfeoEntries(backup.ManagedIfeoEntries, steps, warnings);

            _ = NativeUserModeInterop.FlushDnsCacheUserMode();

            if (!wipeLocalAppData)
            {
                UserPreferences prefs = LoadPreferences();
                prefs.PowerOptimized = false;
                prefs.ServicesOptimized = false;
                prefs.NetworkDnsOptimized = false;
                prefs.GraphicsIfeoOptimized = false;
                prefs.MemorySaverActive = false;
                prefs.GpuTurboActive = false;
                prefs.SelectedTweaksQuickProfile = "Padrão";
                prefs.TweakDisableDeliveryOpt = false;
                prefs.TweakDisableNicPowerSaving = false;
                prefs.TweakDisableNtfsLastAccess = false;
                prefs.TweakFastKeyboardRepeat = false;
                prefs.TweakDisableXboxGameBarCapture = false;
                prefs.TweakMmcssGamesPriority = false;
                prefs.TweakTcpAckFrequency = false;
                prefs.TweakTcpNoDelay = false;
                prefs.AutoPurgeOnGameStart = false;
                prefs.AutoPurgeOnRamThreshold = false;
                prefs.SelectedProfile = "Restaurado (Original)";
                SavePreferences(prefs);
                LocalLogger.Info("Restauração do padrão original concluída com sucesso.");
            }
            else
            {
                _ = StartupTaskManager.SetStartupTaskEnabled(false);
                WipeAllLocalAppData(steps, warnings);
            }

            return new RestoreReport(
                Success: warnings.Count == 0,
                AppDataWiped: wipeLocalAppData,
                CompletedSteps: steps,
                Warnings: warnings);
        });
    }

    private static FactoryBackupState CaptureOriginalSystemState()
    {
        var state = new FactoryBackupState
        {
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        // 1. Energia + PERFBOOSTMODE + CPMINCORES
        (Guid activeGuid, string friendlyName) = NativeUserModeInterop.GetActivePowerScheme();
        state.OriginalPowerSchemeGuid = activeGuid.ToString();
        state.OriginalPowerSchemeName = friendlyName;

        var boostRead = NativeUserModeInterop.ReadProcessorPowerSetting(
            activeGuid,
            NativeUserModeInterop.PowerSettingPerfBoostMode,
            defaultFallback: 2);
        if (boostRead.Success)
        {
            state.OriginalPerfBoostModeAc = boostRead.AcValue;
            state.OriginalPerfBoostModeDc = boostRead.DcValue;
        }

        var parkRead = NativeUserModeInterop.ReadProcessorPowerSetting(
            activeGuid,
            NativeUserModeInterop.PowerSettingCoreParkingMinCores,
            defaultFallback: 50);
        if (parkRead.Success)
        {
            state.OriginalCoreParkingMinCoresAc = parkRead.AcValue;
            state.OriginalCoreParkingMinCoresDc = parkRead.DcValue;
        }

        // 2. Serviços (SysMain, WSearch, DiagTrack)
        foreach (string serviceName in TrackedServices)
        {
            var entry = new ServiceBackupEntry { ServiceName = serviceName };
            try
            {
                using RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{serviceName}",
                    writable: false);

                if (svcKey is null)
                {
                    entry.Exists = false;
                }
                else
                {
                    entry.Exists = true;
                    entry.OriginalStartValue = svcKey.GetValue("Start") is int s ? s : 3;
                    entry.OriginalDelayedAutoStart = svcKey.GetValue("DelayedAutostart") as int?;

                    using var sc = new ServiceController(serviceName);
                    entry.WasRunning = sc.Status == ServiceControllerStatus.Running;
                }
            }
            catch
            {
                entry.Exists = false;
            }

            state.Services.Add(entry);
        }

        // 3. Rede / DNS + Nagle TCP + Economia de Energia NIC
        try
        {
            Dictionary<string, (string SubKeyPath, int? PnPCap)> nicClassMap = MapAdapterClassPowerSettings();

            using var searcher = new ManagementObjectSearcher(
                "SELECT InterfaceIndex, SettingID, Description, DNSServerSearchOrder FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");

            foreach (ManagementObject nic in searcher.Get().OfType<ManagementObject>())
            {
                uint ifIndex = nic["InterfaceIndex"] is uint idx ? idx : 0;
                string settingGuid = (nic["SettingID"] as string)?.Trim() ?? string.Empty;
                string desc = (nic["Description"] as string) ?? "Adaptador de Rede";
                string[]? dnsOrder = nic["DNSServerSearchOrder"] as string[];

                bool isDnsDhcp = CheckIsInterfaceDnsDhcp(ifIndex, dnsOrder);
                int? origAck = null;
                int? origNoDelay = null;
                string? classSubKey = null;
                int? origPnp = null;

                if (!string.IsNullOrWhiteSpace(settingGuid))
                {
                    using RegistryKey? tcpIfKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{settingGuid}",
                        writable: false);

                    origAck = tcpIfKey?.GetValue("TcpAckFrequency") as int?;
                    origNoDelay = tcpIfKey?.GetValue("TCPNoDelay") as int?;

                    if (nicClassMap.TryGetValue(settingGuid, out var pnpInfo))
                    {
                        classSubKey = pnpInfo.SubKeyPath;
                        origPnp = pnpInfo.PnPCap;
                    }
                }

                state.NetworkAdapters.Add(new NetworkDnsBackupEntry
                {
                    InterfaceIndex = ifIndex,
                    InterfaceGuid = settingGuid,
                    AdapterTypeDescription = SecurityCompliance.SanitizePersonalData(desc),
                    WasDnsDhcpEnabled = isDnsDhcp,
                    OriginalDnsServers = dnsOrder?.ToList() ?? new List<string>(),
                    OriginalTcpAckFrequency = origAck,
                    OriginalTcpNoDelay = origNoDelay,
                    AdapterClassSubKeyPath = classSubKey,
                    OriginalPnPCapabilities = origPnp
                });
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Captura inicial de DNS concluída parcialmente: {ex.Message}");
        }

        // 4. Multimedia SystemProfile, MMCSS & GameDVR
        try
        {
            using RegistryKey? mmKey = Registry.LocalMachine.OpenSubKey(MultimediaProfileSubKey, writable: false);
            if (mmKey is not null)
            {
                state.MultimediaProfile.NetworkThrottlingIndex = mmKey.GetValue("NetworkThrottlingIndex") as int?;
                state.MultimediaProfile.SystemResponsiveness = mmKey.GetValue("SystemResponsiveness") as int?;
            }

            using RegistryKey? gcsKey = Registry.CurrentUser.OpenSubKey(GameConfigStoreSubKey, writable: false);
            if (gcsKey is not null)
            {
                state.MultimediaProfile.GameDvrFseBehaviorMode = gcsKey.GetValue("GameDVR_FSEBehaviorMode") as int?;
                state.MultimediaProfile.GameDvrEnabled = gcsKey.GetValue("GameDVR_Enabled") as int?;
            }

            using RegistryKey? dvrKey = Registry.CurrentUser.OpenSubKey(GameDvrSubKey, writable: false);
            if (dvrKey is not null)
            {
                state.MultimediaProfile.AppCaptureEnabled = dvrKey.GetValue("AppCaptureEnabled") as int?;
            }

            using RegistryKey? gamesKey = Registry.LocalMachine.OpenSubKey(MmcssGamesSubKey, writable: false);
            if (gamesKey is not null)
            {
                state.MultimediaProfile.MmcssGamesGpuPriority = gamesKey.GetValue("GPU Priority") as int?;
                state.MultimediaProfile.MmcssGamesPriority = gamesKey.GetValue("Priority") as int?;
                state.MultimediaProfile.MmcssGamesSchedulingCategory = gamesKey.GetValue("Scheduling Category") as string;
                state.MultimediaProfile.MmcssGamesSfioPriority = gamesKey.GetValue("SFIO Priority") as string;
            }
        }
        catch
        {
            // Ignora se chave não existir
        }

        // 5. Ajustes V2 (DoSvc, NTFS LastAccess, Teclado)
        PopulateV2SupplementalBackup(state);

        return state;
    }

    private static void PopulateV2SupplementalBackup(FactoryBackupState state)
    {
        try
        {
            using RegistryKey? doSvcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DoSvc", writable: false);
            if (doSvcKey is not null)
            {
                state.SystemTweaks.DoSvcExists = true;
                state.SystemTweaks.DoSvcOriginalStart = doSvcKey.GetValue("Start") is int s ? s : 2;
                try
                {
                    using var sc = new ServiceController("DoSvc");
                    state.SystemTweaks.DoSvcWasRunning = sc.Status == ServiceControllerStatus.Running;
                }
                catch
                {
                    state.SystemTweaks.DoSvcWasRunning = false;
                }
            }

            using RegistryKey? doPolicyKey = Registry.LocalMachine.OpenSubKey(DeliveryOptPolicySubKey, writable: false);
            state.SystemTweaks.OriginalDoDownloadModePolicy = doPolicyKey?.GetValue("DODownloadMode") as int?;
        }
        catch
        {
            // Ignora
        }

        try
        {
            using RegistryKey? fsKey = Registry.LocalMachine.OpenSubKey(NtfsFileSystemSubKey, writable: false);
            state.SystemTweaks.OriginalNtfsDisableLastAccessUpdate = fsKey?.GetValue("NtfsDisableLastAccessUpdate") as int?;
        }
        catch
        {
            // Ignora
        }

        try
        {
            using RegistryKey? kbKey = Registry.CurrentUser.OpenSubKey(KeyboardControlSubKey, writable: false);
            state.SystemTweaks.OriginalKeyboardDelay = kbKey?.GetValue("KeyboardDelay") as string ?? "1";
            state.SystemTweaks.OriginalKeyboardSpeed = kbKey?.GetValue("KeyboardSpeed") as string ?? "31";
        }
        catch
        {
            state.SystemTweaks.OriginalKeyboardDelay = "1";
            state.SystemTweaks.OriginalKeyboardSpeed = "31";
        }

        // Completa mapeamento PnP dos adaptadores caso tenha vindo de backup V1
        try
        {
            Dictionary<string, (string SubKeyPath, int? PnPCap)> nicMap = MapAdapterClassPowerSettings();
            foreach (NetworkDnsBackupEntry nic in state.NetworkAdapters)
            {
                if (string.IsNullOrEmpty(nic.AdapterClassSubKeyPath) &&
                    !string.IsNullOrEmpty(nic.InterfaceGuid) &&
                    nicMap.TryGetValue(nic.InterfaceGuid, out var info))
                {
                    nic.AdapterClassSubKeyPath = info.SubKeyPath;
                    nic.OriginalPnPCapabilities = info.PnPCap;
                }
            }
        }
        catch
        {
            // Ignora
        }

        state.SystemTweaks.CapturedV2 = true;
    }

    public static Dictionary<string, (string SubKeyPath, int? PnPCap)> MapAdapterClassPowerSettings()
    {
        var map = new Dictionary<string, (string, int?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using RegistryKey? classRoot = Registry.LocalMachine.OpenSubKey(NicClassGuidSubKey, writable: false);
            if (classRoot is null) return map;

            foreach (string subName in classRoot.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit))
                {
                    continue;
                }

                try
                {
                    string relPath = $@"{NicClassGuidSubKey}\{subName}";
                    using RegistryKey? nicKey = Registry.LocalMachine.OpenSubKey(relPath, writable: false);
                    string? instanceGuid = nicKey?.GetValue("NetCfgInstanceId") as string;
                    if (!string.IsNullOrWhiteSpace(instanceGuid))
                    {
                        int? pnp = nicKey?.GetValue("PnPCapabilities") as int?;
                        map[instanceGuid.Trim()] = (relPath, pnp);
                    }
                }
                catch
                {
                    // Ignora subchave protegida
                }
            }
        }
        catch
        {
            // Ignora
        }

        return map;
    }

    private static bool CheckIsInterfaceDnsDhcp(uint interfaceIndex, string[]? currentDnsOrder)
    {
        if (currentDnsOrder is null || currentDnsOrder.Length == 0)
        {
            return true;
        }

        try
        {
            using var adapterSearcher = new ManagementObjectSearcher(
                $"SELECT SettingID FROM Win32_NetworkAdapterConfiguration WHERE InterfaceIndex = {interfaceIndex}");

            foreach (ManagementObject mo in adapterSearcher.Get().OfType<ManagementObject>())
            {
                string? guid = mo["SettingID"] as string;
                if (!string.IsNullOrWhiteSpace(guid))
                {
                    using RegistryKey? tcpIfKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid}",
                        writable: false);

                    string? staticNameServer = tcpIfKey?.GetValue("NameServer") as string;
                    return string.IsNullOrWhiteSpace(staticNameServer);
                }
            }
        }
        catch
        {
            // Fallback seguro
        }

        return false;
    }

    private static void RestoreNetworkDnsAndAdapterSettings(
        IReadOnlyList<NetworkDnsBackupEntry> adapters,
        List<string> steps,
        List<string> warnings)
    {
        try
        {
            foreach (NetworkDnsBackupEntry entry in adapters)
            {
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT * FROM Win32_NetworkAdapterConfiguration WHERE InterfaceIndex = {entry.InterfaceIndex} AND IPEnabled = TRUE");

                foreach (ManagementObject nic in searcher.Get().OfType<ManagementObject>())
                {
                    using ManagementBaseObject inParams = nic.GetMethodParameters("SetDNSServerSearchOrder");
                    inParams["DNSServerSearchOrder"] = entry.WasDnsDhcpEnabled || entry.OriginalDnsServers.Count == 0
                        ? null
                        : entry.OriginalDnsServers.ToArray();

                    using ManagementBaseObject? outParams = nic.InvokeMethod("SetDNSServerSearchOrder", inParams, null);
                    uint ret = outParams?["ReturnValue"] is uint rv ? rv : 1u;
                    if (ret is 0 or 1)
                    {
                        steps.Add($"DNS restaurado no adaptador #{entry.InterfaceIndex} ({(entry.WasDnsDhcpEnabled ? "DHCP Automático" : string.Join(", ", entry.OriginalDnsServers))}).");
                    }
                    else
                    {
                        warnings.Add($"Código WMI {ret} ao restaurar DNS no adaptador #{entry.InterfaceIndex}.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(entry.InterfaceGuid))
                {
                    using RegistryKey? tcpIfKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{entry.InterfaceGuid}",
                        writable: true);

                    if (tcpIfKey is not null)
                    {
                        RestoreOrDeleteDword(tcpIfKey, "TcpAckFrequency", entry.OriginalTcpAckFrequency);
                        RestoreOrDeleteDword(tcpIfKey, "TCPNoDelay", entry.OriginalTcpNoDelay);
                    }
                }

                if (!string.IsNullOrWhiteSpace(entry.AdapterClassSubKeyPath))
                {
                    using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(entry.AdapterClassSubKeyPath, writable: true);
                    if (classKey is not null)
                    {
                        RestoreOrDeleteDword(classKey, "PnPCapabilities", entry.OriginalPnPCapabilities);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Aviso ao restaurar Rede/DNS: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }
    }

    private static void RestoreMultimediaAndGameDvr(MultimediaBackupEntry mm, List<string> steps, List<string> warnings)
    {
        try
        {
            using RegistryKey? mmKey = Registry.LocalMachine.OpenSubKey(MultimediaProfileSubKey, writable: true);
            if (mmKey is not null)
            {
                RestoreOrDeleteDword(mmKey, "NetworkThrottlingIndex", mm.NetworkThrottlingIndex);
                RestoreOrDeleteDword(mmKey, "SystemResponsiveness", mm.SystemResponsiveness);
            }

            using RegistryKey? gcsKey = Registry.CurrentUser.OpenSubKey(GameConfigStoreSubKey, writable: true);
            if (gcsKey is not null)
            {
                RestoreOrDeleteDword(gcsKey, "GameDVR_FSEBehaviorMode", mm.GameDvrFseBehaviorMode);
                RestoreOrDeleteDword(gcsKey, "GameDVR_Enabled", mm.GameDvrEnabled);
            }

            using RegistryKey? dvrKey = Registry.CurrentUser.OpenSubKey(GameDvrSubKey, writable: true);
            if (dvrKey is not null)
            {
                RestoreOrDeleteDword(dvrKey, "AppCaptureEnabled", mm.AppCaptureEnabled);
            }

            using RegistryKey? gamesKey = Registry.LocalMachine.OpenSubKey(MmcssGamesSubKey, writable: true);
            if (gamesKey is not null)
            {
                RestoreOrDeleteDword(gamesKey, "GPU Priority", mm.MmcssGamesGpuPriority);
                RestoreOrDeleteDword(gamesKey, "Priority", mm.MmcssGamesPriority);
                RestoreOrDeleteString(gamesKey, "Scheduling Category", mm.MmcssGamesSchedulingCategory);
                RestoreOrDeleteString(gamesKey, "SFIO Priority", mm.MmcssGamesSfioPriority);
            }

            steps.Add("Perfil multimídia MMCSS e Xbox Game Bar restaurados.");
        }
        catch (Exception ex)
        {
            warnings.Add($"Aviso ao restaurar perfil multimídia: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }
    }

    private static void RestoreV2SystemTweaks(SystemTweaksBackupEntry tweaks, List<string> steps, List<string> warnings)
    {
        // 1. Otimização de Entrega (DoSvc + Política)
        try
        {
            if (tweaks.DoSvcExists && SecurityCompliance.IsRunningAsAdministrator())
            {
                using RegistryKey? doKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DoSvc", writable: true);
                doKey?.SetValue("Start", tweaks.DoSvcOriginalStart, RegistryValueKind.DWord);
            }

            if (SecurityCompliance.IsRunningAsAdministrator())
            {
                using RegistryKey? policyKey = Registry.LocalMachine.OpenSubKey(DeliveryOptPolicySubKey, writable: true);
                if (policyKey is not null)
                {
                    RestoreOrDeleteDword(policyKey, "DODownloadMode", tweaks.OriginalDoDownloadModePolicy);
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Aviso ao restaurar Otimização de Entrega: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }

        // 2. NTFS Last Access
        try
        {
            if (SecurityCompliance.IsRunningAsAdministrator())
            {
                int restoreMode = tweaks.OriginalNtfsDisableLastAccessUpdate ?? 2; // 2 = System Managed default no Win10/11
                using Process? p = Process.Start(new ProcessStartInfo
                {
                    FileName = "fsutil.exe",
                    Arguments = $"behavior set disablelastaccess {restoreMode}",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                p?.WaitForExit(3000);
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Aviso ao restaurar NTFS LastAccess: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }

        // 3. Teclado (KeyboardDelay e KeyboardSpeed no HKCU)
        try
        {
            string origDelay = string.IsNullOrWhiteSpace(tweaks.OriginalKeyboardDelay) ? "1" : tweaks.OriginalKeyboardDelay;
            string origSpeed = string.IsNullOrWhiteSpace(tweaks.OriginalKeyboardSpeed) ? "31" : tweaks.OriginalKeyboardSpeed;

            using RegistryKey? kbKey = Registry.CurrentUser.OpenSubKey(KeyboardControlSubKey, writable: true);
            kbKey?.SetValue("KeyboardDelay", origDelay, RegistryValueKind.String);
            kbKey?.SetValue("KeyboardSpeed", origSpeed, RegistryValueKind.String);

            int delayInt = int.TryParse(origDelay, out int d) ? d : 1;
            int speedInt = int.TryParse(origSpeed, out int s) ? s : 31;
            NativeUserModeInterop.ApplyKeyboardParametersLive(delayInt, speedInt);

            steps.Add("Ajustes de sistema (Otimização de Entrega, NTFS e Teclado) restaurados.");
        }
        catch (Exception ex)
        {
            warnings.Add($"Aviso ao restaurar parâmetros do teclado: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }
    }

    private static void RestoreIfeoEntries(IReadOnlyList<IfeoBackupEntry> entries, List<string> steps, List<string> warnings)
    {
        try
        {
            using RegistryKey? ifeoRoot = Registry.LocalMachine.OpenSubKey(IfeoRootSubKey, writable: true);
            if (ifeoRoot is null) return;

            foreach (IfeoBackupEntry entry in entries)
            {
                if (!entry.PerfOptionsExistedBefore)
                {
                    ifeoRoot.DeleteSubKeyTree($@"{entry.ExecutableName}\PerfOptions", throwOnMissingSubKey: false);

                    using RegistryKey? exeKey = ifeoRoot.OpenSubKey(entry.ExecutableName, writable: false);
                    if (exeKey is not null && exeKey.SubKeyCount == 0 && exeKey.ValueCount == 0)
                    {
                        exeKey.Close();
                        ifeoRoot.DeleteSubKey(entry.ExecutableName, throwOnMissingSubKey: false);
                    }
                }
                else
                {
                    using RegistryKey? perfKey = ifeoRoot.CreateSubKey($@"{entry.ExecutableName}\PerfOptions");
                    if (perfKey is not null)
                    {
                        RestoreOrDeleteDword(perfKey, "CpuPriorityClass", entry.PreviousCpuPriorityClass);
                        RestoreOrDeleteDword(perfKey, "IoPriority", entry.PreviousIoPriority);
                    }
                }
            }

            if (entries.Count > 0)
            {
                steps.Add($"Prioridades de registro IFEO revertidas ({entries.Count} executáveis).");
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Aviso ao reverter registro IFEO: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }
    }

    private static void WipeAllLocalAppData(List<string> steps, List<string> warnings)
    {
        try
        {
            string appDir = SecurityCompliance.AppDataDirectory;
            SecurityCompliance.EnforceStorageBoundary(appDir);

            if (Directory.Exists(appDir))
            {
                foreach (string file in Directory.GetFiles(appDir, "*", SearchOption.AllDirectories))
                {
                    SecurityCompliance.EnforceStorageBoundary(file);
                    File.Delete(file);
                }

                Directory.Delete(appDir, recursive: true);
                steps.Add("Dados locais do aplicativo em %LOCALAPPDATA%\\GMZOpt apagados permanentemente.");
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Não foi possível remover todos os arquivos locais: {SecurityCompliance.SanitizePersonalData(ex.Message)}");
        }
    }

    public static void RestoreOrDeleteString(RegistryKey key, string valueName, string? originalValue)
    {
        if (originalValue is not null)
            key.SetValue(valueName, originalValue, RegistryValueKind.String);
        else
            key.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public static void RestoreOrDeleteDword(RegistryKey key, string valueName, int? originalValue)
    {
        if (originalValue.HasValue)
            key.SetValue(valueName, originalValue.Value, RegistryValueKind.DWord);
        else
            key.DeleteValue(valueName, throwOnMissingValue: false);
    }

    private static FactoryBackupState BuildSafeWindowsFallbackState()
    {
        return new FactoryBackupState
        {
            OriginalPowerSchemeGuid = NativeUserModeInterop.PowerSchemeBalanced.ToString(),
            OriginalPowerSchemeName = "Equilibrado",
            Services = new List<ServiceBackupEntry>
            {
                new() { ServiceName = "SysMain", OriginalStartValue = 2, WasRunning = true, Exists = true },
                new() { ServiceName = "WSearch", OriginalStartValue = 2, OriginalDelayedAutoStart = 1, WasRunning = true, Exists = true },
                new() { ServiceName = "DiagTrack", OriginalStartValue = 2, WasRunning = true, Exists = true }
            }
        };
    }
}

public sealed record RestoreReport(
    bool Success,
    bool AppDataWiped,
    IReadOnlyList<string> CompletedSteps,
    IReadOnlyList<string> Warnings);
