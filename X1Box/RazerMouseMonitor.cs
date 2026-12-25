using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X1Box;

internal sealed class MouseBatterySnapshot
{
    public bool Available { get; init; }
    public string DeviceName { get; init; } = "Razer Viper V3 Pro";
    public string Mode { get; init; } = string.Empty; // "Wired" or "Wireless"
    public int? BatteryPercent { get; init; }
    public int? RawBattery { get; init; }
    public bool IsCharging { get; init; }
    public int? DpiX { get; init; }
    public int? DpiY { get; init; }
    public int? PollingHz { get; init; }
    public string? Error { get; init; }
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

/// <summary>
/// Zero-Synapse, direct Win32 HID feature-report reader for Razer Viper V3 Pro
/// (VID 0x1532, PID 0x00C0 Wired / 0x00C1 Wireless / 0x00DE SE Wired / 0x00DF SE Wireless).
/// Uses a cross-process mutex + strict command-echo matching so background polling and CLI
/// calls never read stale/mismatched feature-report buffers.
/// </summary>
internal static class RazerMouseMonitor
{
    private const int ReportLength = 91; // 1-byte report ID + 90-byte Razer protocol packet
    private const byte StatusBusy = 0x01;
    private const byte StatusOk = 0x02;
    private const string HidMutexName = "Local\\X1Box_RazerHidMutex";

    private static readonly (string Pattern, string Name, string Mode)[] SupportedDevices =
    [
        ("vid_1532&pid_00c0", "Razer Viper V3 Pro", "Wired"),
        ("vid_1532&pid_00c1", "Razer Viper V3 Pro", "Wireless"),
        ("vid_1532&pid_00de", "Razer Viper V3 Pro SE", "Wired"),
        ("vid_1532&pid_00df", "Razer Viper V3 Pro SE", "Wireless"),
    ];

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

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);

    public static Task<MouseBatterySnapshot> ReadAsync() => Task.Run(ReadSync);

    private static MouseBatterySnapshot ReadSync()
    {
        if (!Gate.Wait(0))
            return new MouseBatterySnapshot { Available = false, Error = "Mouse read already in progress." };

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
                return new MouseBatterySnapshot { Available = false, Error = "Mouse HID bus busy (another X1Box call)." };

            var found = FindMouseInterface();
            if (found == null)
                return new MouseBatterySnapshot { Available = false, Error = "Razer Viper V3 Pro not detected." };

            const uint FILE_SHARE_RW = 0x00000003;
            const uint OPEN_EXISTING = 3;

            // access=0 lets Windows send/receive feature reports on mouse interfaces without elevation or conflicts.
            using var handle = CreateFile(found.Value.Path, 0, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                return new MouseBatterySnapshot { Available = false, DeviceName = found.Value.Name, Mode = found.Value.Mode, Error = $"HID open failed (Win32 {err})." };
            }

            // Battery: tx 0x1F (mouse via dongle or wired), class 0x07, cmd 0x80, size 0x02
            byte[]? bat = QueryVerified(handle, 0x1F, 0x07, 0x80, 0x02) ?? QueryVerified(handle, 0xFF, 0x07, 0x80, 0x02);
            if (bat == null)
            {
                return new MouseBatterySnapshot
                {
                    Available = true,
                    DeviceName = found.Value.Name,
                    Mode = found.Value.Mode,
                    Error = "Mouse battery reply timed out or mismatched."
                };
            }

            int rawBat = bat[10];
            int pct = Math.Clamp((int)Math.Round(rawBat * 100.0 / 255.0), 0, 100);

            byte[]? chg = QueryVerified(handle, 0x1F, 0x07, 0x84, 0x02);
            bool charging = chg != null && chg[10] == 1;
            if (found.Value.Mode == "Wired")
                charging = charging || pct < 100;

            int? dpiX = null, dpiY = null;
            byte[]? dpi = QueryVerified(handle, 0x1F, 0x04, 0x85, 0x07);
            if (dpi != null)
            {
                int x = (dpi[10] << 8) | dpi[11];
                int y = (dpi[12] << 8) | dpi[13];
                if (x >= 100 && x <= 40000 && y >= 100 && y <= 40000)
                {
                    dpiX = x;
                    dpiY = y;
                }
            }

            int? pollingHz = null;
            byte[]? poll = QueryVerified(handle, 0x1F, 0x00, 0x85, 0x01);
            if (poll != null)
            {
                pollingHz = poll[9] switch
                {
                    0x01 => 1000,
                    0x02 => 500,
                    0x08 => 125,
                    _ => null
                };
            }

            return new MouseBatterySnapshot
            {
                Available = true,
                DeviceName = found.Value.Name,
                Mode = found.Value.Mode,
                BatteryPercent = pct,
                RawBattery = rawBat,
                IsCharging = charging,
                DpiX = dpiX,
                DpiY = dpiY,
                PollingHz = pollingHz
            };
        }
        catch (Exception ex)
        {
            return new MouseBatterySnapshot { Available = false, Error = ex.Message };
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

    private static byte[]? QueryVerified(SafeFileHandle handle, byte txId, byte cmdClass, byte cmdId, byte dataSize)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            byte[] pkt = new byte[ReportLength];
            pkt[0] = 0x00; // report id
            pkt[1] = 0x00; // new command
            pkt[2] = txId;
            pkt[3] = 0x00;
            pkt[4] = 0x00;
            pkt[5] = 0x00;
            pkt[6] = dataSize;
            pkt[7] = cmdClass;
            pkt[8] = cmdId;

            byte crc = 0;
            for (int i = 3; i <= 88; i++) crc ^= pkt[i];
            pkt[89] = crc;
            pkt[90] = 0x00;

            if (!HidD_SetFeature(handle, pkt, pkt.Length))
                return null;

            for (int poll = 0; poll < 3; poll++)
            {
                Thread.Sleep(attempt == 0 && poll == 0 ? 60 : 40);
                byte[] resp = new byte[ReportLength];
                resp[0] = 0x00;
                if (!HidD_GetFeature(handle, resp, resp.Length))
                    break;

                bool echoMatches = resp[7] == cmdClass && resp[8] == cmdId;
                if (resp[1] == StatusOk && echoMatches)
                    return resp;

                if (resp[1] == StatusBusy)
                    continue;

                // Not supported / failure on a matching echo: don't spin.
                if (echoMatches && resp[1] is 0x03 or 0x05)
                    return null;
            }
        }
        return null;
    }

    private static (string Path, string Name, string Mode)? FindMouseInterface()
    {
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
                var match = SupportedDevices.FirstOrDefault(d => path.Contains(d.Pattern, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(match.Pattern))
                    continue;

                using var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid) continue;

                if (HidD_GetPreparsedData(h, out IntPtr pp))
                {
                    try
                    {
                        HidP_GetCaps(pp, out HIDP_CAPS caps);
                        if (caps.FeatureReportByteLength >= ReportLength)
                            return (path, match.Name, match.Mode);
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
