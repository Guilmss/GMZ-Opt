using System.IO;
using System.Diagnostics;
using System.Management;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Leitor assíncrono de especificações completas de hardware 100% em User-Mode e local (Zero Telemetria LGPD):
/// - CPU via WMI (Win32_Processor)
/// - GPU via DXGI (IDXGIFactory1: VendorId 0x10DE NVIDIA, 0x1002 AMD, 0x8086 Intel e VRAM dedicada)
/// - RAM via WMI (Win32_PhysicalMemory: capacidade total, pentes e ConfiguredClockSpeed)
/// - Monitor via Win32 EnumDisplaySettingsW (resolução e taxa de atualização Hz)
/// - Disco via WMI Storage (MSFT_PhysicalDisk: NVMe, SSD ou HDD)
/// - Temperatura via contadores térmicos ACPI User-Mode (sem drivers .sys / WinRing0)
/// </summary>
public sealed class HardwareScanner
{
    public const uint VendorNvidia = 0x10DE;
    public const uint VendorAmd = 0x1002;
    public const uint VendorIntel = 0x8086;

    private static readonly object PerfCounterLock = new();
    private static PerformanceCounter? s_cpuPerformanceCounter;
    private static List<PerformanceCounter>? s_pdhThermalCounters;
    private static bool s_cpuPerfCounterProbed;
    private static bool s_pdhThermalProbed;
    private static bool s_wmiThermalUnsupported;
    private static double s_lastValidCpuBoostPct = 100.0;
    private static ThermalSensorReading? s_lastValidThermalReading;

    private HardwareScanReport? _cachedStaticReport;

    /// <summary>
    /// Executa a varredura de hardware. Consultas WMI (CPU, RAM e Disco) são executadas apenas uma vez
    /// na inicialização (cacheadas em memória), exceto quando o usuário solicita reescaneamento manual.
    /// </summary>
    public async Task<HardwareScanReport> ScanAsync(bool forceRefresh = false)
    {
        return await Task.Run(() =>
        {
            if (_cachedStaticReport is not null && !forceRefresh)
            {
                // Sem WMI contínuo: atualiza apenas resolução/Hz via Win32 EnumDisplaySettingsW
                DisplayHardwareInfo liveDisplay = ScanDisplay();
                return _cachedStaticReport with
                {
                    Display = liveDisplay
                };
            }

            CpuHardwareInfo cpu = ScanCpu();
            GpuHardwareInfo gpu = ScanGpuViaDxgi();
            RamHardwareInfo ram = ScanRam();
            DisplayHardwareInfo display = ScanDisplay();
            StorageHardwareInfo storage = ScanPrimaryStorage();
            ThermalSensorReading thermal = QueryThermalReadingUserMode();

            _cachedStaticReport = new HardwareScanReport(
                Cpu: cpu,
                Gpu: gpu,
                Ram: ram,
                Display: display,
                Storage: storage,
                Thermal: thermal);

            LocalLogger.Info(
                $"Hardware escaneado localmente: CPU {cpu.Vendor} ({cpu.PhysicalCores}C/{cpu.LogicalThreads}T), " +
                $"GPU {gpu.VendorName} ({gpu.DedicatedVramGb:0.0} GB VRAM, IntegradaApenas={gpu.IsIntegratedOnly}), " +
                $"RAM {ram.TotalCapacityGb:0.#} GB ({ram.StickCount}x @ {ram.ConfiguredClockMhz} MHz), " +
                $"Tela {display.Width}x{display.Height}@{display.RefreshRateHz}Hz, Disco {storage.DiskType}.");

            return _cachedStaticReport;
        });
    }

    /// <summary>
    /// Lê temperatura de zona térmica priorizando contadores PDH nativos ("Thermal Zone Information") sem WMI contínuo,
    /// preservando o último valor válido caso o sensor retorne 0 ou NaN temporariamente.
    /// </summary>
    public static ThermalSensorReading QueryThermalReadingUserMode()
    {
        lock (PerfCounterLock)
        {
            try
            {
                if (!s_pdhThermalProbed)
                {
                    s_pdhThermalProbed = true;
                    s_pdhThermalCounters = TryCreateThermalZoneCounters();
                }

                if (s_pdhThermalCounters is { Count: > 0 })
                {
                    double? bestCelsius = null;
                    foreach (PerformanceCounter counter in s_pdhThermalCounters)
                    {
                        float raw = counter.NextValue();
                        if (float.IsNaN(raw) || float.IsInfinity(raw) || raw <= 0f)
                        {
                            continue;
                        }

                        double celsius = raw > 200f ? (raw > 2000f ? (raw / 10.0) - 273.15 : raw - 273.15) : raw;
                        if (celsius is >= 10.0 and <= 125.0 && (!bestCelsius.HasValue || celsius > bestCelsius.Value))
                        {
                            bestCelsius = celsius;
                        }
                    }

                    if (bestCelsius.HasValue)
                    {
                        double rounded = Math.Round(bestCelsius.Value, 0);
                        var reading = new ThermalSensorReading(true, rounded, $"{rounded:0}°C", "PDH Zona Térmica");
                        s_lastValidThermalReading = reading;
                        return reading;
                    }
                }
            }
            catch
            {
                DisposeThermalCountersNoLock();
            }
        }

        // Probe único de MSAcpi_ThermalZoneTemperature apenas se PDH não expôs zona térmica; se ausente, não repete WMI
        if (!s_wmiThermalUnsupported)
        {
            try
            {
                using var acpiSearcher = new ManagementObjectSearcher(
                    @"\\localhost\root\WMI",
                    "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");

                double? bestCelsius = null;
                foreach (ManagementObject obj in acpiSearcher.Get().OfType<ManagementObject>())
                {
                    if (obj["CurrentTemperature"] is not null)
                    {
                        double tenthsKelvin = Convert.ToDouble(obj["CurrentTemperature"]);
                        double celsius = (tenthsKelvin / 10.0) - 273.15;
                        if (!double.IsNaN(celsius) && celsius is >= 10.0 and <= 125.0)
                        {
                            if (bestCelsius is null || celsius > bestCelsius)
                            {
                                bestCelsius = celsius;
                            }
                        }
                    }
                }

                if (bestCelsius.HasValue)
                {
                    double rounded = Math.Round(bestCelsius.Value, 0);
                    var reading = new ThermalSensorReading(true, rounded, $"{rounded:0}°C", "Sensor ACPI");
                    s_lastValidThermalReading = reading;
                    return reading;
                }

                s_wmiThermalUnsupported = true;
            }
            catch
            {
                s_wmiThermalUnsupported = true;
            }
        }

        if (s_lastValidThermalReading is { IsSensorAvailable: true })
        {
            return s_lastValidThermalReading;
        }

        return new ThermalSensorReading(
            IsSensorAvailable: false,
            Celsius: 0,
            DisplayText: "Boost CPU",
            SourceDescription: "ACPI Oculto");
    }

    /// <summary>
    /// Lê dinamicamente o "% Desempenho / Boost CPU" via PerformanceCounter / PDH nativo do Windows
    /// ("Processor Information\% Processor Performance\_Total"), sem usar WMI contínuo.
    /// </summary>
    public static double QueryCpuPerformanceBoostPercent()
    {
        lock (PerfCounterLock)
        {
            try
            {
                if (!s_cpuPerfCounterProbed)
                {
                    s_cpuPerfCounterProbed = true;
                    s_cpuPerformanceCounter = TryCreateCpuBoostPerformanceCounter();
                    if (s_cpuPerformanceCounter is not null)
                    {
                        _ = s_cpuPerformanceCounter.NextValue();
                    }
                }

                if (s_cpuPerformanceCounter is not null)
                {
                    float val = s_cpuPerformanceCounter.NextValue();
                    if (!float.IsNaN(val) && !float.IsInfinity(val) && val > 0.5f)
                    {
                        s_lastValidCpuBoostPct = Math.Round(Math.Clamp(val, 1.0, 250.0), 0);
                        return s_lastValidCpuBoostPct;
                    }
                }
            }
            catch
            {
                s_cpuPerformanceCounter?.Dispose();
                s_cpuPerformanceCounter = null;
            }

            return s_lastValidCpuBoostPct;
        }
    }

    public static void ReleaseStaticCounters()
    {
        lock (PerfCounterLock)
        {
            try
            {
                s_cpuPerformanceCounter?.Dispose();
            }
            catch
            {
                // Ignora cleanup
            }
            finally
            {
                s_cpuPerformanceCounter = null;
                s_cpuPerfCounterProbed = false;
            }

            DisposeThermalCountersNoLock();
        }
    }

    private static void DisposeThermalCountersNoLock()
    {
        if (s_pdhThermalCounters is null) return;
        foreach (PerformanceCounter c in s_pdhThermalCounters)
        {
            try { c.Dispose(); } catch { /* Ignora */ }
        }
        s_pdhThermalCounters.Clear();
        s_pdhThermalCounters = null;
    }

    private static List<PerformanceCounter>? TryCreateThermalZoneCounters()
    {
        string[] categories = { "Thermal Zone Information", "Informações da Zona Térmica" };
        string[] counterNames = { "High Precision Temperature", "Temperature", "Temperatura de Alta Precisão", "Temperatura" };

        foreach (string catName in categories)
        {
            try
            {
                if (!PerformanceCounterCategory.Exists(catName)) continue;

                var cat = new PerformanceCounterCategory(catName);
                string[] instances = cat.GetInstanceNames();
                if (instances.Length == 0) continue;

                var list = new List<PerformanceCounter>();
                foreach (string inst in instances.Take(6))
                {
                    foreach (string cName in counterNames)
                    {
                        try
                        {
                            if (cat.CounterExists(cName))
                            {
                                var pc = new PerformanceCounter(catName, cName, inst, readOnly: true);
                                _ = pc.NextValue();
                                list.Add(pc);
                                break;
                            }
                        }
                        catch
                        {
                            // Tenta próximo contador
                        }
                    }
                }

                if (list.Count > 0)
                {
                    return list;
                }
            }
            catch
            {
                // Categoria indisponível
            }
        }

        return null;
    }

    private static PerformanceCounter? TryCreateCpuBoostPerformanceCounter()
    {
        (string Category, string Counter, string Instance)[] candidates =
        {
            ("Processor Information", "% Processor Performance", "_Total"),
            ("Informações do Processador", "% de Desempenho do Processador", "_Total"),
            ("Informações do processador", "% de desempenho do processador", "_Total"),
            ("Processor", "% Processor Time", "_Total"),
            ("Processador", "% Tempo de Processador", "_Total")
        };

        foreach ((string category, string counter, string instance) in candidates)
        {
            try
            {
                if (PerformanceCounterCategory.Exists(category))
                {
                    return new PerformanceCounter(category, counter, instance, readOnly: true);
                }
            }
            catch
            {
                // Tenta próximo candidato
            }
        }

        return null;
    }

    private static CpuHardwareInfo ScanCpu()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Manufacturer, Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");

            string rawManufacturer = string.Empty;
            string modelName = "Processador x64";
            int totalCores = 0;
            int totalThreads = 0;

            foreach (ManagementObject cpu in searcher.Get().OfType<ManagementObject>())
            {
                if (string.IsNullOrWhiteSpace(rawManufacturer))
                {
                    rawManufacturer = (cpu["Manufacturer"] as string)?.Trim() ?? string.Empty;
                }

                string? name = (cpu["Name"] as string)?.Trim();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    modelName = name;
                }

                totalCores += Convert.ToInt32(cpu["NumberOfCores"] ?? 0);
                totalThreads += Convert.ToInt32(cpu["NumberOfLogicalProcessors"] ?? 0);
            }

            if (totalCores <= 0) totalCores = Environment.ProcessorCount;
            if (totalThreads <= 0) totalThreads = Environment.ProcessorCount;

            string vendor = NormalizeCpuVendor(rawManufacturer, modelName);
            return new CpuHardwareInfo(vendor, modelName, totalCores, totalThreads);
        }
        catch
        {
            return new CpuHardwareInfo("Desconhecido", "Processador Compatível x64", Environment.ProcessorCount, Environment.ProcessorCount);
        }
    }

    private static string NormalizeCpuVendor(string rawManufacturer, string modelName)
    {
        if (rawManufacturer.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
        {
            return "AMD";
        }

        if (rawManufacturer.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("Core", StringComparison.OrdinalIgnoreCase))
        {
            return "Intel";
        }

        return string.IsNullOrWhiteSpace(rawManufacturer) ? "x64" : rawManufacturer;
    }

    private static GpuHardwareInfo ScanGpuViaDxgi()
    {
        IReadOnlyList<NativeUserModeInterop.DxgiAdapterDetail> allAdapters =
            NativeUserModeInterop.EnumerateAllDxgiAdapters();

        var hardwareAdapters = allAdapters
            .Where(a => !a.IsSoftwareAdapter)
            .ToList();

        if (hardwareAdapters.Count == 0)
        {
            return new GpuHardwareInfo(
                Name: "Adaptador Gráfico Padrão",
                VendorId: 0,
                VendorName: "Genérico",
                DedicatedVramGb: 0,
                SharedVramGb: 0,
                IsIntegratedOnly: true);
        }

        // Classifica cada adaptador físico como Dedicado vs Integrado
        var classified = hardwareAdapters
            .Select(a => (Adapter: a, IsDiscrete: IsDiscreteGpuAdapter(a)))
            .ToList();

        bool hasAnyDiscrete = classified.Any(c => c.IsDiscrete);

        // Prioriza a GPU dedicada com maior VRAM; se não houver dedicada, pega a integrada principal
        NativeUserModeInterop.DxgiAdapterDetail primary = classified
            .OrderByDescending(c => c.IsDiscrete)
            .ThenByDescending(c => c.Adapter.DedicatedVramBytes)
            .First()
            .Adapter;

        double dedicatedGb = Math.Round(primary.DedicatedVramBytes / (1024.0 * 1024.0 * 1024.0), 1);
        double sharedGb = Math.Round(primary.SharedVramBytes / (1024.0 * 1024.0 * 1024.0), 1);

        return new GpuHardwareInfo(
            Name: primary.Name,
            VendorId: primary.VendorId,
            VendorName: ResolveGpuVendorName(primary.VendorId),
            DedicatedVramGb: dedicatedGb,
            SharedVramGb: sharedGb,
            IsIntegratedOnly: !hasAnyDiscrete);
    }

    private static bool IsDiscreteGpuAdapter(NativeUserModeInterop.DxgiAdapterDetail adapter)
    {
        double dedicatedMb = adapter.DedicatedVramBytes / (1024.0 * 1024.0);
        string name = adapter.Name;

        // 0x10DE = NVIDIA (GeForce / RTX / GTX / Quadro)
        if (adapter.VendorId == VendorNvidia)
        {
            return dedicatedMb >= 512;
        }

        // 0x8086 = Intel (UHD / Iris Xe são integradas; linha Intel Arc dedicada possui >= 3 GB VRAM)
        if (adapter.VendorId == VendorIntel)
        {
            bool isIntelArcDiscrete = name.Contains("Arc", StringComparison.OrdinalIgnoreCase) && dedicatedMb >= 3072;
            return isIntelArcDiscrete;
        }

        // 0x1002 = AMD (Radeon RX / PRO dedicadas vs Radeon Graphics / Vega / 780M integradas em APU)
        if (adapter.VendorId == VendorAmd)
        {
            bool hasDiscreteSeriesTag =
                name.Contains(" RX ", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Radeon PRO", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("XT", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Radeon VII", StringComparison.OrdinalIgnoreCase);

            if (hasDiscreteSeriesTag && dedicatedMb >= 1900)
            {
                return true;
            }

            // APUs geralmente reservam entre 512 MB e 2048 MB de UMA Frame Buffer
            return dedicatedMb >= 3072;
        }

        return dedicatedMb >= 2048;
    }

    public static string ResolveGpuVendorName(uint vendorId) => vendorId switch
    {
        VendorNvidia => "NVIDIA",
        VendorAmd => "AMD",
        VendorIntel => "Intel",
        _ => $"0x{vendorId:X4}"
    };

    private static RamHardwareInfo ScanRam()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Capacity, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");

            ulong totalBytes = 0;
            int stickCount = 0;
            var clocks = new List<uint>();

            foreach (ManagementObject stick in searcher.Get().OfType<ManagementObject>())
            {
                stickCount++;
                if (stick["Capacity"] is not null)
                {
                    totalBytes += Convert.ToUInt64(stick["Capacity"]);
                }

                uint configuredClock = stick["ConfiguredClockSpeed"] is not null
                    ? Convert.ToUInt32(stick["ConfiguredClockSpeed"])
                    : 0;

                if (configuredClock == 0 && stick["Speed"] is not null)
                {
                    configuredClock = Convert.ToUInt32(stick["Speed"]);
                }

                if (configuredClock > 0)
                {
                    clocks.Add(configuredClock);
                }
            }

            if (totalBytes > 0)
            {
                double totalGb = Math.Round(totalBytes / (1024.0 * 1024.0 * 1024.0), 1);
                uint effectiveClock = clocks.Count > 0 ? clocks.Min() : 0;
                return new RamHardwareInfo(totalGb, stickCount, effectiveClock);
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Leitura Win32_PhysicalMemory usou fallback: {ex.Message}");
        }

        // Fallback via GlobalMemoryStatusEx caso SMBIOS esteja oculto (ex: máquinas virtuais)
        (_, _, double fallbackTotalGb) = NativeUserModeInterop.QueryMemoryUsage();
        return new RamHardwareInfo(Math.Ceiling(fallbackTotalGb), 1, 0);
    }

    private static DisplayHardwareInfo ScanDisplay()
    {
        NativeUserModeInterop.DisplayModeInfo mode = NativeUserModeInterop.QueryPrimaryDisplayMode();
        return new DisplayHardwareInfo(mode.Width, mode.Height, mode.RefreshRateHz);
    }

    private static StorageHardwareInfo ScanPrimaryStorage()
    {
        // Consulta oficial MSFT_PhysicalDisk (root\Microsoft\Windows\Storage)
        try
        {
            var scope = new ManagementScope(@"\\localhost\root\Microsoft\Windows\Storage");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT DeviceId, FriendlyName, MediaType, BusType, Size FROM MSFT_PhysicalDisk"));

            var candidates = new List<(bool IsDiskZero, int Priority, string DiskType, string FriendlyName, double SizeGb)>();

            foreach (ManagementObject disk in searcher.Get().OfType<ManagementObject>())
            {
                string deviceId = (disk["DeviceId"] as string)?.Trim() ?? string.Empty;
                string friendlyName = (disk["FriendlyName"] as string)?.Trim() ?? "Disco Principal";
                ushort mediaType = disk["MediaType"] is not null ? Convert.ToUInt16(disk["MediaType"]) : (ushort)0;
                ushort busType = disk["BusType"] is not null ? Convert.ToUInt16(disk["BusType"]) : (ushort)0;
                ulong sizeBytes = disk["Size"] is not null ? Convert.ToUInt64(disk["Size"]) : 0UL;

                // BusType 17 = NVMe | MediaType 4 = SSD, 3 = HDD
                string diskType;
                int priority;
                if (busType == 17 || friendlyName.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
                {
                    diskType = "NVMe";
                    priority = 3;
                }
                else if (mediaType == 4 || friendlyName.Contains("SSD", StringComparison.OrdinalIgnoreCase))
                {
                    diskType = "SSD";
                    priority = 2;
                }
                else if (mediaType == 3)
                {
                    diskType = "HDD";
                    priority = 1;
                }
                else
                {
                    diskType = "SSD";
                    priority = 2;
                }

                double sizeGb = Math.Round(sizeBytes / (1024.0 * 1024.0 * 1024.0), 0);
                candidates.Add((deviceId == "0", priority, diskType, friendlyName, sizeGb));
            }

            if (candidates.Count > 0)
            {
                var primary = candidates
                    .OrderByDescending(c => c.Priority)
                    .ThenByDescending(c => c.IsDiskZero)
                    .First();

                return new StorageHardwareInfo(primary.DiskType, primary.FriendlyName, primary.SizeGb);
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Consulta MSFT_PhysicalDisk usou fallback Win32_DiskDrive: {ex.Message}");
        }

        // Fallback via Win32_DiskDrive
        try
        {
            using var fallbackSearcher = new ManagementObjectSearcher("SELECT Model, Size FROM Win32_DiskDrive");
            foreach (ManagementObject drive in fallbackSearcher.Get().OfType<ManagementObject>())
            {
                string model = (drive["Model"] as string)?.Trim() ?? "Unidade Local";
                ulong size = drive["Size"] is not null ? Convert.ToUInt64(drive["Size"]) : 0UL;
                double sizeGb = Math.Round(size / (1024.0 * 1024.0 * 1024.0), 0);

                string type = model.Contains("NVMe", StringComparison.OrdinalIgnoreCase)
                    ? "NVMe"
                    : (model.Contains("SSD", StringComparison.OrdinalIgnoreCase) ? "SSD" : "HDD");

                return new StorageHardwareInfo(type, model, sizeGb);
            }
        }
        catch
        {
            // Ignora falha silenciosamente
        }

        return new StorageHardwareInfo("SSD", "Unidade do Sistema", 0);
    }
}

public sealed record HardwareScanReport(
    CpuHardwareInfo Cpu,
    GpuHardwareInfo Gpu,
    RamHardwareInfo Ram,
    DisplayHardwareInfo Display,
    StorageHardwareInfo Storage,
    ThermalSensorReading Thermal);

public sealed record CpuHardwareInfo(
    string Vendor,
    string ModelName,
    int PhysicalCores,
    int LogicalThreads);

public sealed record GpuHardwareInfo(
    string Name,
    uint VendorId,
    string VendorName,
    double DedicatedVramGb,
    double SharedVramGb,
    bool IsIntegratedOnly)
{
    public string VendorIdHex => VendorId > 0 ? $"0x{VendorId:X4}" : "N/A";
}

public sealed record RamHardwareInfo(
    double TotalCapacityGb,
    int StickCount,
    uint ConfiguredClockMhz);

public sealed record DisplayHardwareInfo(
    uint Width,
    uint Height,
    uint RefreshRateHz)
{
    public string FormattedSummary => $"{Width}x{Height} @ {RefreshRateHz} Hz";
}

public sealed record StorageHardwareInfo(
    string DiskType,
    string FriendlyName,
    double CapacityGb);

public sealed record ThermalSensorReading(
    bool IsSensorAvailable,
    double Celsius,
    string DisplayText,
    string SourceDescription);

