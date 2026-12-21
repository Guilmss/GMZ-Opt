using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using GMZOpt.Models;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Gerenciador de DNS, Flush DNS e Suíte de Teste de Rede em User-Mode (/src/Core/NetworkOptimizer.cs):
/// - Sem qualquer alteração ou controle de Proxy do sistema.
/// - Gerenciamento de DNS (Cloudflare, Google, Quad9 e DHCP Automático) com reversão integral via factory_backup.json.
/// - Benchmark rápido de resolução DNS real (UDP porta 53 + fallback ICMP) para comparar servidores antes de aplicar.
/// - Medidor de Ping, Jitter (±ms) e Perda de Pacotes (%) com alvo editável (30 amostras assíncronas).
/// - Teste simples e seguro de estabilidade e velocidade de conexão em User-Mode (0 telemetria / 0 dados pessoais).
/// </summary>
public sealed partial class NetworkOptimizer
{
    public const string ProviderCloudflare = "Cloudflare";
    public const string ProviderGoogle = "Google";
    public const string ProviderQuad9 = "Quad9";
    public const string ProviderIspAuto = "Automatico_ISP";

    private static readonly byte[] NeutralPingPayload32B = new byte[32];
    private readonly BackupRestoreManager _backupManager;

    public NetworkOptimizer(BackupRestoreManager backupManager)
    {
        _backupManager = backupManager;
    }

    #region 1. Gerenciamento de DNS & Flush DNS

    public bool FlushDnsCacheWithIpConfig()
    {
        bool nativeOk = NativeUserModeInterop.FlushDnsCacheUserMode();
        bool cliOk = false;

        try
        {
            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/flushdns",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            });

            if (proc is not null)
            {
                proc.WaitForExit(3500);
                cliOk = proc.ExitCode == 0;
            }
        }
        catch
        {
            // Fallback garantido via DnsFlushResolverCache()
        }

        bool ok = nativeOk || cliOk;
        LocalLogger.Info(ok ? "Cache DNS limpo com sucesso (ipconfig /flushdns)." : "Aviso ao limpar cache DNS.");
        return ok;
    }

    /// <summary>
    /// Aplica com 1 clique o provedor DNS escolhido (Cloudflare, Google, Quad9 ou DHCP Automático) e limpa o cache DNS.
    /// </summary>
    public async Task<OptimizationResult> ApplyDnsOneClickAsync(string providerId)
    {
        return await Task.Run(() =>
        {
            if (!SecurityCompliance.IsRunningAsAdministrator())
            {
                return new OptimizationResult(false, "Requer Administrador para alterar servidores DNS.");
            }

            string[]? servers = providerId switch
            {
                ProviderCloudflare => new[] { "1.1.1.1", "1.0.0.1" },
                ProviderGoogle => new[] { "8.8.8.8", "8.8.4.4" },
                ProviderQuad9 => new[] { "9.9.9.9", "149.112.112.112" },
                ProviderIspAuto => null, // null restaura DHCP Automático
                _ => new[] { "1.1.1.1", "1.0.0.1" }
            };

            try
            {
                int appliedAdapters = SetAdaptersDnsServersWmi(servers);
                FlushDnsCacheWithIpConfig();

                string label = servers is null ? "DHCP Automático (ISP)" : $"{providerId} ({string.Join(", ", servers)})";
                LocalLogger.Info($"DNS aplicado: {label} ({appliedAdapters} adaptadores).");
                return new OptimizationResult(
                    appliedAdapters > 0,
                    appliedAdapters > 0
                        ? $"DNS {label} aplicado e cache renovado!"
                        : "Não foi possível aplicar DNS nos adaptadores ativos.");
            }
            catch (Exception ex)
            {
                LocalLogger.Error("Falha ao aplicar DNS.", ex);
                return new OptimizationResult(false, "Erro ao configurar DNS via WMI.");
            }
        });
    }

    public static int SetAdaptersDnsServersWmi(string[]? servers, uint? specificInterfaceIndex = null)
    {
        int appliedAdapters = 0;
        string query = specificInterfaceIndex.HasValue
            ? $"SELECT * FROM Win32_NetworkAdapterConfiguration WHERE InterfaceIndex = {specificInterfaceIndex.Value} AND IPEnabled = TRUE"
            : "SELECT * FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE";

        using var searcher = new ManagementObjectSearcher(query);
        foreach (ManagementObject nic in searcher.Get().OfType<ManagementObject>())
        {
            using ManagementBaseObject inParams = nic.GetMethodParameters("SetDNSServerSearchOrder");
            inParams["DNSServerSearchOrder"] = servers;
            using ManagementBaseObject? outParams = nic.InvokeMethod("SetDNSServerSearchOrder", inParams, null);
            uint code = outParams?["ReturnValue"] is uint rv ? rv : 1u;
            if (code is 0 or 1)
            {
                appliedAdapters++;
            }
        }

        return appliedAdapters;
    }

    #endregion

    #region 2. Benchmark Rápido de Resolução DNS (UDP 53 + Fallback ICMP)

    public async Task<IReadOnlyList<DnsBenchmarkEntry>> BenchmarkDnsProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        string ispTargetIp = ResolveIspDnsOrGatewayIp();

        var candidates = new (string Id, string Title, string ProbeIp, string[]? StaticServers)[]
        {
            (ProviderCloudflare, "Cloudflare DNS (1.1.1.1 / 1.0.0.1)", "1.1.1.1", new[] { "1.1.1.1", "1.0.0.1" }),
            (ProviderGoogle, "Google Public DNS (8.8.8.8 / 8.8.4.4)", "8.8.8.8", new[] { "8.8.8.8", "8.8.4.4" }),
            (ProviderQuad9, "Quad9 Security (9.9.9.9 / 149.112.112.112)", "9.9.9.9", new[] { "9.9.9.9", "149.112.112.112" }),
            (ProviderIspAuto, $"DHCP Automático (ISP • {ispTargetIp})", ispTargetIp, null)
        };

        var results = new List<DnsBenchmarkEntry>(candidates.Length);

        foreach (var c in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (bool reachable, double avgMs, double jitterMs) = await MeasureDnsResolutionLatencyAsync(c.ProbeIp, sampleCount: 4, cancellationToken);
            results.Add(new DnsBenchmarkEntry(
                ProviderId: c.Id,
                DisplayName: c.Title,
                PrimaryIp: c.ProbeIp,
                StaticServers: c.StaticServers,
                IsReachable: reachable,
                AverageLatencyMs: avgMs,
                JitterMs: jitterMs,
                IsRecommendedFastest: false));
        }

        DnsBenchmarkEntry? best = results
            .Where(r => r.IsReachable)
            .OrderBy(r => r.AverageLatencyMs)
            .ThenBy(r => r.JitterMs)
            .FirstOrDefault();

        if (best is not null)
        {
            int idx = results.IndexOf(best);
            results[idx] = best with { IsRecommendedFastest = true };
        }

        LocalLogger.Info(
            best is not null
                ? $"Benchmark de resolução DNS concluído: mais rápido = {best.ProviderId} ({best.AverageLatencyMs:0.0} ms)."
                : "Benchmark DNS concluído sem resposta externa.");

        return results;
    }

    private static async Task<(bool Reachable, double AverageMs, double JitterMs)> MeasureDnsResolutionLatencyAsync(
        string dnsServerIp,
        int sampleCount,
        CancellationToken cancellationToken)
    {
        var samples = new List<double>(sampleCount);

        if (IPAddress.TryParse(dnsServerIp, out IPAddress? ipAddr))
        {
            // Aquecimento inicial descartado
            _ = await TrySingleUdpDnsQueryMsAsync(ipAddr, cancellationToken);

            for (int i = 0; i < sampleCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double? dnsMs = await TrySingleUdpDnsQueryMsAsync(ipAddr, cancellationToken);
                if (dnsMs.HasValue)
                {
                    samples.Add(dnsMs.Value);
                }
            }
        }

        // Fallback ICMP caso a rede bloqueie consultas UDP diretas na porta 53
        if (samples.Count == 0)
        {
            using var ping = new Ping();
            for (int i = 0; i < sampleCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    PingReply reply = await ping.SendPingAsync(dnsServerIp, 900, NeutralPingPayload32B);
                    if (reply.Status == IPStatus.Success)
                    {
                        samples.Add(Math.Max(0.3, reply.RoundtripTime));
                    }
                }
                catch
                {
                    // Ignora falha individual
                }
            }
        }

        if (samples.Count == 0)
        {
            return (false, 999.0, 0);
        }

        return (
            true,
            Math.Round(samples.Average(), 1),
            Math.Round(ComputeConsecutiveJitter(samples), 2));
    }

    /// <summary>
    /// Envia uma consulta DNS padrão RFC 1035 (registro A para example.com) via UDP User-Mode
    /// para medir o tempo real de resolução do servidor DNS em milissegundos.
    /// </summary>
    private static async Task<double?> TrySingleUdpDnsQueryMsAsync(IPAddress serverIp, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Connect(new IPEndPoint(serverIp, 53));

            ushort txId = (ushort)Random.Shared.Next(1, 65534);
            byte[] queryPacket =
            {
                (byte)(txId >> 8), (byte)(txId & 0xFF), // Transaction ID
                0x01, 0x00, // Standard query, Recursion Desired
                0x00, 0x01, // Questions = 1
                0x00, 0x00, // Answer RRs = 0
                0x00, 0x00, // Authority RRs = 0
                0x00, 0x00, // Additional RRs = 0
                // QNAME: 7 "example" 3 "com" 0
                0x07, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
                0x03, (byte)'c', (byte)'o', (byte)'m',
                0x00,
                0x00, 0x01, // QTYPE = A
                0x00, 0x01  // QCLASS = IN
            };

            long startTick = Stopwatch.GetTimestamp();
            await udp.SendAsync(queryPacket, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(900);

            UdpReceiveResult response = await udp.ReceiveAsync(timeoutCts.Token);
            double elapsedMs = Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;

            if (response.Buffer.Length >= 12 &&
                response.Buffer[0] == queryPacket[0] &&
                response.Buffer[1] == queryPacket[1])
            {
                return Math.Round(Math.Max(0.2, elapsedMs), 2);
            }
        }
        catch
        {
            // Prossegue para fallback ICMP se necessário
        }

        return null;
    }

    #endregion

    #region 3. Medidor de Ping, Jitter e Perda de Pacotes (30 Pings Assíncronos)

    public async Task<PingStabilityReport> Run30PingStabilityTestAsync(
        string? rawTargetHost,
        IProgress<PingSampleProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const int TotalPackets = 30;
        string target = SanitizePingHost(rawTargetHost);

        var rtts = new List<double>(TotalPackets);
        int lostCount = 0;

        using var pinger = new Ping();
        var options = new PingOptions(ttl: 64, dontFragment: true);

        for (int seq = 1; seq <= TotalPackets; seq++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            double? sampleMs = null;
            try
            {
                PingReply reply = await pinger.SendPingAsync(target, 1500, NeutralPingPayload32B, options);
                if (reply.Status == IPStatus.Success)
                {
                    sampleMs = reply.RoundtripTime;
                    rtts.Add(reply.RoundtripTime);
                }
                else
                {
                    lostCount++;
                }
            }
            catch
            {
                lostCount++;
            }

            double runningAvg = rtts.Count > 0 ? rtts.Average() : 0;
            double runningJitter = ComputeConsecutiveJitter(rtts);
            double runningLossPct = (lostCount * 100.0) / seq;

            progress?.Report(new PingSampleProgress(
                SentCount: seq,
                TotalCount: TotalPackets,
                LastRttMs: sampleMs,
                RunningAverageMs: Math.Round(runningAvg, 1),
                RunningJitterMs: Math.Round(runningJitter, 2),
                RunningLossPercent: Math.Round(runningLossPct, 1)));

            if (seq < TotalPackets)
            {
                await Task.Delay(110, cancellationToken);
            }
        }

        double finalAvg = rtts.Count > 0 ? Math.Round(rtts.Average(), 1) : 0;
        double finalMin = rtts.Count > 0 ? Math.Round(rtts.Min(), 1) : 0;
        double finalMax = rtts.Count > 0 ? Math.Round(rtts.Max(), 1) : 0;
        double finalJitter = Math.Round(ComputeConsecutiveJitter(rtts), 2);
        double finalLossPct = Math.Round((lostCount * 100.0) / TotalPackets, 1);

        LocalLogger.Info(
            $"Teste de 30 Pings concluído: Média={finalAvg:0.0} ms | Jitter=±{finalJitter:0.00} ms | Perda={finalLossPct:0.0}%.");

        return new PingStabilityReport(
            TargetHost: target,
            PacketsSent: TotalPackets,
            PacketsReceived: rtts.Count,
            AveragePingMs: finalAvg,
            MinPingMs: finalMin,
            MaxPingMs: finalMax,
            JitterMs: finalJitter,
            PacketLossPercent: finalLossPct);
    }

    #endregion

    #region 4. Teste Simples e Seguro de Estabilidade / Velocidade de Conexão (User-Mode)

    /// <summary>
    /// Mede velocidade de download (Mbps), tempo de resposta HTTPS/TLS e consistência do fluxo em memória RAM
    /// (zero gravação em disco, zero cabeçalhos de identificação pessoal/hardware).
    /// </summary>
    public async Task<ConnectionSpeedStabilityResult> RunConnectionSpeedAndStabilityTestAsync(
        IProgress<double>? progressPercent = null,
        CancellationToken cancellationToken = default)
    {
        const int TargetPayloadBytes = 8_000_000; // 8 MB em memória para medição rápida e leve
        const string TestEndpoint = "https://speed.cloudflare.com/__down?bytes=8000000";

        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false, // Conexão direta User-Mode, sem interferência de proxy
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(6)
            };

            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };

            long handshakeStart = Stopwatch.GetTimestamp();
            using HttpResponseMessage response = await client.GetAsync(
                TestEndpoint,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            response.EnsureSuccessStatusCode();
            double handshakeMs = Math.Round(Stopwatch.GetElapsedTime(handshakeStart).TotalMilliseconds, 0);

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            byte[] buffer = new byte[65536];
            long totalRead = 0;

            var windowRatesMbps = new List<double>();
            long downloadStart = Stopwatch.GetTimestamp();
            long windowStart = downloadStart;
            long windowBytes = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken);
                if (read <= 0) break;

                totalRead += read;
                windowBytes += read;

                double windowElapsedSec = Stopwatch.GetElapsedTime(windowStart).TotalSeconds;
                if (windowElapsedSec >= 0.25)
                {
                    double rateMbps = (windowBytes * 8.0) / (1_000_000.0 * windowElapsedSec);
                    windowRatesMbps.Add(rateMbps);
                    windowStart = Stopwatch.GetTimestamp();
                    windowBytes = 0;
                }

                double pct = Math.Clamp((totalRead / (double)TargetPayloadBytes) * 100.0, 0, 100);
                progressPercent?.Report(pct);

                if (totalRead >= TargetPayloadBytes)
                {
                    break;
                }
            }

            double totalSeconds = Math.Max(0.05, Stopwatch.GetElapsedTime(downloadStart).TotalSeconds);
            double avgMbps = Math.Round((totalRead * 8.0) / (1_000_000.0 * totalSeconds), 1);

            // Calcula índice de estabilidade de fluxo (0..100%) a partir da dispersão das janelas de 250ms
            double stabilityPct = 98.0;
            if (windowRatesMbps.Count >= 2 && avgMbps > 0.5)
            {
                double mean = windowRatesMbps.Average();
                double avgDeviation = windowRatesMbps.Average(r => Math.Abs(r - mean));
                double cv = avgDeviation / Math.Max(1.0, mean);
                stabilityPct = Math.Round(Math.Clamp((1.0 - (cv * 0.65)) * 100.0, 40.0, 99.9), 1);
            }

            string rating = stabilityPct >= 88.0
                ? "Estável p/ Jogos Competitivos"
                : (stabilityPct >= 72.0 ? "Moderada (Leve Oscilação)" : "Instável (Verificar Wi-Fi / Rota)");

            string summary =
                $"Download: {avgMbps:0.0} Mbps • Resposta TLS: {handshakeMs:0} ms • Estabilidade de Fluxo: {stabilityPct:0.0}% ({rating}).";

            LocalLogger.Info($"Teste de Velocidade/Estabilidade concluído: {avgMbps:0.0} Mbps | Estabilidade {stabilityPct:0.0}%.");
            progressPercent?.Report(100);

            return new ConnectionSpeedStabilityResult(
                Success: true,
                DownloadMbps: avgMbps,
                TlsHandshakeMs: handshakeMs,
                StabilityPercent: stabilityPct,
                StabilityRating: rating,
                SummaryText: summary);
        }
        catch (OperationCanceledException)
        {
            return new ConnectionSpeedStabilityResult(false, 0, 0, 0, "Cancelado", "Teste cancelado pelo usuário.");
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Teste de velocidade indisponível no momento: {ex.Message}");
            return new ConnectionSpeedStabilityResult(
                Success: false,
                DownloadMbps: 0,
                TlsHandshakeMs: 0,
                StabilityPercent: 0,
                StabilityRating: "Sem Conexão HTTPS",
                SummaryText: "Não foi possível completar o teste de velocidade (verifique sua conexão à internet ou firewall).");
        }
    }

    #endregion

    #region Helpers

    private string ResolveIspDnsOrGatewayIp()
    {
        try
        {
            FactoryBackupState? backup = _backupManager.LoadFactoryBackup();
            string? backupDns = backup?.NetworkAdapters
                .SelectMany(a => a.OriginalDnsServers)
                .FirstOrDefault(ip => !string.IsNullOrWhiteSpace(ip) && ip != "1.1.1.1" && ip != "8.8.8.8" && ip != "9.9.9.9");

            if (!string.IsNullOrWhiteSpace(backupDns))
            {
                return backupDns;
            }

            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                GatewayIPAddressInformation? gw = props.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork);

                if (gw is not null)
                {
                    return gw.Address.ToString();
                }
            }
        }
        catch
        {
            // Fallback
        }

        return "1.1.1.1";
    }

    private static double ComputeConsecutiveJitter(IReadOnlyList<double> rtts)
    {
        if (rtts.Count < 2) return 0;
        double sum = 0;
        for (int i = 1; i < rtts.Count; i++)
        {
            sum += Math.Abs(rtts[i] - rtts[i - 1]);
        }

        return sum / (rtts.Count - 1);
    }

    public static string SanitizePingHost(string? rawHost, bool allowEmpty = false)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return allowEmpty ? string.Empty : "1.1.1.1";
        }

        string clean = SafeHostRegex().Replace(rawHost.Trim(), string.Empty);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return allowEmpty ? string.Empty : "1.1.1.1";
        }

        return clean.Length > 120 ? clean[..120] : clean;
    }

    [GeneratedRegex(@"[^A-Za-z0-9\.\-:]")]
    private static partial Regex SafeHostRegex();

    #endregion
}

public sealed record DnsBenchmarkEntry(
    string ProviderId,
    string DisplayName,
    string PrimaryIp,
    string[]? StaticServers,
    bool IsReachable,
    double AverageLatencyMs,
    double JitterMs,
    bool IsRecommendedFastest)
{
    public string LatencyDisplayText => IsReachable
        ? $"{AverageLatencyMs:0.0} ms (Jitter ±{JitterMs:0.0} ms)"
        : "Sem resposta";
}

public sealed record PingSampleProgress(
    int SentCount,
    int TotalCount,
    double? LastRttMs,
    double RunningAverageMs,
    double RunningJitterMs,
    double RunningLossPercent);

public sealed record PingStabilityReport(
    string TargetHost,
    int PacketsSent,
    int PacketsReceived,
    double AveragePingMs,
    double MinPingMs,
    double MaxPingMs,
    double JitterMs,
    double PacketLossPercent);

public sealed record ConnectionSpeedStabilityResult(
    bool Success,
    double DownloadMbps,
    double TlsHandshakeMs,
    double StabilityPercent,
    string StabilityRating,
    string SummaryText);
