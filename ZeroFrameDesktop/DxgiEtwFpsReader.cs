using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ZeroFrameDesktop;

/// <summary>
/// Vanguard-safe, zero-DLL-injection Windows DXGI ETW frame-present FPS reader.
/// Subscribes to the built-in Microsoft-Windows-DXGI provider in real-time mode
/// using pure advapi32.dll P/Invoke (zero NuGet packages, zero PresentMon.exe,
/// zero process memory reads or DLL injection).
///
/// Activates only as a fallback when a supported game is running and RTSS is
/// blocked/unavailable (e.g. VALORANT under Riot Vanguard).
/// </summary>
internal sealed class DxgiEtwFpsReader : IDisposable
{
    private const string SessionName = "ZeroFrame-DXGI-FPS";
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");

    // Win32 / ETW constants (evntrace.h / wmistr.h / evntcons.h)
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const uint ClientContextQpc = 1;
    private const byte TraceLevelInformation = 4;

    private const uint ErrorSuccess = 0;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorAlreadyExists = 183;
    private const ulong InvalidProcessTraceHandle = ulong.MaxValue;

    // Microsoft-Windows-DXGI manifest event IDs:
    //   42 = PresentStart (task="Present", opcode="win:Start")
    //   55 = PresentMultiplaneOverlayStart (task="PresentMultiplaneOverlay", opcode="win:Start")
    //   (Note: 56 is PresentMultiplaneOverlayStop, opcode="win:Stop", intentionally excluded.)
    private const ushort EventIdPresentStart = 42;
    private const ushort EventIdPresentMpoStart = 55;
    private const byte OpcodeStart = 1;

    private const int RingCapacity = 512; // Must remain a power of 2
    private const int RingMask = RingCapacity - 1;
    private const int StartRetryCooldownMs = 5000;

    private static readonly double QpcTicksPerMs = Stopwatch.Frequency / 1000.0;
    private static readonly long DedupTicks = Math.Max(1L, (long)Math.Round(Stopwatch.Frequency * 0.0001)); // 0.1 ms
    private static readonly long Window1000MsTicks = (long)Math.Round(Stopwatch.Frequency * 1.0);
    private static readonly long Window1500MsTicks = (long)Math.Round(Stopwatch.Frequency * 1.5);

    private readonly object _lifecycleLock = new();
    private readonly object _ringLock = new();

    // Zero-allocation circular buffer of QPC frame timestamps
    private readonly long[] _timestampsQpc = new long[RingCapacity];
    private readonly long[] _scratchTs = new long[RingCapacity];
    private readonly double[] _scratchDeltasMs = new double[RingCapacity];
    private int _writeIndex;
    private int _count;
    private long _lastAcceptedQpc;

    // Keep callback delegate rooted for the full lifetime of this reader so GC never collects it
    private readonly EventRecordCallbackDelegate _eventRecordCallback;

    private int _targetPid;
    private ulong _sessionHandle;
    private ulong _consumerHandle = InvalidProcessTraceHandle;
    private IntPtr _loggerNamePtr;
    private Thread? _consumerThread;
    private long _lastStartAttemptTickMs = -StartRetryCooldownMs;
    private volatile bool _isActive;
    private volatile bool _permissionRequired;
    private bool _disposed;

    public DxgiEtwFpsReader()
    {
        _eventRecordCallback = OnEventRecord;
    }

    public bool IsActive => _isActive;

    public bool PermissionRequired => _permissionRequired;

    public void EnsureStartedForProcess(int pid, string processName)
    {
        if (pid <= 0 || _permissionRequired) return;

        (ulong SessionHandle, ulong ConsumerHandle, Thread? Thread, IntPtr LoggerNamePtr) previousState;
        lock (_lifecycleLock)
        {
            if (_disposed || _permissionRequired) return;

            if (_isActive && Volatile.Read(ref _targetPid) == pid)
            {
                return;
            }

            long nowTickMs = Environment.TickCount64;
            if (!_isActive && nowTickMs - _lastStartAttemptTickMs < StartRetryCooldownMs)
            {
                return;
            }

            _lastStartAttemptTickMs = nowTickMs;
            previousState = DetachLocked();
        }

        // Stop & join any prior session outside _lifecycleLock so RunProcessTrace's finally cannot stall
        CleanupDetached(previousState);
        ResetRing();

        (ulong SessionHandle, ulong ConsumerHandle, Thread? Thread, IntPtr LoggerNamePtr) failedState = default;
        lock (_lifecycleLock)
        {
            if (_disposed || _permissionRequired) return;
            if (_isActive && Volatile.Read(ref _targetPid) == pid) return;

            Volatile.Write(ref _targetPid, pid);

            int propsStructSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
            int totalSize = propsStructSize + 2048; // Space for LoggerName + LogFileName returned by ControlTraceW
            IntPtr propsPtr = Marshal.AllocHGlobal(totalSize);

            try
            {
                InitializePropertiesBuffer(propsPtr, propsStructSize, totalSize);

                uint startStatus = StartTraceW(out ulong sessionHandle, SessionName, propsPtr);
                if (startStatus == ErrorAlreadyExists)
                {
                    // Clean up stale session left behind by a previous crash and retry once
                    InitializePropertiesBuffer(propsPtr, propsStructSize, totalSize);
                    _ = ControlTraceW(0, SessionName, propsPtr, EventTraceControlStop);

                    InitializePropertiesBuffer(propsPtr, propsStructSize, totalSize);
                    startStatus = StartTraceW(out sessionHandle, SessionName, propsPtr);
                }

                if (startStatus == ErrorAccessDenied)
                {
                    _permissionRequired = true;
                    Volatile.Write(ref _targetPid, 0);
                    return;
                }

                if (startStatus != ErrorSuccess || sessionHandle == 0)
                {
                    Volatile.Write(ref _targetPid, 0);
                    return;
                }

                _sessionHandle = sessionHandle;

                Guid providerGuid = DxgiProviderGuid;
                uint enableStatus = EnableTraceEx2(
                    sessionHandle,
                    ref providerGuid,
                    EventControlCodeEnableProvider,
                    TraceLevelInformation,
                    matchAnyKeyword: 0,
                    matchAllKeyword: 0,
                    timeout: 0,
                    enableParameters: IntPtr.Zero);

                if (enableStatus != ErrorSuccess)
                {
                    if (enableStatus == ErrorAccessDenied)
                    {
                        _permissionRequired = true;
                    }
                    failedState = DetachLocked();
                    return;
                }

                IntPtr loggerNamePtr = Marshal.StringToHGlobalUni(SessionName);
                var logfile = new EVENT_TRACE_LOGFILEW
                {
                    LogFileName = IntPtr.Zero,
                    LoggerName = loggerNamePtr,
                    ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord,
                    BufferCallback = IntPtr.Zero,
                    EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_eventRecordCallback),
                    Context = IntPtr.Zero
                };

                ulong consumerHandle = OpenTraceW(ref logfile);
                if (consumerHandle == InvalidProcessTraceHandle)
                {
                    int openErr = Marshal.GetLastWin32Error();
                    if (openErr == ErrorAccessDenied)
                    {
                        _permissionRequired = true;
                    }
                    Marshal.FreeHGlobal(loggerNamePtr);
                    failedState = DetachLocked();
                    return;
                }

                _loggerNamePtr = loggerNamePtr;
                _consumerHandle = consumerHandle;
                _isActive = true;

                ulong threadConsumerHandle = consumerHandle;
                var thread = new Thread(() => RunProcessTrace(threadConsumerHandle))
                {
                    IsBackground = true,
                    Name = "ZeroFrame-DXGI-ETW",
                    Priority = ThreadPriority.BelowNormal
                };
                _consumerThread = thread;
                thread.Start();
            }
            catch
            {
                failedState = DetachLocked();
            }
            finally
            {
                Marshal.FreeHGlobal(propsPtr);
            }
        }

        if (failedState.SessionHandle != 0 || failedState.ConsumerHandle != 0 || failedState.Thread != null || failedState.LoggerNamePtr != IntPtr.Zero)
        {
            CleanupDetached(failedState);
        }
    }

    public RtssReading? TryRead(int pid, string processName)
    {
        if (!_isActive || pid <= 0 || Volatile.Read(ref _targetPid) != pid)
        {
            return null;
        }

        long nowQpc = Stopwatch.GetTimestamp();
        long cutoff1500 = nowQpc - Window1500MsTicks;
        long cutoff1000 = nowQpc - Window1000MsTicks;

        int copied = 0;
        lock (_ringLock)
        {
            int n = _count;
            if (n < 3) return null;

            int startIdx = (_writeIndex - n + RingCapacity) & RingMask;
            for (int i = 0; i < n; i++)
            {
                long ts = _timestampsQpc[(startIdx + i) & RingMask];
                if (ts >= cutoff1500 && ts <= nowQpc)
                {
                    _scratchTs[copied++] = ts;
                }
            }

            if (copied < 3) return null;

            // Sort in place in case per-CPU real-time buffers delivered frames slightly out of order
            Array.Sort(_scratchTs, 0, copied);

            // Prefer the last ~1.0s when enough samples exist; otherwise fall back to the 1.5s window
            int firstIdx = 0;
            while (firstIdx < copied && _scratchTs[firstIdx] < cutoff1000)
            {
                firstIdx++;
            }
            if (copied - firstIdx < 3)
            {
                firstIdx = 0;
            }

            int windowCount = copied - firstIdx;
            if (windowCount < 3) return null;

            double totalDeltaMs = 0;
            int deltaCount = 0;
            for (int i = firstIdx + 1; i < copied; i++)
            {
                double dtMs = (_scratchTs[i] - _scratchTs[i - 1]) / QpcTicksPerMs;
                if (dtMs < 0.1 || dtMs > 2000.0) continue;
                _scratchDeltasMs[deltaCount++] = dtMs;
                totalDeltaMs += dtMs;
            }

            if (deltaCount < 2 || totalDeltaMs < 1.0) return null;

            double avgFtMs = totalDeltaMs / deltaCount;
            double fps = 1000.0 / avgFtMs;
            if (fps < 1.0 || fps > 2000.0) return null;

            Array.Sort(_scratchDeltasMs, 0, deltaCount);
            int p99Idx = Math.Min(deltaCount - 1, (int)Math.Floor((deltaCount - 1) * 0.99));
            double p99FtMs = _scratchDeltasMs[p99Idx];
            double low1PctFps = p99FtMs > 0.05 ? 1000.0 / p99FtMs : fps;

            return new RtssReading(
                processName,
                fps,
                avgFtMs,
                Source: "etw",
                Low1PctFps: low1PctFps);
        }
    }

    public void Stop()
    {
        if (!_isActive && _sessionHandle == 0 && _consumerHandle == InvalidProcessTraceHandle && _consumerThread == null)
        {
            return;
        }

        (ulong SessionHandle, ulong ConsumerHandle, Thread? Thread, IntPtr LoggerNamePtr) state;
        lock (_lifecycleLock)
        {
            state = DetachLocked();
        }
        CleanupDetached(state);
        ResetRing();
    }

    public void Dispose()
    {
        (ulong SessionHandle, ulong ConsumerHandle, Thread? Thread, IntPtr LoggerNamePtr) state;
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            state = DetachLocked();
        }
        CleanupDetached(state);
        ResetRing();
    }

    private void RunProcessTrace(ulong consumerHandle)
    {
        try
        {
            ulong[] handles = { consumerHandle };
            _ = ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Never allow native consumer thread errors to crash the desktop host
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (_consumerHandle == consumerHandle)
                {
                    _consumerHandle = InvalidProcessTraceHandle;
                    _isActive = false;
                }
            }
        }
    }

    private void OnEventRecord(ref EVENT_RECORD eventRecord)
    {
        try
        {
            uint pid = eventRecord.EventHeader.ProcessId;
            int targetPid = Volatile.Read(ref _targetPid);
            if (targetPid <= 0 || pid != (uint)targetPid) return;

            if (eventRecord.EventHeader.ProviderId != DxgiProviderGuid) return;

            ushort id = eventRecord.EventHeader.EventDescriptor.Id;
            if (id != EventIdPresentStart && id != EventIdPresentMpoStart) return;
            if (eventRecord.EventHeader.EventDescriptor.Opcode != OpcodeStart) return;

            long ts = eventRecord.EventHeader.TimeStamp;
            if (ts <= 0) return;

            lock (_ringLock)
            {
                if (_count > 0)
                {
                    long delta = ts - _lastAcceptedQpc;
                    if (delta >= 0 && delta < DedupTicks) return;
                    if (delta < 0 && -delta < DedupTicks) return;
                }

                _timestampsQpc[_writeIndex] = ts;
                _writeIndex = (_writeIndex + 1) & RingMask;
                if (_count < RingCapacity) _count++;
                if (ts > _lastAcceptedQpc) _lastAcceptedQpc = ts;
            }
        }
        catch
        {
            // Never let managed exceptions cross the native ETW callback boundary
        }
    }

    private void ResetRing()
    {
        lock (_ringLock)
        {
            _writeIndex = 0;
            _count = 0;
            _lastAcceptedQpc = 0;
        }
    }

    private (ulong SessionHandle, ulong ConsumerHandle, Thread? Thread, IntPtr LoggerNamePtr) DetachLocked()
    {
        _isActive = false;
        Volatile.Write(ref _targetPid, 0);

        ulong sessionHandle = _sessionHandle;
        _sessionHandle = 0;

        ulong consumerHandle = _consumerHandle;
        _consumerHandle = InvalidProcessTraceHandle;

        Thread? thread = _consumerThread;
        _consumerThread = null;

        IntPtr loggerNamePtr = _loggerNamePtr;
        _loggerNamePtr = IntPtr.Zero;

        return (sessionHandle, consumerHandle, thread, loggerNamePtr);
    }

    private static void CleanupDetached((ulong SessionHandle, ulong ConsumerHandle, Thread? Thread, IntPtr LoggerNamePtr) state)
    {
        if (state.SessionHandle != 0)
        {
            StopSessionHandle(state.SessionHandle);
        }

        if (state.ConsumerHandle != 0 && state.ConsumerHandle != InvalidProcessTraceHandle)
        {
            try { _ = CloseTrace(state.ConsumerHandle); } catch { }
        }

        bool threadExited = true;
        if (state.Thread != null && state.Thread != Thread.CurrentThread)
        {
            try { threadExited = state.Thread.Join(1000); } catch { threadExited = false; }
        }

        if (state.LoggerNamePtr != IntPtr.Zero && threadExited)
        {
            Marshal.FreeHGlobal(state.LoggerNamePtr);
        }
    }

    private static void StopSessionHandle(ulong sessionHandle)
    {
        int propsStructSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int totalSize = propsStructSize + 2048;
        IntPtr propsPtr = Marshal.AllocHGlobal(totalSize);
        try
        {
            InitializePropertiesBuffer(propsPtr, propsStructSize, totalSize);
            _ = ControlTraceW(sessionHandle, SessionName, propsPtr, EventTraceControlStop);
        }
        catch
        {
            // Best-effort cleanup
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }
    }

    private static void InitializePropertiesBuffer(IntPtr propsPtr, int propsStructSize, int totalSize)
    {
        ZeroMemoryManaged(propsPtr, totalSize);

        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER
            {
                BufferSize = (uint)totalSize,
                ClientContext = ClientContextQpc,
                Flags = WnodeFlagTracedGuid
            },
            BufferSize = 64,
            MinimumBuffers = 2,
            MaximumBuffers = 8,
            LogFileMode = EventTraceRealTimeMode,
            FlushTimer = 1,
            LogFileNameOffset = 0,
            LoggerNameOffset = (uint)propsStructSize
        };

        Marshal.StructureToPtr(props, propsPtr, fDeleteOld: false);

        IntPtr nameDst = IntPtr.Add(propsPtr, propsStructSize);
        char[] nameChars = SessionName.ToCharArray();
        Marshal.Copy(nameChars, 0, nameDst, nameChars.Length);
        Marshal.WriteInt16(nameDst, nameChars.Length * 2, 0);
    }

    private static void ZeroMemoryManaged(IntPtr ptr, int size)
    {
        for (int i = 0; i < size; i++)
        {
            Marshal.WriteByte(ptr, i, 0);
        }
    }

    // ─── Native ETW delegates & structs (exact x64 Windows SDK layouts) ─────

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallbackDelegate(ref EVENT_RECORD eventRecord);

    // wmistr.h: WNODE_HEADER (size = 0x30 / 48 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;        // 0x00
        public uint ProviderId;        // 0x04
        public ulong HistoricalContext;// 0x08 (union with Version/Linkage)
        public long TimeStamp;         // 0x10 (union with KernelHandle)
        public Guid Guid;              // 0x18
        public uint ClientContext;     // 0x28
        public uint Flags;             // 0x2C
    }

    // evntrace.h: EVENT_TRACE_PROPERTIES (size = 0x78 / 120 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;          // 0x00 (48)
        public uint BufferSize;             // 0x30
        public uint MinimumBuffers;         // 0x34
        public uint MaximumBuffers;         // 0x38
        public uint MaximumFileSize;        // 0x3C
        public uint LogFileMode;            // 0x40
        public uint FlushTimer;             // 0x44
        public uint EnableFlags;            // 0x48
        public int AgeLimit;                // 0x4C
        public uint NumberOfBuffers;        // 0x50
        public uint FreeBuffers;            // 0x54
        public uint EventsLost;             // 0x58
        public uint BuffersWritten;         // 0x5C
        public uint LogBuffersLost;         // 0x60
        public uint RealTimeBuffersLost;    // 0x64
        public IntPtr LoggerThreadId;       // 0x68
        public uint LogFileNameOffset;      // 0x70
        public uint LoggerNameOffset;       // 0x74
    }

    // evnttrace.h: EVENT_TRACE_HEADER (size = 0x30 / 48 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;            // 0x00
        public ushort FieldTypeFlags;  // 0x02
        public uint Version;           // 0x04
        public uint ThreadId;          // 0x08
        public uint ProcessId;         // 0x0C
        public long TimeStamp;         // 0x10
        public Guid Guid;              // 0x18
        public ulong ProcessorTime;    // 0x28
    }

    // evntrace.h: EVENT_TRACE (size = 0x58 / 88 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header; // 0x00 (48)
        public uint InstanceId;           // 0x30
        public uint ParentInstanceId;     // 0x34
        public Guid ParentGuid;           // 0x38
        public IntPtr MofData;            // 0x48
        public uint MofLength;            // 0x50
        public uint ClientContext;        // 0x54
    }

    // timezoneapi.h: TIME_ZONE_INFORMATION (size = 0xAC / 172 bytes, align = 4)
    [StructLayout(LayoutKind.Explicit, Size = 172)]
    private struct TIME_ZONE_INFORMATION
    {
        [FieldOffset(0)]
        public int Bias;
    }

    // evntrace.h: TRACE_LOGFILE_HEADER (x64 size = 0x118 / 280 bytes)
    [StructLayout(LayoutKind.Explicit, Size = 280)]
    private struct TRACE_LOGFILE_HEADER
    {
        [FieldOffset(0x00)] public uint BufferSize;
        [FieldOffset(0x04)] public uint Version;
        [FieldOffset(0x08)] public uint ProviderVersion;
        [FieldOffset(0x0C)] public uint NumberOfProcessors;
        [FieldOffset(0x10)] public long EndTime;
        [FieldOffset(0x18)] public uint TimerResolution;
        [FieldOffset(0x1C)] public uint MaximumFileSize;
        [FieldOffset(0x20)] public uint LogFileMode;
        [FieldOffset(0x24)] public uint BuffersWritten;
        [FieldOffset(0x28)] public Guid LogInstanceGuid;
        [FieldOffset(0x38)] public IntPtr LoggerName;
        [FieldOffset(0x40)] public IntPtr LogFileName;
        [FieldOffset(0x48)] public TIME_ZONE_INFORMATION TimeZone;
        [FieldOffset(0xF8)] public long BootTime;
        [FieldOffset(0x100)] public long PerfFreq;
        [FieldOffset(0x108)] public long StartTime;
        [FieldOffset(0x110)] public uint ReservedFlags;
        [FieldOffset(0x114)] public uint BuffersLost;
    }

    // evntrace.h: EVENT_TRACE_LOGFILEW (x64 size = 0x1C0 / 448 bytes)
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [FieldOffset(0x00)] public IntPtr LogFileName;
        [FieldOffset(0x08)] public IntPtr LoggerName;
        [FieldOffset(0x10)] public long CurrentTime;
        [FieldOffset(0x18)] public uint BuffersRead;
        [FieldOffset(0x1C)] public uint ProcessTraceMode;
        [FieldOffset(0x20)] public EVENT_TRACE CurrentEvent;
        [FieldOffset(0x78)] public TRACE_LOGFILE_HEADER LogfileHeader;
        [FieldOffset(0x190)] public IntPtr BufferCallback;
        [FieldOffset(0x198)] public uint BufferSize;
        [FieldOffset(0x19C)] public uint Filled;
        [FieldOffset(0x1A0)] public uint EventsLost;
        [FieldOffset(0x1A8)] public IntPtr EventRecordCallback;
        [FieldOffset(0x1B0)] public uint IsKernelTrace;
        [FieldOffset(0x1B8)] public IntPtr Context;
    }

    // evntprov.h: EVENT_DESCRIPTOR (size = 0x10 / 16 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;       // 0x00
        public byte Version;    // 0x02
        public byte Channel;    // 0x03
        public byte Level;      // 0x04
        public byte Opcode;     // 0x05
        public ushort Task;     // 0x06
        public ulong Keyword;   // 0x08
    }

    // evntcons.h: EVENT_HEADER (size = 0x50 / 80 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;                      // 0x00
        public ushort HeaderType;                // 0x02
        public ushort Flags;                     // 0x04
        public ushort EventProperty;             // 0x06
        public uint ThreadId;                    // 0x08
        public uint ProcessId;                   // 0x0C
        public long TimeStamp;                   // 0x10
        public Guid ProviderId;                  // 0x18
        public EVENT_DESCRIPTOR EventDescriptor; // 0x28
        public ulong ProcessorTime;              // 0x38
        public Guid ActivityId;                  // 0x40
    }

    // evntrace.h: ETW_BUFFER_CONTEXT (size = 0x04 / 4 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber; // 0x00
        public byte Alignment;       // 0x01
        public ushort LoggerId;      // 0x02
    }

    // evntcons.h: EVENT_RECORD (x64 size = 0x70 / 112 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;          // 0x00 (80)
        public ETW_BUFFER_CONTEXT BufferContext;  // 0x50 (4)
        public ushort ExtendedDataCount;          // 0x54
        public ushort UserDataLength;             // 0x56
        public IntPtr ExtendedData;               // 0x58
        public IntPtr UserData;                   // 0x60
        public IntPtr UserContext;                // 0x68
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint StartTraceW(
        out ulong traceHandle,
        string instanceName,
        IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ControlTraceW(
        ulong traceHandle,
        string? instanceName,
        IntPtr properties,
        uint controlCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(
        ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint ProcessTrace(
        [In] ulong[] handleArray,
        uint handleCount,
        IntPtr startTime,
        IntPtr endTime);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint CloseTrace(
        ulong traceHandle);
}
