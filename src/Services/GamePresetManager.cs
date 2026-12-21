using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

public enum GpuTurboIntensity
{
    Off = 0,
    Leve = 1,
    Ativo = 2
}

/// <summary>
/// Gerenciador de Presets Competitivos, Modo Personalizado, Módulo Anti-Stutter do Rust,
/// Scanner de Jogos Instalados (Steam, Riot, Epic, Battle.net) e Compartilhamento JSON (/src/Core/GamePresetManager.cs).
/// Persiste localmente em %LOCALAPPDATA%\GMZOpt\presets.json (100% LGPD, Zero Telemetria).
/// </summary>
public sealed partial class GamePresetManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // Bloqueia binários administrativos/shell caso alguém importe um .json malicioso do Discord
    private static readonly HashSet<string> BlockedSystemExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe",
        "mshta.exe", "rundll32.exe", "regsvr32.exe", "explorer.exe", "svchost.exe",
        "taskmgr.exe", "conhost.exe", "msiexec.exe"
    };

    /// <summary>
    /// Carrega presets.json de %LOCALAPPDATA%\GMZOpt\presets.json ou inicializa com os 11 jogos competitivos oficiais.
    /// </summary>
    public List<GamePresetProfile> LoadOrInitializePresets()
    {
        string path = SecurityCompliance.PresetsFilePath;
        SecurityCompliance.EnforceStorageBoundary(path);

        List<GamePresetProfile> defaults = BuildBuiltInCompetitivePresets();

        if (!File.Exists(path))
        {
            SavePresets(defaults);
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(path);
            var doc = JsonSerializer.Deserialize<GamePresetsStoreDocument>(json, JsonOptions);
            if (doc?.Presets is null || doc.Presets.Count == 0)
            {
                SavePresets(defaults);
                return defaults;
            }

            // Garante que todos os 11 jogos nativos existam mesmo após atualizações, mantendo personalizações do usuário
            var result = new List<GamePresetProfile>();
            foreach (GamePresetProfile builtIn in defaults)
            {
                GamePresetProfile? saved = doc.Presets.FirstOrDefault(p =>
                    p.ExecutableName.Equals(builtIn.ExecutableName, StringComparison.OrdinalIgnoreCase));

                if (saved is not null)
                {
                    saved.IsBuiltIn = true;
                    if (!saved.IsCustomMode)
                    {
                        // Se está em "Preset Pronto", sincroniza os valores curados oficiais mantendo detecção local
                        bool installed = saved.IsInstalled;
                        string? localPath = saved.DetectedInstallPath;
                        string? launcher = saved.LauncherSource;
                        CopyCuratedFields(builtIn, saved);
                        saved.IsInstalled = installed;
                        saved.DetectedInstallPath = localPath;
                        saved.LauncherSource = launcher ?? builtIn.LauncherSource;
                    }
                    result.Add(saved);
                }
                else
                {
                    result.Add(builtIn);
                }
            }

            // Adiciona jogos externos (.exe) cadastrados pelo usuário
            foreach (GamePresetProfile custom in doc.Presets)
            {
                if (!result.Any(r => r.ExecutableName.Equals(custom.ExecutableName, StringComparison.OrdinalIgnoreCase)))
                {
                    string cleanExe = CompetitiveBoost.NormalizeGameExeName(custom.ExecutableName);
                    if (!string.IsNullOrEmpty(cleanExe) && !BlockedSystemExecutables.Contains(cleanExe))
                    {
                        custom.ExecutableName = cleanExe;
                        custom.CustomLaunchArguments = SanitizeLaunchArguments(custom.CustomLaunchArguments);
                        result.Add(custom);
                    }
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"presets.json inválido; recriando presets padrão: {ex.Message}");
            SavePresets(defaults);
            return defaults;
        }
    }

    public void SavePresets(IReadOnlyList<GamePresetProfile> presets)
    {
        string path = SecurityCompliance.PresetsFilePath;
        SecurityCompliance.EnforceStorageBoundary(path);

        var doc = new GamePresetsStoreDocument
        {
            SchemaVersion = "1.0",
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Presets = presets.ToList()
        };

        string json = JsonSerializer.Serialize(doc, JsonOptions);
        File.WriteAllText(path, json);
    }

    /// <summary>
    /// Restaura um jogo pré-cadastrado de volta aos parâmetros originais do seu "Preset Pronto".
    /// </summary>
    public void ResetToCuratedDefault(GamePresetProfile target)
    {
        GamePresetProfile? builtIn = BuildBuiltInCompetitivePresets()
            .FirstOrDefault(b => b.ExecutableName.Equals(target.ExecutableName, StringComparison.OrdinalIgnoreCase));

        if (builtIn is not null)
        {
            CopyCuratedFields(builtIn, target);
            target.IsCustomMode = false;
        }
        else
        {
            target.CpuBoostLevel = 2;
            target.Timer05Ms = true;
            target.PauseServices = true;
            target.GpuTurboEnabled = true;
            target.GpuTurboIntensity = GpuTurboIntensity.Leve;
            target.IsCustomMode = false;
        }
    }

    #region Módulo Anti-Stutter Específico para Rust (RustClient.exe)

    public static bool IsRustExecutable(string? executableName)
        => string.Equals(
            CompetitiveBoost.NormalizeGameExeName(executableName),
            "RustClient.exe",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Calcula automaticamente os parâmetros anti-stutter do Garbage Collector da Unity para o RustClient.exe:
    /// - RAM &gt;= 32 GB =&gt; -gc.buffer 4096 -gc.incremental 1
    /// - RAM &gt;= 16 GB =&gt; -gc.buffer 2048 -gc.incremental 1
    /// </summary>
    public static string ComputeRustGcArguments(double totalSystemRamGb)
    {
        double roundedRam = Math.Round(totalSystemRamGb, 1);
        if (roundedRam >= 32.0)
        {
            return "-gc.buffer 4096 -gc.incremental 1";
        }

        if (roundedRam >= 16.0)
        {
            return "-gc.buffer 2048 -gc.incremental 1";
        }

        return string.Empty;
    }

    /// <summary>
    /// Prepara o ambiente antes de abrir o jogo selecionado:
    /// - Para Rust (ou presets com PurgeStandbyListBeforeLaunch), executa Purge único da Standby List
    ///   via NtSetSystemInformation (MemoryPurgeStandbyList) SEM tocar no Working Set de apps abertos.
    /// - Para RustClient.exe, injeta automaticamente -gc.buffer 4096/2048 -gc.incremental 1 e garante
    ///   compatibilidade EAC (jamais força ProcessorAffinity).
    /// </summary>
    public PreLaunchPreparationResult PrepareAndBuildLaunchCommand(
        GamePresetProfile preset,
        double totalSystemRamGb)
    {
        ArgumentNullException.ThrowIfNull(preset);

        bool standbyPurged = false;
        var notes = new List<string>();

        bool isRust = IsRustExecutable(preset.ExecutableName);

        // 1. Purge da Standby List (apenas antes de abrir o jogo, sem tocar no Working Set de apps abertos)
        if (isRust || preset.PurgeStandbyListBeforeLaunch)
        {
            standbyPurged = NativeUserModeInterop.PurgeStandbyListOnly();
            notes.Add(standbyPurged
                ? "Standby List limpa via NtSetSystemInformation (Working Sets preservados)."
                : "Aviso: Purge da Standby List ignorado (requer privilégio Administrativo).");
        }

        // 2. Argumentos de inicialização (injeção automática GC Buffer no Rust + argumentos seguros)
        var argParts = new List<string>();
        if (isRust && preset.EnableRustAntiStutter)
        {
            string rustGcArgs = ComputeRustGcArguments(totalSystemRamGb);
            if (!string.IsNullOrEmpty(rustGcArgs))
            {
                argParts.Add(rustGcArgs);
                notes.Add($"Rust Anti-Stutter ativo ({rustGcArgs}) • Sem ProcessorAffinity (EAC Safe).");
            }
        }

        string cleanExtra = SanitizeLaunchArguments(preset.CustomLaunchArguments);
        if (!string.IsNullOrWhiteSpace(cleanExtra))
        {
            argParts.Add(cleanExtra);
        }

        string combinedArgs = string.Join(" ", argParts).Trim();

        // 3. Resolução segura de lançamento (priorizando Steam -applaunch p/ preservar bootstrapper EAC no Rust!)
        (string? launchTarget, string? finalArguments) = ResolveSafeLaunchInvocation(preset, isRust, combinedArgs);

        if (notes.Count > 0)
        {
            LocalLogger.Info($"Pré-lançamento '{preset.DisplayName}': {string.Join(" | ", notes)}");
        }

        return new PreLaunchPreparationResult(
            StandbyListPurged: standbyPurged,
            InjectedArguments: combinedArgs,
            LaunchFileName: launchTarget,
            LaunchArguments: finalArguments,
            ProcessorAffinityForbidden: isRust || preset.ForbidProcessorAffinity,
            SummaryNotes: string.Join(" ", notes));
    }

    public static bool TryStartPreparedGame(PreLaunchPreparationResult prep)
    {
        if (string.IsNullOrWhiteSpace(prep.LaunchFileName))
        {
            return false;
        }

        try
        {
            // NUNCA alteramos Process.ProcessorAffinity (compatibilidade total com EasyAntiCheat / Vanguard / BattlEye)
            var psi = new ProcessStartInfo
            {
                FileName = prep.LaunchFileName,
                Arguments = prep.LaunchArguments ?? string.Empty,
                UseShellExecute = true
            };

            using Process? started = Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Não foi possível iniciar o jogo automaticamente: {ex.Message}");
            return false;
        }
    }

    private static (string? FileName, string? Arguments) ResolveSafeLaunchInvocation(
        GamePresetProfile preset,
        bool isRust,
        string combinedArgs)
    {
        // Para jogos Steam com AppId (especialmente Rust com EAC), usar steam.exe -applaunch <AppId> <args>
        // injeta os parâmetros -gc.buffer com 100% de compatibilidade EasyAntiCheat!
        if (preset.SteamAppId.HasValue && preset.SteamAppId.Value > 0)
        {
            string? steamExe = TryFindSteamExePath();
            if (!string.IsNullOrWhiteSpace(steamExe) && File.Exists(steamExe))
            {
                // Apenas usa lançamento automático via Steam se o jogo estiver instalado ou for solicitado com argumentos
                if (preset.IsInstalled || (!string.IsNullOrWhiteSpace(combinedArgs) && isRust))
                {
                    string steamArgs = string.IsNullOrWhiteSpace(combinedArgs)
                        ? $"-applaunch {preset.SteamAppId.Value}"
                        : $"-applaunch {preset.SteamAppId.Value} {combinedArgs}";
                    return (steamExe, steamArgs);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(preset.DetectedInstallPath) && File.Exists(preset.DetectedInstallPath))
        {
            // Para Rust instalado, se Rust.exe (bootstrapper EAC) existir ao lado de RustClient.exe, inicia Rust.exe!
            if (isRust)
            {
                string? folder = Path.GetDirectoryName(preset.DetectedInstallPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    string rustBootstrapper = Path.Combine(folder, "Rust.exe");
                    if (File.Exists(rustBootstrapper))
                    {
                        return (rustBootstrapper, combinedArgs);
                    }
                }
            }

            return (preset.DetectedInstallPath, combinedArgs);
        }

        return (null, combinedArgs);
    }

    #endregion

    #region Scanner Local de Jogos Instalados (Steam, Riot, Epic, Battle.net)

    /// <summary>
    /// Varre localmente bibliotecas Steam, Riot Games, Epic Games e chaves Uninstall/Battle.net
    /// para identificar quais presets estão instalados neste PC (100% local, sem rede).
    /// </summary>
    public async Task<int> ScanInstalledGamesAsync(IList<GamePresetProfile> presets)
    {
        return await Task.Run(() =>
        {
            var steamLibraries = DiscoverSteamLibraryFolders();
            var epicInstalls = DiscoverEpicManifestInstalls();
            var uninstallLocations = DiscoverWindowsUninstallLocations();
            string? riotValorantExe = TryDiscoverRiotValorantExe();

            int foundCount = 0;

            foreach (GamePresetProfile preset in presets)
            {
                // Se já possui caminho manual válido apontado pelo usuário, preserva
                if (!string.IsNullOrWhiteSpace(preset.DetectedInstallPath) && File.Exists(preset.DetectedInstallPath))
                {
                    preset.IsInstalled = true;
                    foundCount++;
                    continue;
                }

                string? matchedPath = null;
                string? matchedSource = null;

                // 1. Riot Games (Valorant)
                if (preset.ExecutableName.Equals("VALORANT-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(riotValorantExe))
                {
                    matchedPath = riotValorantExe;
                    matchedSource = "Riot Client";
                }

                // 2. Epic Games (Fortnite e outros manifests Epic)
                if (matchedPath is null &&
                    epicInstalls.TryGetValue(preset.ExecutableName, out string? epicExePath) &&
                    File.Exists(epicExePath))
                {
                    matchedPath = epicExePath;
                    matchedSource = "Epic Games";
                }

                // 3. Steam (via AppId appmanifest_<id>.acf + steamapps\common)
                if (matchedPath is null)
                {
                    matchedPath = TryFindInSteamLibraries(preset, steamLibraries);
                    if (matchedPath is not null)
                    {
                        matchedSource = "Steam";
                    }
                }

                // 4. Battle.net / Standalone Uninstall Registry (Overwatch 2, CoD, Escape from Tarkov, R6, etc.)
                if (matchedPath is null)
                {
                    matchedPath = TryFindInUninstallDirectories(preset.ExecutableName, uninstallLocations);
                    if (matchedPath is not null)
                    {
                        matchedSource = preset.LauncherSource ?? "Launcher Local";
                    }
                }

                preset.IsInstalled = matchedPath is not null;
                if (matchedPath is not null)
                {
                    preset.DetectedInstallPath = matchedPath;
                    if (!string.IsNullOrEmpty(matchedSource))
                    {
                        preset.LauncherSource = matchedSource;
                    }
                    foundCount++;
                }
            }

            SavePresets(presets.ToList());
            LocalLogger.Info($"Scanner de jogos concluído localmente: {foundCount} jogo(s) instalado(s) detectado(s).");
            return foundCount;
        });
    }

    private static string? TryFindSteamExePath()
    {
        try
        {
            using RegistryKey? hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", writable: false);
            string? steamExe = hkcu?.GetValue("SteamExe") as string;
            if (!string.IsNullOrWhiteSpace(steamExe))
            {
                string normalized = steamExe.Replace('/', '\\');
                if (File.Exists(normalized)) return normalized;
            }

            using RegistryKey? hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam", writable: false);
            string? installPath = hklm?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                string candidate = Path.Combine(installPath, "steam.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            // Ignora falha de registro
        }

        return null;
    }

    private static List<string> DiscoverSteamLibraryFolders()
    {
        var folders = new List<string>();
        try
        {
            string? steamExe = TryFindSteamExePath();
            string? steamRoot = steamExe is not null ? Path.GetDirectoryName(steamExe) : @"C:\Program Files (x86)\Steam";

            if (!string.IsNullOrWhiteSpace(steamRoot) && Directory.Exists(steamRoot))
            {
                folders.Add(steamRoot);
                string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    string vdfText = File.ReadAllText(vdfPath);
                    foreach (Match m in VdfPathRegex().Matches(vdfText))
                    {
                        string libPath = m.Groups[1].Value.Replace(@"\\", @"\");
                        if (Directory.Exists(libPath) && !folders.Contains(libPath, StringComparer.OrdinalIgnoreCase))
                        {
                            folders.Add(libPath);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignora falha de leitura VDF
        }

        return folders;
    }

    private static string? TryFindInSteamLibraries(GamePresetProfile preset, IReadOnlyList<string> steamLibraries)
    {
        foreach (string lib in steamLibraries)
        {
            try
            {
                string steamApps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(steamApps)) continue;

                // Se tem SteamAppId, verifica appmanifest_<id>.acf para pegar exatamente "installdir"
                if (preset.SteamAppId.HasValue)
                {
                    string acf = Path.Combine(steamApps, $"appmanifest_{preset.SteamAppId.Value}.acf");
                    if (File.Exists(acf))
                    {
                        string acfContent = File.ReadAllText(acf);
                        Match dirMatch = AcfInstallDirRegex().Match(acfContent);
                        if (dirMatch.Success)
                        {
                            string gameRoot = Path.Combine(steamApps, "common", dirMatch.Groups[1].Value);
                            string? exeFound = FindExecutableBounded(gameRoot, preset.ExecutableName, maxDepth: 4);
                            if (exeFound is not null) return exeFound;
                        }
                    }
                }

                // Verifica também hints de pasta em steamapps\common
                if (!string.IsNullOrWhiteSpace(preset.KnownFolderHint))
                {
                    string candidateDir = Path.Combine(steamApps, "common", preset.KnownFolderHint);
                    string? exeFound = FindExecutableBounded(candidateDir, preset.ExecutableName, maxDepth: 4);
                    if (exeFound is not null) return exeFound;
                }
            }
            catch
            {
                // Ignora biblioteca inacessível
            }
        }

        return null;
    }

    private static string? TryDiscoverRiotValorantExe()
    {
        try
        {
            string yamlPath = @"C:\ProgramData\Riot Games\Metadata\valorant.live\valorant.live.product_settings.yaml";
            if (File.Exists(yamlPath))
            {
                foreach (string line in File.ReadLines(yamlPath))
                {
                    if (line.TrimStart().StartsWith("product_install_full_path:", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        string rawDir = line[(idx + 1)..].Trim().Trim('"', '\'').Replace('/', '\\');
                        string candidate = Path.Combine(rawDir, "ShooterGame", "Binaries", "Win64", "VALORANT-Win64-Shipping.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }

            string defaultCandidate = @"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe";
            if (File.Exists(defaultCandidate)) return defaultCandidate;
        }
        catch
        {
            // Ignora
        }

        return null;
    }

    private static Dictionary<string, string> DiscoverEpicManifestInstalls()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string manifestsDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
            if (!Directory.Exists(manifestsDir)) return map;

            foreach (string itemFile in Directory.EnumerateFiles(manifestsDir, "*.item", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(itemFile));
                    string? installLoc = doc.RootElement.TryGetProperty("InstallLocation", out JsonElement il)
                        ? il.GetString()
                        : null;
                    string? launchExe = doc.RootElement.TryGetProperty("LaunchExecutable", out JsonElement le)
                        ? le.GetString()
                        : null;

                    if (!string.IsNullOrWhiteSpace(installLoc) && Directory.Exists(installLoc))
                    {
                        if (!string.IsNullOrWhiteSpace(launchExe))
                        {
                            string fullExe = Path.Combine(installLoc, launchExe.Replace('/', '\\'));
                            if (File.Exists(fullExe))
                            {
                                map[Path.GetFileName(fullExe)] = fullExe;
                            }
                        }

                        // Fortnite possui o binário principal Win64-Shipping na pasta Binaries\Win64
                        string fnCandidate = Path.Combine(
                            installLoc, "FortniteGame", "Binaries", "Win64", "FortniteClient-Win64-Shipping.exe");
                        if (File.Exists(fnCandidate))
                        {
                            map["FortniteClient-Win64-Shipping.exe"] = fnCandidate;
                        }
                    }
                }
                catch
                {
                    // Ignora manifesto corrompido
                }
            }
        }
        catch
        {
            // Ignora
        }

        return map;
    }

    private static List<string> DiscoverWindowsUninstallLocations()
    {
        var dirs = new List<string>();
         (RegistryKey Hive, string SubKey)[] roots =
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach ((RegistryKey hive, string subKeyPath) in roots)
        {
            try
            {
                using RegistryKey? root = hive.OpenSubKey(subKeyPath, writable: false);
                if (root is null) continue;

                foreach (string childName in root.GetSubKeyNames())
                {
                    try
                    {
                        using RegistryKey? appKey = root.OpenSubKey(childName, writable: false);
                        string? loc = appKey?.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(loc))
                        {
                            string clean = loc.Trim().Trim('"');
                            if (Directory.Exists(clean) && !dirs.Contains(clean, StringComparer.OrdinalIgnoreCase))
                            {
                                dirs.Add(clean);
                            }
                        }
                    }
                    catch
                    {
                        // Ignora chave inacessível
                    }
                }
            }
            catch
            {
                // Ignora
            }
        }

        // Pastas padrão comuns do Battle.net e BSG Launcher (Escape from Tarkov)
        string[] commonRoots =
        {
            @"C:\Program Files (x86)\Overwatch",
            @"C:\Program Files (x86)\Call of Duty",
            @"C:\Battlestate Games\EFT",
            @"C:\Battlestate Games\EFT (live)"
        };

        foreach (string c in commonRoots)
        {
            if (Directory.Exists(c) && !dirs.Contains(c, StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(c);
            }
        }

        return dirs;
    }

    private static string? TryFindInUninstallDirectories(string executableName, IReadOnlyList<string> installDirs)
    {
        foreach (string dir in installDirs)
        {
            string? found = FindExecutableBounded(dir, executableName, maxDepth: 3);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string? FindExecutableBounded(string rootDir, string targetExeName, int maxDepth)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return null;
        }

        try
        {
            string direct = Path.Combine(rootDir, targetExeName);
            if (File.Exists(direct))
            {
                return direct;
            }

            if (maxDepth <= 0) return null;

            foreach (string subDir in Directory.EnumerateDirectories(rootDir))
            {
                var info = new DirectoryInfo(subDir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                string? match = FindExecutableBounded(subDir, targetExeName, maxDepth - 1);
                if (match is not null)
                {
                    return match;
                }
            }
        }
        catch
        {
            // Ignora pasta sem permissão
        }

        return null;
    }

    #endregion

    #region Exportar & Importar Perfil (.json p/ Discord — Sanitizado LGPD)

    /// <summary>
    /// Exporta um perfil individual ou pacote de perfis para um arquivo .json escolhido pelo usuário,
    /// removendo 100% de caminhos locais ou dados do computador (pronto para compartilhar no Discord).
    /// </summary>
    public void ExportShareableJson(string destinationFilePath, IEnumerable<GamePresetProfile> profilesToExport)
    {
        var shareableItems = profilesToExport
            .Select(p => new ShareablePresetDto
            {
                DisplayName = p.DisplayName,
                ExecutableName = CompetitiveBoost.NormalizeGameExeName(p.ExecutableName),
                ArchetypeName = p.ArchetypeName,
                IsCustomMode = p.IsCustomMode,
                CpuBoostLevel = Math.Clamp(p.CpuBoostLevel, 0, 2),
                Timer05Ms = p.Timer05Ms,
                PauseServices = p.PauseServices,
                GpuTurboEnabled = p.GpuTurboEnabled,
                GpuTurboIntensity = p.GpuTurboIntensity,
                KeepShaderCacheIntact = p.KeepShaderCacheIntact,
                EnableRustAntiStutter = p.EnableRustAntiStutter,
                PurgeStandbyListBeforeLaunch = p.PurgeStandbyListBeforeLaunch,
                CustomLaunchArguments = SanitizeLaunchArguments(p.CustomLaunchArguments)
            })
            .ToList();

        var packet = new ShareablePresetPackage
        {
            Format = "GMZOpt.ShareablePreset.v1",
            ExportedBy = "GMZ Opt (Zero Personal Data)",
            Presets = shareableItems
        };

        string json = JsonSerializer.Serialize(packet, JsonOptions);
        File.WriteAllText(destinationFilePath, json);
        LocalLogger.Info($"Perfil (.json) exportado sem dados pessoais ({shareableItems.Count} jogo(s)).");
    }

    /// <summary>
    /// Importa e valida um arquivo .json compartilhado (ex: via Discord), bloqueando caminhos locais,
    /// binários de sistema e metacaracteres de shell antes de mesclar aos presets locais.
    /// </summary>
    public int ImportShareableJson(string sourceFilePath, IList<GamePresetProfile> currentPresets)
    {
        string json = File.ReadAllText(sourceFilePath);
        ShareablePresetPackage? packet = JsonSerializer.Deserialize<ShareablePresetPackage>(json, JsonOptions);

        if (packet?.Presets is null || packet.Presets.Count == 0)
        {
            return 0;
        }

        int importedCount = 0;

        foreach (ShareablePresetDto dto in packet.Presets)
        {
            string cleanExe = CompetitiveBoost.NormalizeGameExeName(dto.ExecutableName);
            if (string.IsNullOrWhiteSpace(cleanExe) || BlockedSystemExecutables.Contains(cleanExe))
            {
                continue;
            }

            string cleanArgs = SanitizeLaunchArguments(dto.CustomLaunchArguments);
            string cleanName = string.IsNullOrWhiteSpace(dto.DisplayName)
                ? Path.GetFileNameWithoutExtension(cleanExe)
                : dto.DisplayName.Trim();
            if (cleanName.Length > 60) cleanName = cleanName[..60];

            GamePresetProfile? existing = currentPresets.FirstOrDefault(p =>
                p.ExecutableName.Equals(cleanExe, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                existing.IsCustomMode = true;
                existing.CpuBoostLevel = Math.Clamp(dto.CpuBoostLevel, 0, 2);
                existing.Timer05Ms = dto.Timer05Ms;
                existing.PauseServices = dto.PauseServices;
                existing.GpuTurboEnabled = dto.GpuTurboEnabled;
                existing.GpuTurboIntensity = dto.GpuTurboEnabled ? dto.GpuTurboIntensity : GpuTurboIntensity.Off;
                existing.KeepShaderCacheIntact = dto.KeepShaderCacheIntact;
                existing.EnableRustAntiStutter = IsRustExecutable(cleanExe) || dto.EnableRustAntiStutter;
                existing.PurgeStandbyListBeforeLaunch = dto.PurgeStandbyListBeforeLaunch;
                existing.CustomLaunchArguments = cleanArgs;
            }
            else
            {
                currentPresets.Add(new GamePresetProfile
                {
                    DisplayName = cleanName,
                    ExecutableName = cleanExe,
                    ArchetypeName = string.IsNullOrWhiteSpace(dto.ArchetypeName) ? "Discord_Imported" : dto.ArchetypeName.Trim(),
                    LauncherSource = "Importado (.json)",
                    IsBuiltIn = false,
                    IsCustomMode = true,
                    CpuBoostLevel = Math.Clamp(dto.CpuBoostLevel, 0, 2),
                    Timer05Ms = dto.Timer05Ms,
                    PauseServices = dto.PauseServices,
                    GpuTurboEnabled = dto.GpuTurboEnabled,
                    GpuTurboIntensity = dto.GpuTurboEnabled ? dto.GpuTurboIntensity : GpuTurboIntensity.Off,
                    KeepShaderCacheIntact = dto.KeepShaderCacheIntact,
                    EnableRustAntiStutter = IsRustExecutable(cleanExe),
                    PurgeStandbyListBeforeLaunch = dto.PurgeStandbyListBeforeLaunch,
                    ForbidProcessorAffinity = IsRustExecutable(cleanExe),
                    CustomLaunchArguments = cleanArgs
                });
            }

            importedCount++;
        }

        if (importedCount > 0)
        {
            SavePresets(currentPresets.ToList());
            LocalLogger.Info($"Importação de perfil (.json) concluída: {importedCount} preset(s) aplicado(s).");
        }

        return importedCount;
    }

    public static string SanitizeLaunchArguments(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return string.Empty;
        }

        // Permite apenas flags seguras de jogos (-flag, +var, números, letras, pontos, underscores)
        string cleaned = UnsafeShellCharsRegex().Replace(rawArgs, string.Empty).Trim();
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }

    #endregion

    #region Catálogo Oficial dos 11 Jogos Competitivos Pré-Cadastrados

    public static List<GamePresetProfile> BuildBuiltInCompetitivePresets()
    {
        return new List<GamePresetProfile>
        {
            // 1. Valorant — Tactical_UE5
            new()
            {
                DisplayName = "Valorant",
                ExecutableName = "VALORANT-Win64-Shipping.exe",
                ArchetypeName = "Tactical_UE5",
                LauncherSource = "Riot Client",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Leve,
                KeepShaderCacheIntact = true
            },

            // 2. CS2 — Esports_Source2
            new()
            {
                DisplayName = "Counter-Strike 2 (CS2)",
                ExecutableName = "cs2.exe",
                ArchetypeName = "Esports_Source2",
                LauncherSource = "Steam",
                SteamAppId = 730,
                KnownFolderHint = "Counter-Strike Global Offensive",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = false,
                GpuTurboIntensity = GpuTurboIntensity.Off,
                KeepShaderCacheIntact = false
            },

            // 3. Deadlock — Esports_Source2
            new()
            {
                DisplayName = "Deadlock",
                ExecutableName = "project8.exe",
                ArchetypeName = "Esports_Source2",
                LauncherSource = "Steam",
                SteamAppId = 1422450,
                KnownFolderHint = "Deadlock",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Leve,
                KeepShaderCacheIntact = false
            },

            // 4. Overwatch 2 — Esports_Fast
            new()
            {
                DisplayName = "Overwatch 2",
                ExecutableName = "Overwatch.exe",
                ArchetypeName = "Esports_Fast",
                LauncherSource = "Battle.net / Steam",
                SteamAppId = 2357570,
                KnownFolderHint = "Overwatch",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Leve,
                KeepShaderCacheIntact = false
            },

            // 5. Rainbow Six Siege — Esports_Fast
            new()
            {
                DisplayName = "Rainbow Six Siege",
                ExecutableName = "RainbowSix.exe",
                ArchetypeName = "Esports_Fast",
                LauncherSource = "Steam / Ubisoft",
                SteamAppId = 359550,
                KnownFolderHint = "Tom Clancy's Rainbow Six Siege",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = false,
                GpuTurboIntensity = GpuTurboIntensity.Off,
                KeepShaderCacheIntact = false
            },

            // 6. Fortnite — BattleRoyale_UE5
            new()
            {
                DisplayName = "Fortnite",
                ExecutableName = "FortniteClient-Win64-Shipping.exe",
                ArchetypeName = "BattleRoyale_UE5",
                LauncherSource = "Epic Games",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Ativo,
                KeepShaderCacheIntact = true
            },

            // 7. PUBG — BattleRoyale_Heavy
            new()
            {
                DisplayName = "PUBG: Battlegrounds",
                ExecutableName = "TslGame.exe",
                ArchetypeName = "BattleRoyale_Heavy",
                LauncherSource = "Steam",
                SteamAppId = 578080,
                KnownFolderHint = "PUBG",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Ativo,
                KeepShaderCacheIntact = false
            },

            // 8. CoD MW4 / Warzone — BattleRoyale_Heavy
            new()
            {
                DisplayName = "CoD MW4 / Warzone",
                ExecutableName = "cod.exe",
                ArchetypeName = "BattleRoyale_Heavy",
                LauncherSource = "Battle.net / Steam",
                SteamAppId = 1938090,
                KnownFolderHint = "Call of Duty HQ",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Ativo,
                KeepShaderCacheIntact = false
            },

            // 9. Rust — Survival_RamHeavy (Módulo Anti-Stutter GC + Standby Purge + Sem ProcessorAffinity p/ EAC)
            new()
            {
                DisplayName = "Rust",
                ExecutableName = "RustClient.exe",
                ArchetypeName = "Survival_RamHeavy",
                LauncherSource = "Steam",
                SteamAppId = 252490,
                KnownFolderHint = "Rust",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Ativo,
                KeepShaderCacheIntact = false,
                EnableRustAntiStutter = true,
                PurgeStandbyListBeforeLaunch = true,
                ForbidProcessorAffinity = true
            },

            // 10. Escape from Tarkov — Survival_RamHeavy
            new()
            {
                DisplayName = "Escape from Tarkov",
                ExecutableName = "EscapeFromTarkov.exe",
                ArchetypeName = "Survival_RamHeavy",
                LauncherSource = "BSG Launcher",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Leve,
                KeepShaderCacheIntact = false,
                PurgeStandbyListBeforeLaunch = true
            },

            // 11. DayZ — Survival_RamHeavy
            new()
            {
                DisplayName = "DayZ",
                ExecutableName = "DayZ_x64.exe",
                ArchetypeName = "Survival_RamHeavy",
                LauncherSource = "Steam",
                SteamAppId = 221100,
                KnownFolderHint = "DayZ",
                IsBuiltIn = true,
                CpuBoostLevel = 2,
                Timer05Ms = true,
                PauseServices = true,
                GpuTurboEnabled = true,
                GpuTurboIntensity = GpuTurboIntensity.Leve,
                KeepShaderCacheIntact = false,
                PurgeStandbyListBeforeLaunch = true
            }
        };
    }

    private static void CopyCuratedFields(GamePresetProfile source, GamePresetProfile destination)
    {
        destination.DisplayName = source.DisplayName;
        destination.ArchetypeName = source.ArchetypeName;
        destination.SteamAppId = source.SteamAppId;
        destination.KnownFolderHint = source.KnownFolderHint;
        destination.CpuBoostLevel = source.CpuBoostLevel;
        destination.Timer05Ms = source.Timer05Ms;
        destination.PauseServices = source.PauseServices;
        destination.GpuTurboEnabled = source.GpuTurboEnabled;
        destination.GpuTurboIntensity = source.GpuTurboIntensity;
        destination.KeepShaderCacheIntact = source.KeepShaderCacheIntact;
        destination.EnableRustAntiStutter = source.EnableRustAntiStutter;
        destination.PurgeStandbyListBeforeLaunch = source.PurgeStandbyListBeforeLaunch;
        destination.ForbidProcessorAffinity = source.ForbidProcessorAffinity;
    }

    /// <summary>
    /// Retorna os argumentos de inicialização recomendados, seguros para Anti-Cheat, com explicação clara do
    /// Motivo (benefício esperado) e observação de Cautela para cada título competitivo.
    /// </summary>
    public static IReadOnlyList<RecommendedLaunchArgumentInfo> GetRecommendedLaunchArguments(
        string? executableName,
        double systemRamGb)
    {
        string exe = CompetitiveBoost.NormalizeGameExeName(executableName).ToLowerInvariant();
        bool has32Gb = Math.Round(systemRamGb, 1) >= 32.0;

        return exe switch
        {
            "project8.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-novid -nojoy",
                    "Pula vídeos introdutórios do motor Source 2 e desativa o polling contínuo de joysticks/controles DirectInput, reduzindo interrupções de thread de input.",
                    "Não utilize '-nojoy' caso jogue Deadlock com gamepad/controle conectado."),
                new(
                    "+fps_max 0",
                    "Destrava o limitador interno de quadros da engine Source 2 para menor latência de entrada (input lag) em monitores de 144 Hz / 240 Hz+.",
                    "Em notebooks com refrigeração limitada, prefira limitar o FPS levemente acima da taxa Hz do seu monitor.")
            },

            "rustclient.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    has32Gb ? "-gc.buffer 4096 -gc.incremental 1" : "-gc.buffer 2048 -gc.incremental 1",
                    "Amplia o buffer do Garbage Collector da Unity e distribui a limpeza de objetos incrementalmente, eliminando engasgos bruscos em combates e bases grandes.",
                    "Use 4096 apenas com 32 GB+ de RAM; em PCs com 16 GB mantenha 2048. Em PCs com 8 GB não aumente o buffer acima do padrão."),
                new(
                    "-headlerp_inertia 0",
                    "Remove a inércia de retorno da câmera após usar a visão livre (Alt-look), tornando o retorno da mira instantâneo e previsível.",
                    "Flag 100% oficial permitida pelo EasyAntiCheat; insira nas Opções de Inicialização da Steam ou direto no card.")
            },

            "cs2.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-novid -nojoy",
                    "Acelera o carregamento inicial do CS2 e evita varredura desnecessária de portas HID de joystick em segundo plano.",
                    "Evite flags legadas do CS:GO como '-high' ou '-threads', pois degradam o agendador nativo do Source 2."),
                new(
                    "+engine_low_latency_sleep_after_client_tick true",
                    "Alinha os micro-sleeps do motor logo após o processamento do tick do cliente, melhorando a consistência de frametime (1% Low FPS).",
                    "Se já utiliza NVIDIA Reflex no modo 'Ativado + Boost' dentro do jogo, compare ambos no benchmark.")
            },

            "fortniteclient-win64-shipping.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-nosplash -lanplay",
                    "Ignora a tela de splash inicial e ativa o modo de envio de pacotes com menor agrupamento de rede da Unreal Engine 5.",
                    "Em conexões Wi-Fi congestionadas com alta perda de pacotes, remova '-lanplay' caso perceba oscilações."),
                new(
                    "-NOTEXTURESTREAMING",
                    "Mantém as texturas principais carregadas na memória em vez de fazer streaming sob demanda durante construções e giros rápidos de 180°.",
                    "Recomendado apenas se sua GPU possuir 8 GB+ de VRAM dedicada e o sistema tiver ao menos 16 GB de RAM.")
            },

            "tslgame.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-NOSPLASH -USEALLAVAILABLECORES",
                    "Pula animações de abertura e instrui o pool de threads da Unreal Engine 4 a distribuir tarefas em todos os núcleos disponíveis.",
                    "Totalmente compatível com BattlEye; evite '-malloc=system' no Windows 11 moderno.")
            },

            "dayz_x64.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-nosplash -noPause",
                    "Remove telas de introdução e impede congelamento da simulação/áudio ao alternar rapidamente com Alt+Tab.",
                    "Seguro com BattlEye; não force '-cpuCount' acima da contagem real de núcleos físicos da sua CPU.")
            },

            "overwatch.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "--tank_WorkerThreadCount 8",
                    "Define explicitamente o número de worker threads do motor Tank (ajuste o número para o total de núcleos físicos da sua CPU) reduzindo contenção.",
                    "Substitua '8' pela quantidade exata de núcleos físicos do seu processador nas configurações de linha de comando do Battle.net/Steam.")
            },

            "rainbowsix.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "/belaunch -nosplash",
                    "Inicia diretamente com o bootstrapper oficial BattlEye sem carregar vídeos longos de abertura.",
                    "Mantenha sempre o BattlEye ativo para partidas ranqueadas.")
            },

            "cod.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-d3d12",
                    "Garante inicialização direta do pipeline DirectX 12 nativo sem fallback de diagnóstico após atualizações de driver.",
                    "Aguarde sempre 100% do pré-carregamento de shaders no menu antes de entrar na primeira partida.")
            },

            "escapefromtarkov.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-force-gfx-jobs native",
                    "Otimiza a submissão multithread de comandos gráficos da Unity para o driver DirectX, aliviando gargalo na main thread em mapas grandes como Streets.",
                    "Caso note artefatos visuais após um grande wipe/patch da engine, remova a flag no BSG Launcher.")
            },

            "valorant-win64-shipping.exe" => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-NOSPLASH",
                    "Reduz o tempo de transição inicial da Unreal Engine quando iniciado via atalho compatível.",
                    "Observação importante: o Riot Client e o Riot Vanguard gerenciam o executável principal automaticamente; priorize o ajuste IFEO e mantenha o Shader Cache intacto.")
            },

            _ => new List<RecommendedLaunchArgumentInfo>
            {
                new(
                    "-novid -nosplash",
                    "Padrão seguro suportado pela maioria dos motores Source e Unreal para pular vídeos iniciais de carregamento.",
                    "Verifique se o launcher do jogo específico aceita argumentos extras de linha de comando.")
            }
        };
    }

    [GeneratedRegex(@"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex(@"""installdir""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex AcfInstallDirRegex();

    [GeneratedRegex(@"[^A-Za-z0-9_\-\.\s=:+/]")]
    private static partial Regex UnsafeShellCharsRegex();

    #endregion
}

public sealed class GamePresetProfile
{
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutableName { get; set; } = string.Empty;
    public string ArchetypeName { get; set; } = "Custom_Profile";
    public string? LauncherSource { get; set; }
    public uint? SteamAppId { get; set; }
    public string? KnownFolderHint { get; set; }

    public bool IsBuiltIn { get; set; }
    public bool IsCustomMode { get; set; }
    public bool IsInstalled { get; set; }
    public string? DetectedInstallPath { get; set; }

    public int CpuBoostLevel { get; set; } = 2; // 0=Base Frio, 1=Padrão Windows, 2=Boost Máximo
    public bool Timer05Ms { get; set; } = true;
    public bool PauseServices { get; set; } = true;
    public bool GpuTurboEnabled { get; set; } = true;
    public GpuTurboIntensity GpuTurboIntensity { get; set; } = GpuTurboIntensity.Leve;
    public bool KeepShaderCacheIntact { get; set; }

    // Específicos de Survival / Rust
    public bool EnableRustAntiStutter { get; set; }
    public bool PurgeStandbyListBeforeLaunch { get; set; }
    public bool ForbidProcessorAffinity { get; set; }
    public string CustomLaunchArguments { get; set; } = string.Empty;
}

public sealed class GamePresetsStoreDocument
{
    public string SchemaVersion { get; set; } = "1.0";
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<GamePresetProfile> Presets { get; set; } = new();
}

public sealed class ShareablePresetPackage
{
    public string Format { get; set; } = "GMZOpt.ShareablePreset.v1";
    public string ExportedBy { get; set; } = "GMZ Opt";
    public List<ShareablePresetDto> Presets { get; set; } = new();
}

public sealed class ShareablePresetDto
{
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutableName { get; set; } = string.Empty;
    public string ArchetypeName { get; set; } = string.Empty;
    public bool IsCustomMode { get; set; }
    public int CpuBoostLevel { get; set; } = 2;
    public bool Timer05Ms { get; set; } = true;
    public bool PauseServices { get; set; } = true;
    public bool GpuTurboEnabled { get; set; }
    public GpuTurboIntensity GpuTurboIntensity { get; set; } = GpuTurboIntensity.Off;
    public bool KeepShaderCacheIntact { get; set; }
    public bool EnableRustAntiStutter { get; set; }
    public bool PurgeStandbyListBeforeLaunch { get; set; }
    public string CustomLaunchArguments { get; set; } = string.Empty;
}

public sealed record PreLaunchPreparationResult(
    bool StandbyListPurged,
    string InjectedArguments,
    string? LaunchFileName,
    string? LaunchArguments,
    bool ProcessorAffinityForbidden,
    string SummaryNotes);

public sealed record RecommendedLaunchArgumentInfo(
    string CommandFlag,
    string ReasonText,
    string CautionText);


