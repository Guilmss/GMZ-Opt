using System.IO;
using System.Runtime.InteropServices;
using System.Security;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

public enum CleanerCategoryId
{
    SystemTemp = 1,
    GpuShaderCache = 2,
    LogsAndRecycleBin = 3,
    BrowserAndLauncherCache = 4
}

/// <summary>
/// Motor de limpeza segura do GMZOpt conectado à Aba 2 (Limpeza Clean).
/// Implementa travas de segurança alinhadas à ISO/IEC 25010 (Confiabilidade e Segurança):
/// - Validação estrita com Path.GetFullPath() contra whitelist canônica + denylist explícita
///   (proibido tocar em Downloads, Documentos, Prefetch, Saves, Cookies ou Logins).
/// - Bloqueio total de FileAttributes.ReparsePoint (links simbólicos / junctions).
/// - Preservação automática de arquivos modificados há menos de 24 horas.
/// - Tratamento resiliente de IOException / UnauthorizedAccessException para pular arquivos em uso.
/// - Fluxo obrigatório em 2 passos: 1) Analisar Lixo -> 2) Limpar Agora.
/// </summary>
public sealed class SystemCleaner
{
    private static readonly TimeSpan MinimumFileAge = TimeSpan.FromHours(24);

    // Nomes de arquivos sensíveis bloqueados em qualquer circunstância (defesa em profundidade p/ logins e cookies)
    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookies",
        "Cookies-journal",
        "Login Data",
        "Login Data-journal",
        "Login Data For Account",
        "Login Data For Account-journal",
        "Web Data",
        "Web Data-journal",
        "Bookmarks",
        "Bookmarks.bak",
        "Preferences",
        "Secure Preferences",
        "History",
        "History-journal",
        "Favicons",
        "Shortcuts",
        "Visited Links",
        "factory_backup.json",
        "preferences.json"
    };

    private readonly IReadOnlyDictionary<CleanerCategoryId, IReadOnlyList<string>> _categoryWhitelists;
    private readonly IReadOnlyList<string> _allAllowedRootsNormalized;
    private readonly IReadOnlyList<string> _forbiddenRootsNormalized;

    public SystemCleaner()
    {
        _forbiddenRootsNormalized = BuildForbiddenRoots();
        _categoryWhitelists = BuildCategoryWhitelists();
        _allAllowedRootsNormalized = _categoryWhitelists.Values
            .SelectMany(paths => paths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    #region Win32 Shell32 Recycle Bin Interop (User-Mode)

    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;

#pragma warning disable CS0649
    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }
#pragma warning restore CS0649

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    #endregion

    /// <summary>
    /// Passo 1: Analisa o volume de arquivos elegíveis (&gt; 24h, sem ReparsePoint, dentro da whitelist)
    /// para as categorias selecionadas, sem apagar nenhum arquivo.
    /// </summary>
    public async Task<CleanerAnalysisReport> AnalyzeAsync(
        IReadOnlyCollection<CleanerCategoryId> selectedCategories,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            DateTime referenceUtc = DateTime.UtcNow;
            var categoryResults = new List<CategoryAnalysisSummary>();

            foreach (CleanerCategoryId category in Enum.GetValues<CleanerCategoryId>())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!selectedCategories.Contains(category))
                {
                    categoryResults.Add(new CategoryAnalysisSummary(
                        Category: category,
                        WasAnalyzed: false,
                        EligibleBytes: 0,
                        EligibleFilesCount: 0,
                        SkippedRecentCount: 0,
                        SkippedLockedOrProtectedCount: 0,
                        EligibleFiles: Array.Empty<string>(),
                        IncludesRecycleBin: false));
                    continue;
                }

                long bytesFound = 0;
                int eligibleCount = 0;
                int skippedRecent = 0;
                int skippedLocked = 0;
                var eligibleFiles = new List<string>();
                bool hasRecycleBinItems = false;

                if (_categoryWhitelists.TryGetValue(category, out IReadOnlyList<string>? roots))
                {
                    foreach (string root in roots)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ScanWhitelistedDirectory(
                            rootDirectory: root,
                            referenceUtc: referenceUtc,
                            eligibleFiles: eligibleFiles,
                            bytesFound: ref bytesFound,
                            eligibleCount: ref eligibleCount,
                            skippedRecent: ref skippedRecent,
                            skippedLocked: ref skippedLocked,
                            cancellationToken: cancellationToken);
                    }
                }

                if (category == CleanerCategoryId.LogsAndRecycleBin)
                {
                    (long rbBytes, long rbItems) = QueryRecycleBinStatus();
                    if (rbBytes > 0 || rbItems > 0)
                    {
                        bytesFound += Math.Max(0, rbBytes);
                        eligibleCount += (int)Math.Min(int.MaxValue, Math.Max(0, rbItems));
                        hasRecycleBinItems = true;
                    }
                }

                categoryResults.Add(new CategoryAnalysisSummary(
                    Category: category,
                    WasAnalyzed: true,
                    EligibleBytes: bytesFound,
                    EligibleFilesCount: eligibleCount,
                    SkippedRecentCount: skippedRecent,
                    SkippedLockedOrProtectedCount: skippedLocked,
                    EligibleFiles: eligibleFiles,
                    IncludesRecycleBin: hasRecycleBinItems));
            }

            long totalBytes = categoryResults.Where(c => c.WasAnalyzed).Sum(c => c.EligibleBytes);
            int totalFiles = categoryResults.Where(c => c.WasAnalyzed).Sum(c => c.EligibleFilesCount);

            LocalLogger.Info(
                $"Análise de limpeza concluída: {FormatBytes(totalBytes)} elegíveis ({totalFiles} itens > 24h).");

            return new CleanerAnalysisReport(
                AnalyzedAtUtc: referenceUtc,
                Categories: categoryResults,
                TotalEligibleBytes: totalBytes,
                TotalEligibleItems: totalFiles);
        }, cancellationToken);
    }

    /// <summary>
    /// Passo 2: Executa a remoção segura apenas dos itens previamente validados na análise
    /// para as categorias marcadas, revalidando whitelist, ReparsePoint e idade &gt;= 24h.
    /// </summary>
    public async Task<CleanerExecutionReport> CleanAsync(
        CleanerAnalysisReport analysisReport,
        IReadOnlyCollection<CleanerCategoryId> confirmedCategories,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysisReport);

        return await Task.Run(() =>
        {
            DateTime referenceUtc = DateTime.UtcNow;
            long freedBytes = 0;
            int deletedItems = 0;
            int skippedInUse = 0;
            var perCategoryFreed = new Dictionary<CleanerCategoryId, long>();

            foreach (CategoryAnalysisSummary catSummary in analysisReport.Categories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!catSummary.WasAnalyzed || !confirmedCategories.Contains(catSummary.Category))
                {
                    continue;
                }

                long catBytes = 0;

                foreach (string candidateFile in catSummary.EligibleFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        string fullPath = Path.GetFullPath(candidateFile);

                        // Trava 1: Whitelist estrita + Denylist + Nome protegido
                        if (!IsPathStrictlyWhitelisted(fullPath) || IsProtectedFileName(fullPath))
                        {
                            skippedInUse++;
                            continue;
                        }

                        var fileInfo = new FileInfo(fullPath);
                        if (!fileInfo.Exists)
                        {
                            continue;
                        }

                        // Trava 2: Ignorar ReparsePoint (links simbólicos / junctions)
                        if (HasReparsePoint(fileInfo.Attributes) ||
                            (fileInfo.Directory is not null && ContainsReparsePointInAncestry(fileInfo.Directory)))
                        {
                            skippedInUse++;
                            continue;
                        }

                        // Trava 3: Ignorar arquivos modificados há menos de 24 horas
                        if (!IsOlderThan24Hours(fileInfo.LastWriteTimeUtc, referenceUtc))
                        {
                            continue;
                        }

                        long length = fileInfo.Length;

                        // Remove atributo ReadOnly se presente em cache temporário antigo, mantendo captura segura
                        if ((fileInfo.Attributes & FileAttributes.ReadOnly) != 0)
                        {
                            fileInfo.Attributes &= ~FileAttributes.ReadOnly;
                        }

                        fileInfo.Delete();

                        freedBytes += length;
                        catBytes += length;
                        deletedItems++;
                    }
                    catch (IOException)
                    {
                        // Arquivo em uso por outro processo — pulado com segurança
                        skippedInUse++;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Sem permissão ou protegido pelo sistema — pulado com segurança
                        skippedInUse++;
                    }
                    catch (SecurityException)
                    {
                        skippedInUse++;
                    }
                    catch
                    {
                        skippedInUse++;
                    }
                }

                // Esvaziar Lixeira caso Categoria 3 esteja selecionada
                if (catSummary.Category == CleanerCategoryId.LogsAndRecycleBin && catSummary.IncludesRecycleBin)
                {
                    (long rbBytesBefore, long rbItemsBefore) = QueryRecycleBinStatus();
                    if (rbBytesBefore > 0 || rbItemsBefore > 0)
                    {
                        try
                        {
                            uint flags = SherbNoConfirmation | SherbNoProgressUi | SherbNoSound;
                            int hr = SHEmptyRecycleBinW(IntPtr.Zero, null, flags);
                            if (hr >= 0)
                            {
                                freedBytes += Math.Max(0, rbBytesBefore);
                                catBytes += Math.Max(0, rbBytesBefore);
                                deletedItems += (int)Math.Min(int.MaxValue, Math.Max(1, rbItemsBefore));
                            }
                        }
                        catch
                        {
                            skippedInUse++;
                        }
                    }
                }

                // Limpa subpastas vazias (sem jamais remover a pasta raiz da whitelist nem seguir ReparsePoints)
                if (_categoryWhitelists.TryGetValue(catSummary.Category, out IReadOnlyList<string>? roots))
                {
                    foreach (string root in roots)
                    {
                        PruneEmptySubdirectoriesSafely(root);
                    }
                }

                perCategoryFreed[catSummary.Category] = catBytes;
            }

            LocalLogger.Info(
                $"Limpeza concluída: {FormatBytes(freedBytes)} liberados ({deletedItems} itens removidos, {skippedInUse} em uso ignorados).");

            return new CleanerExecutionReport(
                FreedBytes: freedBytes,
                DeletedItemsCount: deletedItems,
                SkippedInUseCount: skippedInUse,
                FreedBytesByCategory: perCategoryFreed);
        }, cancellationToken);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0,0 MB";
        double mb = bytes / (1024.0 * 1024.0);
        if (mb < 1024.0)
        {
            return $"{mb:0.0} MB";
        }

        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
    }

    #region Whitelist, Forbidden Paths & Safety Guards

    private void ScanWhitelistedDirectory(
        string rootDirectory,
        DateTime referenceUtc,
        List<string> eligibleFiles,
        ref long bytesFound,
        ref int eligibleCount,
        ref int skippedRecent,
        ref int skippedLocked,
        CancellationToken cancellationToken)
    {
        string canonicalRoot;
        try
        {
            canonicalRoot = Path.GetFullPath(rootDirectory);
        }
        catch
        {
            return;
        }

        if (!IsPathStrictlyWhitelisted(canonicalRoot) || !Directory.Exists(canonicalRoot))
        {
            return;
        }

        var rootInfo = new DirectoryInfo(canonicalRoot);
        try
        {
            if (HasReparsePoint(rootInfo.Attributes))
            {
                return;
            }
        }
        catch
        {
            return;
        }

        // Travessia iterativa (evita StackOverflow e ignora ReparsePoints em cada nível)
        var pendingDirs = new Stack<DirectoryInfo>();
        pendingDirs.Push(rootInfo);

        while (pendingDirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DirectoryInfo currentDir = pendingDirs.Pop();

            string currentFull;
            try
            {
                currentFull = Path.GetFullPath(currentDir.FullName);
                if (!IsPathStrictlyWhitelisted(currentFull) || HasReparsePoint(currentDir.Attributes))
                {
                    continue;
                }
            }
            catch
            {
                skippedLocked++;
                continue;
            }

            // Enumerar arquivos do diretório atual com captura de IOException / UnauthorizedAccessException
            FileInfo[] files;
            try
            {
                files = currentDir.GetFiles();
            }
            catch (UnauthorizedAccessException)
            {
                skippedLocked++;
                continue;
            }
            catch (IOException)
            {
                skippedLocked++;
                continue;
            }
            catch
            {
                continue;
            }

            foreach (FileInfo file in files)
            {
                try
                {
                    string fileFull = Path.GetFullPath(file.FullName);

                    if (!IsPathStrictlyWhitelisted(fileFull) || IsProtectedFileName(fileFull))
                    {
                        continue;
                    }

                    if (HasReparsePoint(file.Attributes))
                    {
                        continue;
                    }

                    if (!IsOlderThan24Hours(file.LastWriteTimeUtc, referenceUtc))
                    {
                        skippedRecent++;
                        continue;
                    }

                    long len = file.Length;
                    bytesFound += Math.Max(0, len);
                    eligibleCount++;
                    eligibleFiles.Add(fileFull);
                }
                catch (UnauthorizedAccessException)
                {
                    skippedLocked++;
                }
                catch (IOException)
                {
                    skippedLocked++;
                }
                catch
                {
                    skippedLocked++;
                }
            }

            // Enumerar subdiretórios seguros (sem ReparsePoint)
            DirectoryInfo[] subDirs;
            try
            {
                subDirs = currentDir.GetDirectories();
            }
            catch (UnauthorizedAccessException)
            {
                skippedLocked++;
                continue;
            }
            catch (IOException)
            {
                skippedLocked++;
                continue;
            }
            catch
            {
                continue;
            }

            foreach (DirectoryInfo sub in subDirs)
            {
                try
                {
                    if (HasReparsePoint(sub.Attributes))
                    {
                        continue;
                    }

                    string subFull = Path.GetFullPath(sub.FullName);
                    if (IsPathStrictlyWhitelisted(subFull))
                    {
                        pendingDirs.Push(sub);
                    }
                }
                catch
                {
                    skippedLocked++;
                }
            }
        }
    }

    private void PruneEmptySubdirectoriesSafely(string rootDirectory)
    {
        try
        {
            string canonicalRoot = NormalizeDirectoryPath(Path.GetFullPath(rootDirectory));
            if (!Directory.Exists(canonicalRoot)) return;

            var rootInfo = new DirectoryInfo(canonicalRoot);
            if (HasReparsePoint(rootInfo.Attributes)) return;

            foreach (DirectoryInfo sub in rootInfo.GetDirectories("*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (HasReparsePoint(sub.Attributes)) continue;
                    string subFull = Path.GetFullPath(sub.FullName);
                    if (!IsPathStrictlyWhitelisted(subFull)) continue;

                    if (!Directory.EnumerateFileSystemEntries(subFull).Any())
                    {
                        sub.Delete(recursive: false);
                    }
                }
                catch
                {
                    // Ignora subpasta em uso
                }
            }
        }
        catch
        {
            // Ignora falha silenciosamente
        }
    }

    /// <summary>
    /// Valida o caminho resolvido com Path.GetFullPath() contra a denylist de pastas proibidas
    /// (Downloads, Documentos, Prefetch, Saves, GMZOpt) e verifica se está contido na whitelist estrita.
    /// </summary>
    public bool IsPathStrictlyWhitelisted(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        string normalizedCandidate;
        try
        {
            normalizedCandidate = NormalizeDirectoryPath(Path.GetFullPath(rawPath));
        }
        catch
        {
            return false;
        }

        // Nunca varrer ou tocar em Downloads, Documentos, Prefetch, Saves ou dados do próprio GMZOpt
        foreach (string forbidden in _forbiddenRootsNormalized)
        {
            if (normalizedCandidate.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Deve pertencer estritamente a uma das raízes autorizadas da whitelist
        foreach (string allowedRoot in _allAllowedRootsNormalized)
        {
            if (normalizedCandidate.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProtectedFileName(string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        return string.IsNullOrWhiteSpace(fileName) || ProtectedFileNames.Contains(fileName);
    }

    private static bool HasReparsePoint(FileAttributes attributes)
        => (attributes & FileAttributes.ReparsePoint) != 0;

    private bool ContainsReparsePointInAncestry(DirectoryInfo directory)
    {
        DirectoryInfo? current = directory;
        while (current is not null)
        {
            try
            {
                string full = NormalizeDirectoryPath(Path.GetFullPath(current.FullName));
                if (!_allAllowedRootsNormalized.Any(r => full.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                {
                    break;
                }

                if (HasReparsePoint(current.Attributes))
                {
                    return true;
                }

                current = current.Parent;
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOlderThan24Hours(DateTime lastWriteUtc, DateTime referenceUtc)
    {
        if (lastWriteUtc > referenceUtc)
        {
            return false;
        }

        return (referenceUtc - lastWriteUtc) >= MinimumFileAge;
    }

    private static (long Bytes, long Items) QueryRecycleBinStatus()
    {
        try
        {
            var info = new ShQueryRbInfo
            {
                cbSize = (uint)Marshal.SizeOf<ShQueryRbInfo>()
            };

            int hr = SHQueryRecycleBinW(null, ref info);
            if (hr == 0)
            {
                return (Math.Max(0, info.i64Size), Math.Max(0, info.i64NumItems));
            }
        }
        catch
        {
            // Ignora caso shell32 retorne erro em ambiente restrito
        }

        return (0, 0);
    }

    private IReadOnlyDictionary<CleanerCategoryId, IReadOnlyList<string>> BuildCategoryWhitelists()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        var dict = new Dictionary<CleanerCategoryId, IReadOnlyList<string>>
        {
            // 1. Temporários do Sistema: %TEMP%, C:\Windows\Temp e C:\Windows\SoftwareDistribution\Download
            [CleanerCategoryId.SystemTemp] = NormalizeDistinctValidRoots(new[]
            {
                Path.GetTempPath(),
                Path.Combine(windowsDir, "Temp"),
                Path.Combine(windowsDir, "SoftwareDistribution", "Download")
            }),

            // 2. Cache de Shaders de GPU: NVIDIA DXCache/GLCache, AMD DxCache e D3DSCache
            [CleanerCategoryId.GpuShaderCache] = NormalizeDistinctValidRoots(new[]
            {
                Path.Combine(localAppData, "NVIDIA", "DXCache"),
                Path.Combine(localAppData, "NVIDIA", "GLCache"),
                Path.Combine(localAppData, "AMD", "DxCache"),
                Path.Combine(localAppData, "D3DSCache")
            }),

            // 3. Logs e Lixeira: C:\Windows\Minidump, %LOCALAPPDATA%\CrashDumps (+ SHEmptyRecycleBin)
            [CleanerCategoryId.LogsAndRecycleBin] = NormalizeDistinctValidRoots(new[]
            {
                Path.Combine(windowsDir, "Minidump"),
                Path.Combine(localAppData, "CrashDumps")
            }),

            // 4. Cache de Navegadores e Launchers: Apenas subpastas Cache e Code Cache
            [CleanerCategoryId.BrowserAndLauncherCache] = BuildBrowserAndLauncherCacheRoots(localAppData, roamingAppData)
        };

        return dict;
    }

    private IReadOnlyList<string> BuildBrowserAndLauncherCacheRoots(string localAppData, string roamingAppData)
    {
        var rawCandidates = new List<string>();

        // Chromium Browsers: Chrome, Edge e Brave (apenas Default e Profile *, e dentro deles apenas Cache e Code Cache)
        string[] browserUserDataRoots =
        {
            Path.Combine(localAppData, "Google", "Chrome", "User Data"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data")
        };

        foreach (string userDataDir in browserUserDataRoots)
        {
            AddChromiumProfileCacheFolders(userDataDir, rawCandidates);
        }

        // Steam (htmlcache -> apenas subpastas Cache e Code Cache, preservando Cookies/Local Storage)
        string steamHtmlCache = Path.Combine(localAppData, "Steam", "htmlcache");
        rawCandidates.Add(Path.Combine(steamHtmlCache, "Cache"));
        rawCandidates.Add(Path.Combine(steamHtmlCache, "Code Cache"));

        // Discord (apenas subpastas Cache e Code Cache, preservando tokens/logins/cookies)
        string discordRoaming = Path.Combine(roamingAppData, "discord");
        rawCandidates.Add(Path.Combine(discordRoaming, "Cache"));
        rawCandidates.Add(Path.Combine(discordRoaming, "Code Cache"));

        string discordLocal = Path.Combine(localAppData, "Discord");
        rawCandidates.Add(Path.Combine(discordLocal, "Cache"));
        rawCandidates.Add(Path.Combine(discordLocal, "Code Cache"));

        return NormalizeDistinctValidRoots(rawCandidates);
    }

    private static void AddChromiumProfileCacheFolders(string userDataRoot, List<string> targetList)
    {
        try
        {
            string fullUserData = Path.GetFullPath(userDataRoot);
            if (!Directory.Exists(fullUserData))
            {
                // Mesmo se ainda não existir, adiciona Default\Cache e Default\Code Cache para whitelist estável
                targetList.Add(Path.Combine(fullUserData, "Default", "Cache"));
                targetList.Add(Path.Combine(fullUserData, "Default", "Code Cache"));
                return;
            }

            var rootInfo = new DirectoryInfo(fullUserData);
            if (HasReparsePoint(rootInfo.Attributes))
            {
                return;
            }

            foreach (DirectoryInfo sub in rootInfo.GetDirectories("*", SearchOption.TopDirectoryOnly))
            {
                if (HasReparsePoint(sub.Attributes))
                {
                    continue;
                }

                bool isStandardProfile =
                    sub.Name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    sub.Name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);

                if (isStandardProfile)
                {
                    targetList.Add(Path.Combine(sub.FullName, "Cache"));
                    targetList.Add(Path.Combine(sub.FullName, "Code Cache"));
                }
            }
        }
        catch
        {
            // Ignora perfil inacessível
        }
    }

    private static IReadOnlyList<string> BuildForbiddenRoots()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string commonDocs = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var rawForbidden = new List<string>
        {
            // Nunca varrer Downloads, Documentos, Prefetch ou Saves
            Path.Combine(userProfile, "Downloads"),
            docs,
            commonDocs,
            Path.Combine(userProfile, "Documents"),
            desktop,
            Path.Combine(windowsDir, "Prefetch"),
            Path.Combine(userProfile, "Saved Games"),
            Path.Combine(docs, "My Games"),
            Path.Combine(localAppData, SecurityCompliance.AppFolderName)
        };

        return rawForbidden
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p =>
            {
                try { return NormalizeDirectoryPath(Path.GetFullPath(p)); }
                catch { return string.Empty; }
            })
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private IReadOnlyList<string> NormalizeDistinctValidRoots(IEnumerable<string> rawPaths)
    {
        var list = new List<string>();
        foreach (string raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                string normalized = NormalizeDirectoryPath(Path.GetFullPath(raw));
                if (_forbiddenRootsNormalized.Any(f => normalized.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!list.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(normalized);
                }
            }
            catch
            {
                // Ignora caminho malformado
            }
        }

        return list;
    }

    private static string NormalizeDirectoryPath(string fullPath)
    {
        string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed + Path.DirectorySeparatorChar;
    }

    #endregion
}

public sealed record CategoryAnalysisSummary(
    CleanerCategoryId Category,
    bool WasAnalyzed,
    long EligibleBytes,
    int EligibleFilesCount,
    int SkippedRecentCount,
    int SkippedLockedOrProtectedCount,
    IReadOnlyList<string> EligibleFiles,
    bool IncludesRecycleBin)
{
    public string FormattedSize => WasAnalyzed ? SystemCleaner.FormatBytes(EligibleBytes) : "Não marcado";
}

public sealed record CleanerAnalysisReport(
    DateTime AnalyzedAtUtc,
    IReadOnlyList<CategoryAnalysisSummary> Categories,
    long TotalEligibleBytes,
    int TotalEligibleItems)
{
    public string FormattedTotalSize => SystemCleaner.FormatBytes(TotalEligibleBytes);
}

public sealed record CleanerExecutionReport(
    long FreedBytes,
    int DeletedItemsCount,
    int SkippedInUseCount,
    IReadOnlyDictionary<CleanerCategoryId, long> FreedBytesByCategory)
{
    public string FormattedFreedSize => SystemCleaner.FormatBytes(FreedBytes);
}

