using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X1Box;

internal sealed class BatterySnapshot
{
    public bool Available { get; init; }
    public bool HeadsetOnline { get; init; }
    public bool IsCharging { get; init; }
    public int? HeadsetPercent { get; init; }
    public int? RawHeadsetLevel { get; init; }
    public int? DockPercent { get; init; }
    public int? RawDockLevel { get; init; }
    public string DockState { get; init; } = "Unknown"; // Full | Charging | Empty | Unknown
    public byte StatusByte { get; init; }
    public string RawStatusHex { get; init; } = string.Empty;
    public string? Error { get; init; }
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

/// <summary>
/// Direct, shared-access Win32 HID reader for SteelSeries Arctis Nova Pro Wireless
/// base station (VID 0x1038, PID 0x12E0 / 0x12E5, UsagePage 0xFFC0, Interface 4).
/// Uses FILE_SHARE_READ | FILE_SHARE_WRITE so it never conflicts with SteelSeries GG.
/// </summary>
internal static class BatteryMonitor
{
    private const ushort UsagePageVendor = 0xFFC0;
    private const byte ReportId = 0x06;
    private const byte CmdStatus = 0xB0;
    private const byte StatusOffline = 0x01;
    private const byte StatusCableCharging = 0x02;

    private static readonly string[] MatchSubstrings =
    [
        "vid_1038&pid_12e0", // Arctis Nova Pro Wireless Base Station
        "vid_1038&pid_12e5"  // Arctis Nova Pro Wireless X Base Station
    ];

    private const string HidMutexName = "Local\\X1Box_NovaHidMutex";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SP_DEVICE_INTERFACE_DETAIL_DATA
    {
        public int cbSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, IntPtr devInfoData, ref Guid interfaceClassGuid, uint index, ref SP_DEVICE_INTERFACE_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr devInfo, ref SP_DEVICE_INTERFACE_DATA data, ref SP_DEVICE_INTERFACE_DETAIL_DATA detail, uint detailSize, out uint requiredSize, IntPtr devInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr p);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr p, out HIDP_CAPS caps);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle h, byte[] buf, uint len, out uint written, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle h, byte[] buf, uint len, out uint read, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);

    public static Task<BatterySnapshot> ReadAsync(int timeoutMs = 1200) =>
        Task.Run(() => ReadSync(timeoutMs));

    private static BatterySnapshot ReadSync(int timeoutMs)
    {
        if (!Gate.Wait(0))
        {
            return new BatterySnapshot { Available = false, Error = "Battery read already in progress." };
        }

        Mutex? ipcMutex = null;
        bool hasMutex = false;
        try
        {
            try
            {
                ipcMutex = new Mutex(false, HidMutexName);
                hasMutex = ipcMutex.WaitOne(1500);
            }
            catch (AbandonedMutexException)
            {
                hasMutex = true;
            }
            if (!hasMutex)
                return new BatterySnapshot { Available = false, Error = "Headset HID bus busy (another X1Box call)." };

            string? path = FindBaseStationPath(out int reportLen);
            if (string.IsNullOrEmpty(path))
            {
                return new BatterySnapshot { Available = false, Error = "Arctis Nova Pro Wireless base station not found." };
            }

            const uint GENERIC_READ = 0x80000000;
            const uint GENERIC_WRITE = 0x40000000;
            const uint FILE_SHARE_RW = 0x00000003;
            const uint OPEN_EXISTING = 3;

            using var handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                return new BatterySnapshot { Available = false, Error = $"HID open failed (Win32 {err})." };
            }

            int packetLen = Math.Max(reportLen, 64);
            byte[] cmd = new byte[packetLen];
            cmd[0] = ReportId;
            cmd[1] = CmdStatus;

            if (!WriteFile(handle, cmd, (uint)packetLen, out _, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                return new BatterySnapshot { Available = true, Error = $"HID write failed (Win32 {err})." };
            }

            // Read up to 4 packets in case another event arrived right before our 0x06 0xB0 reply.
            var deadline = Environment.TickCount64 + timeoutMs;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 50)
                    break;

                var (ok, nread, resp, err) = ReadWithTimeout(handle, packetLen, remaining);
                if (!ok)
                    return new BatterySnapshot { Available = true, Error = err ?? "HID read timeout." };

                if (nread >= 16 && resp[0] == ReportId && resp[1] == CmdStatus)
                {
                    byte status = resp[15];
                    bool online = status != StatusOffline;
                    bool charging = status == StatusCableCharging;
                    int rawHeadset = resp[6];
                    int rawDock = resp[7];

                    int? headsetPct = online && rawHeadset <= 8 ? MapStepToPercent(rawHeadset) : null;
                    int? dockPct = rawDock <= 8 ? MapStepToPercent(rawDock) : null;
                    string dockState = rawDock switch
                    {
                        8 => "Full",
                        0 => "Empty",
                        >= 1 and <= 7 => "Charging",
                        _ => "Unknown"
                    };
                    string rawHex = string.Join(" ", resp.Take(16).Select(b => b.ToString("X2")));

                    return new BatterySnapshot
                    {
                        Available = true,
                        HeadsetOnline = online,
                        IsCharging = charging,
                        HeadsetPercent = headsetPct,
                        RawHeadsetLevel = rawHeadset <= 8 ? rawHeadset : null,
                        DockPercent = dockPct,
                        RawDockLevel = rawDock <= 8 ? rawDock : null,
                        DockState = dockState,
                        StatusByte = status,
                        RawStatusHex = rawHex
                    };
                }
            }

            return new BatterySnapshot { Available = true, Error = "No valid battery reply received." };
        }
        catch (Exception ex)
        {
            return new BatterySnapshot { Available = false, Error = ex.Message };
        }
        finally
        {
            if (hasMutex && ipcMutex != null)
            {
                try { ipcMutex.ReleaseMutex(); } catch { }
            }
            ipcMutex?.Dispose();
            Gate.Release();
        }
    }

    private static (bool Ok, uint Read, byte[] Buffer, string? Error) ReadWithTimeout(SafeFileHandle handle, int packetLen, int timeoutMs)
    {
        byte[] buf = new byte[packetLen];
        uint nread = 0;
        int winErr = 0;
        using var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            try
            {
                if (!ReadFile(handle, buf, (uint)packetLen, out nread, IntPtr.Zero))
                    winErr = Marshal.GetLastWin32Error();
            }
            catch
            {
                winErr = -1;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true
        };
        thread.Start();

        if (!done.Wait(timeoutMs))
        {
            CancelIoEx(handle, IntPtr.Zero);
            done.Wait(400);
            return (false, 0, buf, "HID read timed out.");
        }

        if (winErr != 0)
            return (false, 0, buf, $"HID read failed (Win32 {winErr}).");

        return (true, nread, buf, null);
    }

    private static int MapStepToPercent(int step) =>
        Math.Clamp((int)Math.Round(step * 100.0 / 8.0, MidpointRounding.AwayFromZero), 0, 100);

    private static string? FindBaseStationPath(out int reportLen)
    {
        reportLen = 64;
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, 0x02 | 0x10);
        if (devInfo == new IntPtr(-1))
            return null;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            uint idx = 0;
            while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx++, ref ifData))
            {
                var detail = new SP_DEVICE_INTERFACE_DETAIL_DATA { cbSize = IntPtr.Size == 8 ? 8 : 6 };
                if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, ref detail, 1024, out _, IntPtr.Zero))
                    continue;

                string path = detail.DevicePath;
                if (!MatchSubstrings.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase)))
                    continue;

                using var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid) continue;

                if (HidD_GetPreparsedData(h, out IntPtr pp))
                {
                    try
                    {
                        HidP_GetCaps(pp, out HIDP_CAPS caps);
                        if (caps.UsagePage == UsagePageVendor && caps.InputReportByteLength >= 16 && caps.OutputReportByteLength >= 16)
                        {
                            reportLen = Math.Max(caps.InputReportByteLength, caps.OutputReportByteLength);
                            return path;
                        }
                    }
                    finally
                    {
                        HidD_FreePreparsedData(pp);
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return null;
    }
}
