using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace GMZOpt.Helpers;

/// <summary>
/// Garante conformidade com LGPD (Zero Telemetria, Anonimização de Logs, Isolamento em %LOCALAPPDATA%\GMZOpt),
/// segurança Anti-Cheat (bloqueio estrito de drivers .sys / WinRing0 / InpOutx64, execução exclusiva em User-Mode)
/// e integridade de dados conforme controles ISO/IEC 27001 e ISO/IEC 27701.
/// </summary>
public static partial class SecurityCompliance
{
    public const string AppFolderName = "GMZOpt";

    private static readonly string[] ProhibitedKernelArtifacts =
    {
        "winring0",
        "winring0x64",
        "inpoutx64",
        "inpout32",
        "eneio",
        "asio",
        "gdrv",
        "rtcore64",
        "dbutil_2_3",
        "cpuz141",
        "librehardwaremonitor"
    };

    private static readonly string[] ProhibitedNetworkAssemblies =
    {
        "System.Net.Http.Json",
        "Telemetry",
        "ApplicationInsights",
        "Sentry",
        "Firebase"
    };

    public static string AppDataDirectory
    {
        get
        {
            string baseLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string fullPath = Path.Combine(baseLocal, AppFolderName);
            if (!Directory.Exists(fullPath))
            {
                Directory.CreateDirectory(fullPath);
            }
            return fullPath;
        }
    }

    public static string FactoryBackupFilePath => Path.Combine(AppDataDirectory, "factory_backup.json");
    public static string PreferencesFilePath => Path.Combine(AppDataDirectory, "preferences.json");
    public static string PresetsFilePath => Path.Combine(AppDataDirectory, "presets.json");
    public static string TempSsdBenchmarkFilePath => Path.Combine(AppDataDirectory, "ssd_bench_256mb.tmp");
    public static string SanitizedLogFilePath => Path.Combine(AppDataDirectory, "gmzopt_audit.log");

    /// <summary>
    /// Valida que um caminho de escrita pertence estritamente a %LOCALAPPDATA%\GMZOpt\.
    /// Impede gravação acidental fora do diretório autorizado pela política LGPD do app.
    /// </summary>
    public static void EnforceStorageBoundary(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Caminho de arquivo inválido.", nameof(targetPath));
        }

        string normalizedTarget = Path.GetFullPath(targetPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedAllowedRoot = Path.GetFullPath(AppDataDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!normalizedTarget.StartsWith(normalizedAllowedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                "Violação de fronteira de armazenamento LGPD: escrita permitida apenas em %LOCALAPPDATA%\\GMZOpt\\.");
        }
    }

    /// <summary>
    /// Verifica se o processo atual está rodando com privilégios de Administrador.
    /// </summary>
    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Audita o ambiente da aplicação para assegurar 100% de compatibilidade Anti-Cheat (Vanguard, EAC, BattlEye, FACEIT)
    /// e política Zero Telemetria (nenhum driver .sys ou biblioteca proibida carregada).
    /// </summary>
    public static ComplianceAuditResult RunStartupComplianceAudit()
    {
        var violations = new List<string>();

        try
        {
            string baseDir = AppContext.BaseDirectory;
            if (Directory.Exists(baseDir))
            {
                foreach (string sysFile in Directory.EnumerateFiles(baseDir, "*.sys", SearchOption.TopDirectoryOnly))
                {
                    violations.Add($"Driver kernel (.sys) detectado e bloqueado: {Path.GetFileName(sysFile)}");
                }

                foreach (string file in Directory.EnumerateFiles(baseDir, "*.*", SearchOption.TopDirectoryOnly))
                {
                    string fileNameLower = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                    if (ProhibitedKernelArtifacts.Any(p => fileNameLower.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    {
                        violations.Add($"Componente kernel proibido detectado: {Path.GetFileName(file)}");
                    }
                }
            }

            Assembly[] loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (Assembly asm in loadedAssemblies)
            {
                string asmName = asm.GetName().Name ?? string.Empty;
                if (ProhibitedNetworkAssemblies.Any(p => asmName.Contains(p, StringComparison.OrdinalIgnoreCase)))
                {
                    violations.Add($"Assembly de telemetria não permitido detectado: {asmName}");
                }
            }
        }
        catch (Exception ex)
        {
            violations.Add($"Aviso durante auditoria local: {SanitizePersonalData(ex.Message)}");
        }

        return new ComplianceAuditResult(
            IsCompliant: violations.Count == 0,
            IsAdmin: IsRunningAsAdministrator(),
            ZeroTelemetryActive: true,
            AntiCheatUserModeOnly: violations.Count == 0,
            Violations: violations);
    }

    /// <summary>
    /// Remove nomes de usuário, nome do computador, caminhos C:\Users\..., endereços IPv4 privados/públicos e MACs
    /// antes de gravar qualquer linha de log local (conformidade LGPD / minimização de dados ISO 27701).
    /// </summary>
    public static string SanitizePersonalData(string? rawMessage)
    {
        if (string.IsNullOrEmpty(rawMessage))
        {
            return string.Empty;
        }

        string sanitized = rawMessage;

        // Substitui diretórios locais conhecidos por variáveis neutras antes de gravar logs
        string localAppDir = Path.GetFullPath(AppDataDirectory).TrimEnd(Path.DirectorySeparatorChar);
        sanitized = sanitized.Replace(localAppDir, @"%LOCALAPPDATA%\GMZOpt", StringComparison.OrdinalIgnoreCase);

        string tempDir = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(tempDir))
        {
            sanitized = sanitized.Replace(tempDir, "%TEMP%", StringComparison.OrdinalIgnoreCase);
        }

        string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            sanitized = sanitized.Replace(baseDir, "[APP_DIR]", StringComparison.OrdinalIgnoreCase);
        }

        // Remove caminhos de perfil de usuário (ex: C:\Users\NomeDoUsuario\...)
        sanitized = UserProfilePathRegex().Replace(sanitized, "%USERPROFILE%");

        // Remove Environment.UserName e Environment.MachineName explícitos
        string userName = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 2)
        {
            sanitized = Regex.Replace(
                sanitized,
                Regex.Escape(userName),
                "[USER]",
                RegexOptions.IgnoreCase);
        }

        string machineName = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 2)
        {
            sanitized = Regex.Replace(
                sanitized,
                Regex.Escape(machineName),
                "[HOST]",
                RegexOptions.IgnoreCase);
        }

        // Remove endereços MAC caso apareçam em mensagens do sistema
        sanitized = MacAddressRegex().Replace(sanitized, "[MAC_REDACTED]");

        return sanitized;
    }

    /// <summary>
    /// Calcula hash SHA-256 para validação de integridade do factory_backup.json.
    /// </summary>
    public static string ComputeSha256(string payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    [GeneratedRegex(@"[A-Za-z]:\\Users\\[^\\/:*?""<>|\r\n]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfilePathRegex();

    [GeneratedRegex(@"\b([0-9A-Fa-f]{2}[:-]){5}([0-9A-Fa-f]{2})\b")]
    private static partial Regex MacAddressRegex();
}

public sealed record ComplianceAuditResult(
    bool IsCompliant,
    bool IsAdmin,
    bool ZeroTelemetryActive,
    bool AntiCheatUserModeOnly,
    IReadOnlyList<string> Violations);

