using System.IO;
using System.Runtime.InteropServices;

namespace GMZOpt.Helpers;

/// <summary>
/// Interoperabilidade estritamente User-Mode com APIs oficiais do Windows 10/11:
/// PowrProf.dll, DXGI.dll, ntdll.dll, kernel32.dll e dnsapi.dll.
/// Nenhum driver de kernel (.sys), WinRing0 ou InpOutx64 é utilizado.
/// </summary>
public static class NativeUserModeInterop
{
    public static readonly Guid PowerSchemeBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid PowerSchemeHighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid PowerSchemeUltimatePerformance = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    // GUIDs oficiais do subgrupo de Processador no PowrProf.dll
    public static readonly Guid PowerSubGroupProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    public static readonly Guid PowerSettingPerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    public static readonly Guid PowerSettingCoreParkingMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");

    private static readonly Guid IidIdxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint DxgiAdapterFlagSoftware = 2;

    #region PowrProf.dll (User-Mode Power Schemes)

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadFriendlyName(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        IntPtr PowerSettingGuid,
        IntPtr Buffer,
        ref uint BufferSize);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadACValueIndex(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        ref Guid SubGroupOfPowerSettingsGuid,
        ref Guid PowerSettingGuid,
        out uint AcValueIndex);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadDCValueIndex(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        ref Guid SubGroupOfPowerSettingsGuid,
        ref Guid PowerSettingGuid,
        out uint DcValueIndex);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerWriteACValueIndex(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        ref Guid SubGroupOfPowerSettingsGuid,
        ref Guid PowerSettingGuid,
        uint AcValueIndex);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        ref Guid SubGroupOfPowerSettingsGuid,
        ref Guid PowerSettingGuid,
        uint DcValueIndex);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static (Guid SchemeGuid, string FriendlyName) GetActivePowerScheme()
    {
        IntPtr ptrGuid = IntPtr.Zero;
        try
        {
            uint result = PowerGetActiveScheme(IntPtr.Zero, out ptrGuid);
            if (result == 0 && ptrGuid != IntPtr.Zero)
            {
                Guid guid = Marshal.PtrToStructure<Guid>(ptrGuid);
                string name = ReadPowerSchemeFriendlyName(guid);
                return (guid, name);
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Falha ao consultar plano de energia via PowrProf: {ex.Message}");
        }
        finally
        {
            if (ptrGuid != IntPtr.Zero)
            {
                LocalFree(ptrGuid);
            }
        }

        return (PowerSchemeBalanced, "Equilibrado (Padrão)");
    }

    public static bool SetActivePowerScheme(Guid schemeGuid)
    {
        try
        {
            Guid target = schemeGuid;
            uint status = PowerSetActiveScheme(IntPtr.Zero, ref target);
            return status == 0;
        }
        catch (Exception ex)
        {
            LocalLogger.Error("Erro ao definir plano de energia via PowrProf.", ex);
            return false;
        }
    }

    public static string ReadPowerSchemeFriendlyName(Guid schemeGuid)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            Guid target = schemeGuid;
            uint size = 0;
            _ = PowerReadFriendlyName(IntPtr.Zero, ref target, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
            if (size == 0)
            {
                return FallbackPowerName(schemeGuid);
            }

            buffer = Marshal.AllocHGlobal((int)size);
            uint res = PowerReadFriendlyName(IntPtr.Zero, ref target, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
            if (res == 0)
            {
                string? friendly = Marshal.PtrToStringUni(buffer);
                if (!string.IsNullOrWhiteSpace(friendly))
                {
                    return friendly.TrimEnd('\0');
                }
            }
        }
        catch
        {
            // Fallback amigável caso o esquema não possua string localizada
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return FallbackPowerName(schemeGuid);
    }

    private static string FallbackPowerName(Guid guid)
    {
        if (guid == PowerSchemeUltimatePerformance) return "Desempenho Máximo";
        if (guid == PowerSchemeHighPerformance) return "Alto Desempenho";
        if (guid == PowerSchemeBalanced) return "Equilibrado";
        return $"Plano ({guid.ToString()[..8]})";
    }

    public static (uint AcValue, uint DcValue, bool Success) ReadProcessorPowerSetting(Guid schemeGuid, Guid settingGuid, uint defaultFallback)
    {
        try
        {
            Guid scheme = schemeGuid;
            Guid subGroup = PowerSubGroupProcessor;
            Guid setting = settingGuid;

            uint r1 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out uint acVal);
            uint r2 = PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out uint dcVal);

            if (r1 == 0 && r2 == 0)
            {
                return (acVal, dcVal, true);
            }

            if (r1 == 0)
            {
                return (acVal, acVal, true);
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Leitura PowrProf setting {settingGuid} usou fallback: {ex.Message}");
        }

        return (defaultFallback, defaultFallback, false);
    }

    public static bool WriteProcessorPowerSetting(Guid schemeGuid, Guid settingGuid, uint acValue, uint dcValue)
    {
        try
        {
            Guid scheme = schemeGuid;
            Guid subGroup = PowerSubGroupProcessor;
            Guid setting = settingGuid;

            uint w1 = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, acValue);
            uint w2 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, dcValue);
            uint apply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);

            return w1 == 0 && w2 == 0 && apply == 0;
        }
        catch (Exception ex)
        {
            LocalLogger.Error($"Falha ao gravar configuração de CPU via PowrProf ({settingGuid}).", ex);
            return false;
        }
    }

    #endregion

    #region ntdll.dll (User-Mode Timer Resolution)

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryTimerResolution(
        out uint MinimumResolution,
        out uint MaximumResolution,
        out uint CurrentResolution);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetTimerResolution(
        uint DesiredResolution,
        [MarshalAs(UnmanagedType.U1)] bool SetResolution,
        out uint CurrentResolution);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetSystemInformation(
        int SystemInformationClass,
        ref int SystemInformation,
        uint SystemInformationLength);

    // Advapi32.dll (Habilitação User-Mode de SeProfileSingleProcessPrivilege no token atual para Purge Standby List)
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int SystemMemoryListInformationClass = 80;
    private const int MemoryPurgeStandbyListCommand = 4;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivilegesSingle
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr ProcessHandle,
        uint DesiredAccess,
        out IntPtr TokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(
        string? lpSystemName,
        string lpName,
        out Luid lpLuid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr TokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool DisableAllPrivileges,
        ref TokenPrivilegesSingle NewState,
        uint BufferLength,
        IntPtr PreviousState,
        IntPtr ReturnLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static (double CurrentMs, double MinMs, double MaxMs) QuerySystemTimerResolution()
    {
        try
        {
            int status = NtQueryTimerResolution(out uint minRes, out uint maxRes, out uint currentRes);
            if (status == 0)
            {
                // Unidades de 100ns -> milissegundos
                return (
                    Math.Round(currentRes / 10000.0, 3),
                    Math.Round(minRes / 10000.0, 3),
                    Math.Round(maxRes / 10000.0, 3));
            }
        }
        catch
        {
            // Ignora falha silenciosamente
        }

        return (15.625, 15.625, 0.500);
    }

    public static bool RequestProcessHighTimerResolution(bool enable)
    {
        return LockTimerResolution05Ms(enable, out _);
    }

    /// <summary>
    /// Trava a resolução do timer do Windows em 0.5 ms (5000 unidades de 100ns) via NtSetTimerResolution (ntdll.dll)
    /// exclusivamente durante a sessão ativa, ou libera a trava quando enable = false.
    /// </summary>
    public static bool LockTimerResolution05Ms(bool enable, out double actualResolutionMs)
    {
        actualResolutionMs = 15.625;
        try
        {
            // 5000 * 100ns = 0.500 ms (se o hardware suportar 0.5ms; caso o limite máximo seja ex: 0.499ms ou 1.0ms, respeita o teto de 0.5ms)
            const uint Desired05Ms = 5000;
            int qStatus = NtQueryTimerResolution(out _, out uint maxSupportedRes, out uint currentBefore);
            uint target = (qStatus == 0 && maxSupportedRes > Desired05Ms) ? maxSupportedRes : Desired05Ms;

            int status = NtSetTimerResolution(target, enable, out uint currentAfter);
            uint effective = status == 0 ? currentAfter : currentBefore;
            if (effective > 0)
            {
                actualResolutionMs = Math.Round(effective / 10000.0, 3);
            }

            return status == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Executa um Purge pontual da Standby List do Windows via NtSetSystemInformation (MemoryPurgeStandbyList = 4)
    /// exclusivamente antes de abrir jogos pesados em RAM (como Rust), SEM tocar no Working Set de aplicativos abertos.
    /// </summary>
    public static bool PurgeStandbyListOnly()
    {
        if (!SecurityCompliance.IsRunningAsAdministrator())
        {
            return false;
        }

        IntPtr tokenHandle = IntPtr.Zero;
        try
        {
            using var currentProc = System.Diagnostics.Process.GetCurrentProcess();
            if (OpenProcessToken(currentProc.Handle, TokenAdjustPrivileges | TokenQuery, out tokenHandle) &&
                LookupPrivilegeValueW(null, "SeProfileSingleProcessPrivilege", out Luid luid))
            {
                var tp = new TokenPrivilegesSingle
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SePrivilegeEnabled
                };

                _ = AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }

            int command = MemoryPurgeStandbyListCommand; // 4 = MemoryPurgeStandbyList (não altera Working Sets ativos)
            int ntStatus = NtSetSystemInformation(
                SystemMemoryListInformationClass,
                ref command,
                (uint)sizeof(int));

            return ntStatus == 0;
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"PurgeStandbyList concluído com aviso: {ex.Message}");
            return false;
        }
        finally
        {
            if (tokenHandle != IntPtr.Zero)
            {
                _ = CloseHandle(tokenHandle);
            }
        }
    }

    #endregion

    #region DXGI.dll (User-Mode GPU Enumeration)

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr thisPtr, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr thisPtr, out DxgiAdapterDesc1 desc);

    public sealed record DxgiAdapterDetail(
        string Name,
        uint VendorId,
        uint DeviceId,
        ulong DedicatedVramBytes,
        ulong SharedVramBytes,
        bool IsSoftwareAdapter);

    public static IReadOnlyList<DxgiAdapterDetail> EnumerateAllDxgiAdapters()
    {
        var adapters = new List<DxgiAdapterDetail>();
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            Guid iid = IidIdxgiFactory1;
            int hr = CreateDXGIFactory1(ref iid, out factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero)
            {
                return adapters;
            }

            IntPtr factoryVtbl = Marshal.ReadIntPtr(factoryPtr);
            IntPtr enumAdapters1FnPtr = Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumAdapters1FnPtr);

            for (uint index = 0; index < 12; index++)
            {
                int enumHr = enumAdapters1(factoryPtr, index, out IntPtr adapterPtr);
                if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapterPtr == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    IntPtr adapterVtbl = Marshal.ReadIntPtr(adapterPtr);
                    IntPtr getDesc1FnPtr = Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(getDesc1FnPtr);

                    if (getDesc1(adapterPtr, out DxgiAdapterDesc1 desc) >= 0)
                    {
                        bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                        string cleanName = string.IsNullOrWhiteSpace(desc.Description)
                            ? "GPU DirectX"
                            : desc.Description.Trim().TrimEnd('\0');

                        adapters.Add(new DxgiAdapterDetail(
                            Name: cleanName,
                            VendorId: desc.VendorId,
                            DeviceId: desc.DeviceId,
                            DedicatedVramBytes: (ulong)desc.DedicatedVideoMemory,
                            SharedVramBytes: (ulong)desc.SharedSystemMemory,
                            IsSoftwareAdapter: isSoftware));
                    }
                }
                finally
                {
                    ReleaseComPtr(adapterPtr);
                }
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Enumeração DXGI concluída com fallback: {ex.Message}");
        }
        finally
        {
            ReleaseComPtr(factoryPtr);
        }

        return adapters;
    }

    private static void ReleaseComPtr(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(ptr);
            IntPtr releaseFnPtr = Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size);
            var release = Marshal.GetDelegateForFunctionPointer<ComReleaseDelegate>(releaseFnPtr);
            _ = release(ptr);
        }
        catch
        {
            // Ignora falha no cleanup COM
        }
    }

    #endregion

    #region Kernel32 Memory & DnsApi (User-Mode)

#pragma warning disable CS0649
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
#pragma warning restore CS0649

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache", ExactSpelling = true)]
    private static extern uint DnsFlushResolverCache();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize);

    /// <summary>
    /// Enxuga o Working Set do processo atual em User-Mode para manter o SafetyWatchdog abaixo de 8 MB de RAM
    /// após fechar a interface WPF.
    /// </summary>
    public static void TrimCurrentProcessWorkingSet()
    {
        try
        {
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            _ = SetProcessWorkingSetSize(current.Handle, new IntPtr(-1), new IntPtr(-1));
            _ = K32EmptyWorkingSet(current.Handle);
        }
        catch
        {
            // Ignora falha silenciosamente
        }
    }

    public static (uint LoadPercent, double UsedGb, double TotalGb) QueryMemoryUsage()
    {
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
        {
            double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double availGb = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            double usedGb = Math.Max(0, totalGb - availGb);
            return (mem.dwMemoryLoad, Math.Round(usedGb, 1), Math.Round(totalGb, 1));
        }

        return (0, 0, 0);
    }

    public static bool FlushDnsCacheUserMode()
    {
        try
        {
            return DnsFlushResolverCache() != 0;
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #region User32 EnumDisplaySettingsW (Monitor Resolution & Refresh Rate)

    private const int EnumCurrentSettings = -1;

#pragma warning disable CS0649
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevModeW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }
#pragma warning restore CS0649

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(
        string? lpszDeviceName,
        int iModeNum,
        ref DevModeW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(
        uint uiAction,
        uint uiParam,
        IntPtr pvParam,
        uint fWinIni);

    private const uint SpiSetKeyboardSpeed = 0x000B;
    private const uint SpiSetKeyboardDelay = 0x0017;
    private const uint SpifSendChange = 0x0002;

    public static void ApplyKeyboardParametersLive(int keyboardDelay, int keyboardSpeed)
    {
        try
        {
            uint clampedDelay = (uint)Math.Clamp(keyboardDelay, 0, 3);
            uint clampedSpeed = (uint)Math.Clamp(keyboardSpeed, 0, 31);
            _ = SystemParametersInfoW(SpiSetKeyboardDelay, clampedDelay, IntPtr.Zero, SpifSendChange);
            _ = SystemParametersInfoW(SpiSetKeyboardSpeed, clampedSpeed, IntPtr.Zero, SpifSendChange);
        }
        catch
        {
            // Ignora falha silenciosamente
        }
    }

    public sealed record DisplayModeInfo(uint Width, uint Height, uint RefreshRateHz, uint BitsPerPixel);

    public static DisplayModeInfo QueryPrimaryDisplayMode()
    {
        try
        {
            var devMode = new DevModeW
            {
                dmSize = (ushort)Marshal.SizeOf<DevModeW>()
            };

            if (EnumDisplaySettingsW(null, EnumCurrentSettings, ref devMode) && devMode.dmPelsWidth > 0)
            {
                return new DisplayModeInfo(
                    devMode.dmPelsWidth,
                    devMode.dmPelsHeight,
                    devMode.dmDisplayFrequency,
                    devMode.dmBitsPerPel);
            }
        }
        catch (Exception ex)
        {
            LocalLogger.Warn($"Falha ao ler modo de vídeo via EnumDisplaySettings: {ex.Message}");
        }

        return new DisplayModeInfo(1920, 1080, 60, 32);
    }

    #endregion
}

