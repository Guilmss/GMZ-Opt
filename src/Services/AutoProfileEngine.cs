using System.IO;
using GMZOpt.Helpers;

namespace GMZOpt.Services;

public enum AutoProfileTier
{
    MemorySaver,
    Balanced,
    FullPerformance
}

/// <summary>
/// Motor de Auto-Calibração do GMZOpt baseado na telemetria local do HardwareScanner:
/// - RAM &lt; 16 GB  => Memory Saver (MemorySaver = ON)
/// - RAM &gt;= 16 GB => Balanced
/// - RAM &gt;= 32 GB => Full Performance
/// - Apenas GPU Integrada => Desabilita GpuTurbo automaticamente
/// - Gera alertas visuais para RAM em clock JEDEC baixo (&lt;= 2400 MHz) e monitor travado em 60 Hz.
/// </summary>
public sealed class AutoProfileEngine
{
    public const uint LowJedecRamThresholdMhz = 2400;
    public const uint Locked60HzThreshold = 60;

    public AutoCalibrationResult Calibrate(HardwareScanReport scan)
    {
        ArgumentNullException.ThrowIfNull(scan);

        double ramGb = Math.Round(scan.Ram.TotalCapacityGb, 1);

        AutoProfileTier tier;
        string tierDisplayName;
        string tierDescription;
        bool memorySaverActive;

        if (ramGb < 16.0)
        {
            tier = AutoProfileTier.MemorySaver;
            tierDisplayName = "Memory Saver";
            memorySaverActive = true;
            tierDescription =
                $"RAM instalada ({ramGb:0.#} GB < 16 GB): modo Memory Saver ativado para conter consumo de serviços e preservar memória livre para jogos.";
        }
        else if (ramGb >= 32.0)
        {
            tier = AutoProfileTier.FullPerformance;
            tierDisplayName = "Full Performance";
            memorySaverActive = false;
            tierDescription =
                $"RAM abundante ({ramGb:0.#} GB ≥ 32 GB): perfil Full Performance liberado com prioridade máxima de agendamento, rede e cache em memória.";
        }
        else
        {
            tier = AutoProfileTier.Balanced;
            tierDisplayName = "Balanced";
            memorySaverActive = false;
            tierDescription =
                $"RAM intermediária ({ramGb:0.#} GB ≥ 16 GB): perfil Balanced calibrado para baixa latência sem comprometer multitarefa.";
        }

        // Regra obrigatória: se detectar apenas GPU integrada, desabilitar GpuTurbo automaticamente
        bool gpuTurboAllowed = !scan.Gpu.IsIntegratedOnly;
        bool gpuTurboActive = gpuTurboAllowed;
        string gpuTurboSummary = gpuTurboAllowed
            ? $"Ativado ({scan.Gpu.VendorName} • {scan.Gpu.DedicatedVramGb:0.0} GB VRAM)"
            : "Desabilitado Automaticamente (Apenas GPU Integrada)";

        var alerts = new List<HardwareVisualAlert>();

        // Alerta 1: RAM em clock JEDEC baixo (<= 2400 MHz)
        if (scan.Ram.ConfiguredClockMhz > 0 && scan.Ram.ConfiguredClockMhz <= LowJedecRamThresholdMhz)
        {
            alerts.Add(new HardwareVisualAlert(
                Code: "LOW_JEDEC_RAM",
                Title: $"Clock de RAM JEDEC Baixo Detectado ({scan.Ram.ConfiguredClockMhz} MHz)",
                Description:
                    $"Seus {scan.Ram.StickCount} pente(s) de memória estão operando em {scan.Ram.ConfiguredClockMhz} MHz (≤ 2400 MHz). " +
                    "Caso sua memória e placa-mãe suportem XMP, EXPO ou DOCP, ative o perfil na BIOS para reduzir gargalos de 1% Low FPS."));
        }

        // Alerta 2: Monitor travado em 60 Hz
        if (scan.Display.RefreshRateHz > 0 && scan.Display.RefreshRateHz <= Locked60HzThreshold)
        {
            alerts.Add(new HardwareVisualAlert(
                Code: "DISPLAY_LOCKED_60HZ",
                Title: $"Monitor Operando em {scan.Display.RefreshRateHz} Hz ({scan.Display.Width}x{scan.Display.Height})",
                Description:
                    $"A saída de vídeo atual está configurada em {scan.Display.FormattedSummary}. " +
                    "Se o seu monitor suportar 75 Hz, 120 Hz, 144 Hz ou superior, altere a taxa de atualização em Configurações do Windows > Sistema > Tela > Exibição Avançada."));
        }

        LocalLogger.Info(
            $"AutoProfileEngine: Perfil '{tierDisplayName}' calibrado | MemorySaver={memorySaverActive} | GpuTurbo={gpuTurboActive} | Alertas={alerts.Count}.");

        return new AutoCalibrationResult(
            Tier: tier,
            TierDisplayName: tierDisplayName,
            TierDescription: tierDescription,
            MemorySaverEnabled: memorySaverActive,
            GpuTurboEnabled: gpuTurboActive,
            IsGpuTurboAllowed: gpuTurboAllowed,
            GpuTurboSummaryText: gpuTurboSummary,
            Alerts: alerts);
    }
}

public sealed record AutoCalibrationResult(
    AutoProfileTier Tier,
    string TierDisplayName,
    string TierDescription,
    bool MemorySaverEnabled,
    bool GpuTurboEnabled,
    bool IsGpuTurboAllowed,
    string GpuTurboSummaryText,
    IReadOnlyList<HardwareVisualAlert> Alerts);

public sealed record HardwareVisualAlert(
    string Code,
    string Title,
    string Description);

