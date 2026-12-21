using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Serviço de atualização opcional e 100% User-Mode integrado ao GitHub Releases (Zero Telemetria / Sem Forçar Update):
/// - Verifica silenciosamente https://api.github.com/repos/Guilmss/GMZ-Opt/releases/latest com timeout curto (5s).
/// - Baixa o asset (.exe ou .zip) sob decisão explícita do usuário para %TEMP%\GMZOpt_Update com progresso (%).
/// - Gera %TEMP%\apply_update.cmd para substituir o executável após encerramento do PID atual e reabrir o app,
///   preservando integralmente factory_backup.json, preferences.json e presets.json em %LOCALAPPDATA%\GMZOpt\.
/// </summary>
public sealed class UpdateService
{
    private const string RepoOwner = "Guilmss";
    private const string RepoName = "GMZ-Opt";
    private static readonly string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    public static Version GetCurrentAppVersion()
    {
        Version? asmVer = Assembly.GetExecutingAssembly().GetName().Version;
        return NormalizeThreePartVersion(asmVer ?? new Version(3, 0, 0));
    }

    public static string GetCurrentAppVersionDisplay()
    {
        Version v = GetCurrentAppVersion();
        return $"v{v.Major}.{v.Minor}.{v.Build}";
    }

    /// <summary>
    /// Consulta a última release publicada no GitHub com timeout estrito de 5 segundos.
    /// Nunca lança exceções para a UI (falhas de rede são tratadas silenciosamente).
    /// </summary>
    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken externalToken = default)
    {
        Version currentVersion = GetCurrentAppVersion();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            using HttpResponseMessage response = await SharedHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    CheckSucceeded: false,
                    IsUpdateAvailable: false,
                    CurrentVersionDisplay: $"v{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}",
                    StatusMessage: "Nenhuma release publicada ou serviço GitHub indisponível no momento.",
                    ReleaseInfo: null);
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("draft", out JsonElement draftProp) && draftProp.ValueKind == JsonValueKind.True)
            {
                return BuildUpToDateResult(currentVersion);
            }

            string rawTag = root.TryGetProperty("tag_name", out JsonElement tagProp)
                ? (tagProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            if (!TryParseTagVersion(rawTag, out Version remoteVersion))
            {
                return BuildUpToDateResult(currentVersion);
            }

            if (remoteVersion <= currentVersion)
            {
                return BuildUpToDateResult(currentVersion);
            }

            string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlProp)
                ? (urlProp.GetString() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases")
                : $"https://github.com/{RepoOwner}/{RepoName}/releases";

            string rawBody = root.TryGetProperty("body", out JsonElement bodyProp)
                ? (bodyProp.GetString() ?? string.Empty)
                : string.Empty;

            (string? assetName, string? downloadUrl, long assetBytes) = SelectBestAsset(root);

            string cleanVersionTag = $"v{remoteVersion.Major}.{remoteVersion.Minor}.{remoteVersion.Build}";
            var info = new GitHubReleaseUpdateInfo(
                VersionTag: cleanVersionTag,
                ParsedVersion: remoteVersion,
                ReleasePageUrl: htmlUrl,
                AssetFileName: assetName,
                AssetDownloadUrl: downloadUrl,
                AssetSizeBytes: assetBytes,
                ReleaseNotesSummary: FormatReleaseNotesSummary(rawBody));

            return new UpdateCheckResult(
                CheckSucceeded: true,
                IsUpdateAvailable: true,
                CurrentVersionDisplay: $"v{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}",
                StatusMessage: $"Nova versão {cleanVersionTag} encontrada no GitHub Releases.",
                ReleaseInfo: info);
        }
        catch
        {
            // Silencioso caso o usuário esteja sem internet ou com firewall bloqueando GitHub
            return new UpdateCheckResult(
                CheckSucceeded: false,
                IsUpdateAvailable: false,
                CurrentVersionDisplay: $"v{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}",
                StatusMessage: "Sem conexão com o GitHub no momento (operação local segue normal).",
                ReleaseInfo: null);
        }
    }

    /// <summary>
    /// Baixa o asset (.exe ou .zip) para %TEMP%\GMZOpt_Update reportando progresso (0..100%)
    /// e inicia o script %TEMP%\apply_update.cmd em background para substituir o executável após o Shutdown.
    /// </summary>
    public async Task<UpdateApplyResult> DownloadAndStageUpdateAsync(
        GitHubReleaseUpdateInfo release,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Caso a release no GitHub não possua binário anexado, abre a página oficial de Releases no navegador
        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl) || string.IsNullOrWhiteSpace(release.AssetFileName))
        {
            try
            {
                Process.Start(new ProcessStartInfo(release.ReleasePageUrl) { UseShellExecute = true });
                return new UpdateApplyResult(false, ShutdownRequired: false, "Página oficial da release aberta no navegador.");
            }
            catch
            {
                return new UpdateApplyResult(false, ShutdownRequired: false, "Asset .exe/.zip não encontrado nesta release.");
            }
        }

        string? currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath) ||
            !File.Exists(currentExePath) ||
            Path.GetFileName(currentExePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateApplyResult(
                false,
                ShutdownRequired: false,
                "Auto-substituição disponível apenas a partir do executável publicado (GMZOpt.exe).");
        }

        string tempRoot = Path.GetTempPath();
        string stageDir = Path.Combine(tempRoot, "GMZOpt_Update");
        string safeFileName = Path.GetFileName(release.AssetFileName);
        string downloadedFilePath = Path.Combine(stageDir, safeFileName);
        string scriptPath = Path.Combine(tempRoot, "apply_update.cmd");

        try
        {
            if (Directory.Exists(stageDir))
            {
                Directory.Delete(stageDir, recursive: true);
            }
            Directory.CreateDirectory(stageDir);

            progress?.Report(0);

            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadCts.CancelAfter(TimeSpan.FromMinutes(5));

            using HttpResponseMessage response = await SharedHttpClient
                .GetAsync(release.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, downloadCts.Token)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? release.AssetSizeBytes;

            await using (Stream netStream = await response.Content.ReadAsStreamAsync(downloadCts.Token).ConfigureAwait(false))
            await using (var fileStream = new FileStream(downloadedFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                long downloaded = 0;
                int read;

                while ((read = await netStream.ReadAsync(buffer, downloadCts.Token).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), downloadCts.Token).ConfigureAwait(false);
                    downloaded += read;

                    if (totalBytes > 0)
                    {
                        double pct = Math.Clamp((downloaded * 100.0) / totalBytes, 0.0, 99.0);
                        progress?.Report(pct);
                    }
                }
            }

            var downloadedInfo = new FileInfo(downloadedFilePath);
            if (!downloadedInfo.Exists || downloadedInfo.Length < 32768)
            {
                return new UpdateApplyResult(false, ShutdownRequired: false, "O arquivo baixado está incompleto ou inválido.");
            }

            string stagedNewExePath = downloadedFilePath;
            if (safeFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string extractDir = Path.Combine(stageDir, "extracted");
                Directory.CreateDirectory(extractDir);
                ZipFile.ExtractToDirectory(downloadedFilePath, extractDir, overwriteFiles: true);

                string? foundExe = Directory.GetFiles(extractDir, "GMZOpt.exe", SearchOption.AllDirectories).FirstOrDefault()
                                   ?? Directory.GetFiles(extractDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault();

                if (string.IsNullOrWhiteSpace(foundExe))
                {
                    return new UpdateApplyResult(false, ShutdownRequired: false, "Nenhum executável GMZOpt.exe encontrado dentro do pacote .zip.");
                }

                stagedNewExePath = foundExe;
            }

            progress?.Report(100);

            int currentPid;
            using (var self = Process.GetCurrentProcess())
            {
                currentPid = self.Id;
            }

            string cmdContent = BuildApplyUpdateBatchScript(currentPid, stagedNewExePath, currentExePath, stageDir);
            await File.WriteAllTextAsync(scriptPath, cmdContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
                .ConfigureAwait(false);

            Process? updaterProc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C \"\"{scriptPath}\"\"",
                WorkingDirectory = tempRoot,
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (updaterProc is null)
            {
                return new UpdateApplyResult(false, ShutdownRequired: false, "Não foi possível iniciar o script temporário de atualização.");
            }

            LocalLogger.Info($"Atualização {release.VersionTag} preparada em %TEMP%\\GMZOpt_Update. Reiniciando executável...");
            return new UpdateApplyResult(true, ShutdownRequired: true, $"Aplicando atualização {release.VersionTag}...");
        }
        catch (OperationCanceledException)
        {
            return new UpdateApplyResult(false, ShutdownRequired: false, "Download da atualização cancelado ou tempo esgotado.");
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Falha durante download/preparação da atualização: {ex.Message}");
            return new UpdateApplyResult(false, ShutdownRequired: false, "Não foi possível baixar a atualização no momento.");
        }
    }

    private static string BuildApplyUpdateBatchScript(int oldPid, string stagedExePath, string targetExePath, string stageDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal");
        sb.AppendLine($"set \"OLD_PID={oldPid}\"");
        sb.AppendLine($"set \"SRC_EXE={stagedExePath}\"");
        sb.AppendLine($"set \"DST_EXE={targetExePath}\"");
        sb.AppendLine($"set \"STAGE_DIR={stageDir}\"");
        sb.AppendLine("timeout /t 2 /nobreak >nul");
        sb.AppendLine("for /L %%i in (1,1,15) do (");
        sb.AppendLine("    tasklist /FI \"PID eq %OLD_PID%\" 2>nul | find \"%OLD_PID%\" >nul");
        sb.AppendLine("    if errorlevel 1 goto :apply_copy");
        sb.AppendLine("    timeout /t 1 /nobreak >nul");
        sb.AppendLine(")");
        sb.AppendLine(":apply_copy");
        sb.AppendLine("copy /Y \"%SRC_EXE%\" \"%DST_EXE%\" >nul");
        sb.AppendLine("if errorlevel 1 (");
        sb.AppendLine("    timeout /t 2 /nobreak >nul");
        sb.AppendLine("    copy /Y \"%SRC_EXE%\" \"%DST_EXE%\" >nul");
        sb.AppendLine(")");
        sb.AppendLine("if exist \"%DST_EXE%\" (");
        sb.AppendLine("    start \"\" \"%DST_EXE%\"");
        sb.AppendLine(")");
        sb.AppendLine("rmdir /S /Q \"%STAGE_DIR%\" 2>nul");
        sb.AppendLine("(goto) 2>nul & del /F /Q \"%~f0\"");
        return sb.ToString();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(6)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("GMZOpt-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static UpdateCheckResult BuildUpToDateResult(Version current)
    {
        string verText = $"v{current.Major}.{current.Minor}.{current.Build}";
        return new UpdateCheckResult(
            CheckSucceeded: true,
            IsUpdateAvailable: false,
            CurrentVersionDisplay: verText,
            StatusMessage: $"Você está na versão mais recente ({verText}).",
            ReleaseInfo: null);
    }

    private static bool TryParseTagVersion(string rawTag, out Version normalizedVersion)
    {
        normalizedVersion = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(rawTag))
        {
            return false;
        }

        string cleaned = rawTag.Trim().TrimStart('v', 'V');
        int suffixIdx = cleaned.IndexOfAny(new[] { '-', '+', ' ' });
        if (suffixIdx > 0)
        {
            cleaned = cleaned[..suffixIdx];
        }

        string[] parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            cleaned = $"{parts[0]}.{parts[1]}.0";
        }

        if (!Version.TryParse(cleaned, out Version? parsed) || parsed is null)
        {
            return false;
        }

        normalizedVersion = NormalizeThreePartVersion(parsed);
        return true;
    }

    private static Version NormalizeThreePartVersion(Version v)
    {
        int major = Math.Max(0, v.Major);
        int minor = Math.Max(0, v.Minor);
        int build = Math.Max(0, v.Build);
        return new Version(major, minor, build);
    }

    private static (string? AssetName, string? DownloadUrl, long SizeBytes) SelectBestAsset(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out JsonElement assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
        {
            return (null, null, 0);
        }

        (string? Name, string? Url, long Size) exeCandidate = (null, null, 0);
        (string? Name, string? Url, long Size) zipCandidate = (null, null, 0);

        foreach (JsonElement asset in assetsProp.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out JsonElement nProp) ? (nProp.GetString() ?? string.Empty) : string.Empty;
            string url = asset.TryGetProperty("browser_download_url", out JsonElement uProp) ? (uProp.GetString() ?? string.Empty) : string.Empty;
            long size = asset.TryGetProperty("size", out JsonElement sProp) && sProp.TryGetInt64(out long sz) ? sz : 0;

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (name.Contains("GMZOpt", StringComparison.OrdinalIgnoreCase) || exeCandidate.Url is null)
                {
                    exeCandidate = (name, url, size);
                }
            }
            else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && zipCandidate.Url is null)
            {
                zipCandidate = (name, url, size);
            }
        }

        return exeCandidate.Url is not null ? exeCandidate : zipCandidate;
    }

    private static string FormatReleaseNotesSummary(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return string.Empty;
        }

        string normalized = rawBody
            .Replace("\r\n", "\n")
            .Replace("#", string.Empty)
            .Trim();

        var lines = normalized
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(5)
            .ToList();

        string joined = string.Join("\n", lines);
        return joined.Length > 420 ? joined[..417].TrimEnd() + "..." : joined;
    }
}

public sealed record GitHubReleaseUpdateInfo(
    string VersionTag,
    Version ParsedVersion,
    string ReleasePageUrl,
    string? AssetFileName,
    string? AssetDownloadUrl,
    long AssetSizeBytes,
    string ReleaseNotesSummary);

public sealed record UpdateCheckResult(
    bool CheckSucceeded,
    bool IsUpdateAvailable,
    string CurrentVersionDisplay,
    string StatusMessage,
    GitHubReleaseUpdateInfo? ReleaseInfo);

public sealed record UpdateApplyResult(
    bool Success,
    bool ShutdownRequired,
    string Message);
