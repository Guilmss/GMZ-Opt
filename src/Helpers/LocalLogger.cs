using System.IO;
using System.Text;

namespace GMZOpt.Helpers;

/// <summary>
/// Logger 100% local e anonimizado. Salva apenas em %LOCALAPPDATA%\GMZOpt\gmzopt_audit.log
/// sem registrar nomes pessoais, caminhos de usuário ou identificadores de máquina.
/// </summary>
public static class LocalLogger
{
    private static readonly object SyncRoot = new();

    public static event Action<string>? EntryLogged;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null)
    {
        string combined = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", combined);
    }

    private static void Write(string level, string rawMessage)
    {
        try
        {
            string cleanMessage = SecurityCompliance.SanitizePersonalData(rawMessage);
            string timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
            string formatted = $"[{timestamp}] [{level}] {cleanMessage}";

            string logPath = SecurityCompliance.SanitizedLogFilePath;
            SecurityCompliance.EnforceStorageBoundary(logPath);

            lock (SyncRoot)
            {
                // Mantém o arquivo enxuto (rotação simples acima de 512 KB)
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 512 * 1024)
                {
                    string[] recentLines = File.ReadAllLines(logPath, Encoding.UTF8).TakeLast(250).ToArray();
                    File.WriteAllLines(logPath, recentLines, Encoding.UTF8);
                }

                File.AppendAllText(logPath, formatted + Environment.NewLine, Encoding.UTF8);
            }

            EntryLogged?.Invoke(formatted);
        }
        catch
        {
            // Nunca interromper a aplicação por falha de I/O em log local.
        }
    }
}

