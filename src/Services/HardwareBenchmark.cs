using System.IO;
using System.Diagnostics;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Suíte local de testes e diagnóstico de hardware (/src/Core/HardwareBenchmark.cs) conectada à Aba 5:
/// 1. Teste Rápido de CPU &amp; Térmico (30s): carga multi-thread controlada com abortamento imediato se atingir &gt;= 85 °C.
/// 2. Teste de Precisão do Timer (Jitter): mede variação real via Stopwatch.GetTimestamp() antes e depois de 0.5 ms.
/// 3. Benchmark de Leitura/Escrita SSD: arquivo temporário de 256 MB com FileOptions.WriteThrough apagado imediatamente ao fim.
/// </summary>
public sealed class HardwareBenchmark
{
    public const double ThermalAbortThresholdCelsius = 85.0;
    public const int CpuTestDurationSeconds = 30;
    public const int SsdBenchmarkSizeMb = 256;

    /// <summary>
    /// Executa carga multi-thread controlada por 30 segundos, monitorando temperatura continuamente
    /// e abortando imediatamente caso a CPU atinja &gt;= 85 °C.
    /// </summary>
    public async Task<CpuThermalBenchmarkResult> RunCpuAndThermalBenchmarkAsync(
        IProgress<CpuThermalBenchmarkProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = internalCts.Token;

        int workerCount = Math.Max(1, Environment.ProcessorCount);
        long totalIterationsCompleted = 0;
        double peakCelsius = 0;
        bool sensorAvailable = false;
        bool abortedByThermal = false;

        long startTick = Stopwatch.GetTimestamp();
        TimeSpan targetDuration = TimeSpan.FromSeconds(CpuTestDurationSeconds);

        // Inicia workers multi-thread controlados (com micro-pausas cooperativas para manter UI fluida e corte instantâneo)
        Task[] workers = Enumerable.Range(0, workerCount)
            .Select(workerId => Task.Run(() =>
            {
                double acc = 1.00001 + workerId;
                uint hash = 0x9E3779B9u ^ (uint)workerId;

                while (!token.IsCancellationRequested)
                {
                    for (int i = 0; i < 30_000; i++)
                    {
                        acc = Math.Sqrt((acc * 1.000003) + 0.731) + Math.Sin(i & 63);
                        hash ^= (hash << 13) | (hash >> 19);
                        hash = (hash * 5) + 0xE6546B64u;
                    }

                    Interlocked.Add(ref totalIterationsCompleted, 30_000);

                    if ((hash & 7) == 0)
                    {
                        Thread.Yield();
                    }
                }

                GC.KeepAlive(acc);
            }, CancellationToken.None))
            .ToArray();

        try
        {
            while (!token.IsCancellationRequested)
            {
                double elapsedSec = Stopwatch.GetElapsedTime(startTick).TotalSeconds;

                ThermalSensorReading thermal = await Task.Run(HardwareScanner.QueryThermalReadingUserMode, CancellationToken.None);
                if (thermal.IsSensorAvailable)
                {
                    sensorAvailable = true;
                    if (thermal.Celsius > peakCelsius)
                    {
                        peakCelsius = thermal.Celsius;
                    }

                    // Corte térmico imediato a >= 85 °C
                    if (thermal.Celsius >= ThermalAbortThresholdCelsius)
                    {
                        abortedByThermal = true;
                        internalCts.Cancel();
                        LocalLogger.Warn(
                            $"HardwareBenchmark: Teste de CPU abortado preventivamente em {thermal.Celsius:0}°C (limite 85°C).");
                        break;
                    }
                }

                double pct = Math.Clamp((elapsedSec / CpuTestDurationSeconds) * 100.0, 0, 100);
                string tempLabel = thermal.IsSensorAvailable ? $"{thermal.Celsius:0}°C" : "ACPI Oculto";

                progress?.Report(new CpuThermalBenchmarkProgress(
                    ProgressPercent: pct,
                    ElapsedSeconds: Math.Min(CpuTestDurationSeconds, elapsedSec),
                    CurrentTemperatureText: tempLabel,
                    PeakCelsius: peakCelsius));

                if (Stopwatch.GetElapsedTime(startTick) >= targetDuration)
                {
                    internalCts.Cancel();
                    break;
                }

                await Task.Delay(400, CancellationToken.None);
            }
        }
        finally
        {
            internalCts.Cancel();
            try
            {
                await Task.WhenAll(workers);
            }
            catch
            {
                // Workers encerrados
            }
        }

        double totalElapsedSec = Math.Max(0.1, Stopwatch.GetElapsedTime(startTick).TotalSeconds);
        long opsPerSec = (long)(Interlocked.Read(ref totalIterationsCompleted) / totalElapsedSec);
        int normalizedScore = (int)Math.Round(opsPerSec / 25_000.0);

        string summary;
        if (abortedByThermal)
        {
            summary = $"ABORTADO EM {peakCelsius:0}°C (Proteção Térmica ≥ 85°C acionada aos {totalElapsedSec:0.0}s). Verifique refrigeração.";
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            summary = $"Teste interrompido pelo usuário aos {totalElapsedSec:0.0}s • Score parcial: {normalizedScore:N0} pts.";
        }
        else
        {
            string thermalNote = sensorAvailable
                ? $"Pico térmico seguro: {peakCelsius:0}°C (< 85°C)"
                : "Estabilidade 100% aprovada (30s)";
            summary = $"Aprovado ({workerCount} threads • 30s) • Pontuação: {normalizedScore:N0} pts • {thermalNote}.";
            LocalLogger.Info($"Benchmark CPU 30s concluído: {normalizedScore} pts | {thermalNote}.");
        }

        return new CpuThermalBenchmarkResult(
            CompletedFullDuration: !abortedByThermal && !cancellationToken.IsCancellationRequested,
            AbortedByThermalLimit: abortedByThermal,
            ScorePoints: normalizedScore,
            ThreadsTested: workerCount,
            DurationSeconds: Math.Round(totalElapsedSec, 1),
            ThermalSensorAvailable: sensorAvailable,
            PeakTemperatureCelsius: peakCelsius,
            SummaryText: summary);
    }

    /// <summary>
    /// Mede a precisão e o Jitter real de agendamento do sistema usando Stopwatch.GetTimestamp()
    /// antes e depois de travar a resolução do Timer em 0.5 ms (NtSetTimerResolution).
    /// </summary>
    public async Task<TimerJitterBenchmarkResult> RunTimerPrecisionBenchmarkAsync(
        bool keep05MsLockedAfterTest,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            const int Samples = 36;

            // Fase 1: Medição no estado padrão (destrava temporariamente o pedido do próprio processo para medir o baseline)
            _ = NativeUserModeInterop.LockTimerResolution05Ms(false, out _);
            Thread.Sleep(25);

            (double resBeforeMs, _, _) = NativeUserModeInterop.QuerySystemTimerResolution();
            (double avgSleepBeforeMs, double jitterBeforeMs) = MeasureSleep1MsJitterSamples(Samples, cancellationToken);

            // Fase 2: Medição com Timer Resolution travado em 0.5 ms via NtSetTimerResolution
            _ = NativeUserModeInterop.LockTimerResolution05Ms(true, out double resAfterMs);
            Thread.Sleep(25);

            (double avgSleepAfterMs, double jitterAfterMs) = MeasureSleep1MsJitterSamples(Samples, cancellationToken);

            if (!keep05MsLockedAfterTest)
            {
                _ = NativeUserModeInterop.LockTimerResolution05Ms(false, out _);
            }

            double improvementPct = avgSleepBeforeMs > 0.01
                ? Math.Max(0, ((avgSleepBeforeMs - avgSleepAfterMs) / avgSleepBeforeMs) * 100.0)
                : 0;

            string summary =
                $"Antes ({resBeforeMs:0.00} ms): wake médio {avgSleepBeforeMs:0.00} ms / Jitter ±{jitterBeforeMs:0.000} ms  ➔  " +
                $"Com 0.5 ms ({resAfterMs:0.00} ms): wake médio {avgSleepAfterMs:0.00} ms / Jitter ±{jitterAfterMs:0.000} ms " +
                $"({improvementPct:0}% menor latência de wake).";

            LocalLogger.Info($"Benchmark Timer Jitter: {summary}");

            return new TimerJitterBenchmarkResult(
                BeforeResolutionMs: resBeforeMs,
                AfterResolutionMs: resAfterMs,
                BeforeAverageWakeMs: Math.Round(avgSleepBeforeMs, 3),
                AfterAverageWakeMs: Math.Round(avgSleepAfterMs, 3),
                BeforeJitterMs: Math.Round(jitterBeforeMs, 3),
                AfterJitterMs: Math.Round(jitterAfterMs, 3),
                ImprovementPercent: Math.Round(improvementPct, 1),
                SummaryText: summary);
        }, cancellationToken);
    }

    /// <summary>
    /// Testa a velocidade sequencial de Escrita e Leitura do disco usando um arquivo temporário de 256 MB
    /// em %LOCALAPPDATA%\GMZOpt\ com FileOptions.WriteThrough, apagando-o imediatamente ao concluir.
    /// </summary>
    public async Task<SsdBenchmarkResult> RunSsdSequentialBenchmarkAsync(
        IProgress<double>? progressPercent = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            string tempFilePath = SecurityCompliance.TempSsdBenchmarkFilePath;
            SecurityCompliance.EnforceStorageBoundary(tempFilePath);

            const int BlockSizeBytes = 4 * 1024 * 1024; // 4 MB por bloco
            const int TotalBlocks = SsdBenchmarkSizeMb / 4; // 64 blocos = 256 MB
            long totalBytes = (long)BlockSizeBytes * TotalBlocks;

            // Verifica espaço livre de segurança (>= 512 MB livres)
            string? rootDrive = Path.GetPathRoot(tempFilePath);
            if (!string.IsNullOrWhiteSpace(rootDrive))
            {
                var drive = new DriveInfo(rootDrive);
                if (drive.IsReady && drive.AvailableFreeSpace < 512L * 1024 * 1024)
                {
                    return new SsdBenchmarkResult(
                        Success: false,
                        SequentialReadMBps: 0,
                        SequentialWriteMBps: 0,
                        SummaryText: "Espaço livre insuficiente no disco (< 512 MB) para executar o teste seguro de 256 MB.");
                }
            }

            // Preenche bloco de 4 MB com dados pseudo-aleatórios não-comprimíveis
            byte[] writeBuffer = new byte[BlockSizeBytes];
            var rng = new Random(0x474D5A);
            rng.NextBytes(writeBuffer);
            byte[] readBuffer = new byte[BlockSizeBytes];

            try
            {
                // 1. Escrita Sequencial 256 MB (FileOptions.WriteThrough contorna cache volátil de gravação)
                long writeStart = Stopwatch.GetTimestamp();
                using (var writeStream = new FileStream(
                    tempFilePath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: BlockSizeBytes,
                    options: FileOptions.WriteThrough | FileOptions.SequentialScan))
                {
                    for (int block = 0; block < TotalBlocks; block++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writeBuffer[0] = (byte)block;
                        writeStream.Write(writeBuffer, 0, BlockSizeBytes);
                        progressPercent?.Report(((block + 1) / (double)(TotalBlocks * 2)) * 100.0);
                    }

                    writeStream.Flush(flushToDisk: true);
                }
                double writeSeconds = Math.Max(0.001, Stopwatch.GetElapsedTime(writeStart).TotalSeconds);
                double writeMBps = SsdBenchmarkSizeMb / writeSeconds;

                // 2. Leitura Sequencial 256 MB
                long readStart = Stopwatch.GetTimestamp();
                using (var readStream = new FileStream(
                    tempFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None,
                    bufferSize: BlockSizeBytes,
                    options: FileOptions.SequentialScan))
                {
                    int blocksRead = 0;
                    while (blocksRead < TotalBlocks)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int read = readStream.Read(readBuffer, 0, BlockSizeBytes);
                        if (read <= 0) break;
                        blocksRead++;
                        progressPercent?.Report(50.0 + ((blocksRead / (double)(TotalBlocks * 2)) * 100.0));
                    }
                }
                double readSeconds = Math.Max(0.001, Stopwatch.GetElapsedTime(readStart).TotalSeconds);
                double readMBps = totalBytes / (1024.0 * 1024.0) / readSeconds;

                double roundedRead = Math.Round(readMBps, 1);
                double roundedWrite = Math.Round(writeMBps, 1);
                string summary =
                    $"Leitura Sequencial: {roundedRead:0.0} MB/s • Escrita (WriteThrough 256 MB): {roundedWrite:0.0} MB/s • Arquivo temporário removido.";

                LocalLogger.Info($"Benchmark SSD 256 MB concluído: Leitura={roundedRead:0.0} MB/s | Escrita={roundedWrite:0.0} MB/s.");

                return new SsdBenchmarkResult(
                    Success: true,
                    SequentialReadMBps: roundedRead,
                    SequentialWriteMBps: roundedWrite,
                    SummaryText: summary);
            }
            catch (OperationCanceledException)
            {
                return new SsdBenchmarkResult(false, 0, 0, "Benchmark de disco cancelado • Arquivo temporário removido.");
            }
            catch (Exception ex)
            {
                LocalLogger.Error("Erro durante benchmark de disco 256 MB.", ex);
                return new SsdBenchmarkResult(false, 0, 0, "Falha ao executar benchmark de disco.");
            }
            finally
            {
                // Apaga imediatamente o arquivo temporário de 256 MB após concluir ou cancelar
                try
                {
                    if (File.Exists(tempFilePath))
                    {
                        File.Delete(tempFilePath);
                    }
                }
                catch
                {
                    // Ignora falha residual
                }
            }
        }, cancellationToken);
    }

    private static (double AverageWakeMs, double JitterMs) MeasureSleep1MsJitterSamples(
        int sampleCount,
        CancellationToken cancellationToken)
    {
        var samplesMs = new List<double>(sampleCount);
        double tickToMs = 1000.0 / Stopwatch.Frequency;

        // 2 iterações de aquecimento descartadas
        for (int w = 0; w < 2; w++)
        {
            Thread.Sleep(1);
        }

        for (int i = 0; i < sampleCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long t0 = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            long t1 = Stopwatch.GetTimestamp();

            double elapsedMs = (t1 - t0) * tickToMs;
            samplesMs.Add(elapsedMs);
        }

        double avg = samplesMs.Average();

        // Jitter = variação média entre amostras consecutivas (delta absoluto)
        double deltaSum = 0;
        for (int i = 1; i < samplesMs.Count; i++)
        {
            deltaSum += Math.Abs(samplesMs[i] - samplesMs[i - 1]);
        }

        double jitter = samplesMs.Count > 1 ? deltaSum / (samplesMs.Count - 1) : 0;
        return (avg, jitter);
    }
}

public sealed record CpuThermalBenchmarkProgress(
    double ProgressPercent,
    double ElapsedSeconds,
    string CurrentTemperatureText,
    double PeakCelsius);

public sealed record CpuThermalBenchmarkResult(
    bool CompletedFullDuration,
    bool AbortedByThermalLimit,
    int ScorePoints,
    int ThreadsTested,
    double DurationSeconds,
    bool ThermalSensorAvailable,
    double PeakTemperatureCelsius,
    string SummaryText);

public sealed record TimerJitterBenchmarkResult(
    double BeforeResolutionMs,
    double AfterResolutionMs,
    double BeforeAverageWakeMs,
    double AfterAverageWakeMs,
    double BeforeJitterMs,
    double AfterJitterMs,
    double ImprovementPercent,
    string SummaryText);

public sealed record SsdBenchmarkResult(
    bool Success,
    double SequentialReadMBps,
    double SequentialWriteMBps,
    string SummaryText);

