// MultiHeadphone - Windows Core Audio / WASAPI COM interop.
// Zero external dependencies; uses standard Windows WASAPI APIs directly.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MultiHeadphone
{
    internal enum EDataFlow { Render = 0, Capture = 1, All = 2 }
    internal enum ERole { Console = 0, Multimedia = 1, Communications = 2 }
    internal enum AudioClientShareMode { Shared = 0, Exclusive = 1 }

    [Flags]
    internal enum AudioClientStreamFlags : uint
    {
        None = 0,
        Loopback = 0x00020000,
        EventCallback = 0x00040000,
        AutoConvertPcm = 0x80000000,
        SrcDefaultQuality = 0x08000000
    }

    [Flags]
    internal enum AudioClientBufferFlags : uint
    {
        None = 0,
        DataDiscontinuity = 0x1,
        Silent = 0x2,
        TimestampError = 0x4
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
        public PropertyKey(string guid, int pid) { FormatId = new Guid(guid); PropertyId = pid; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort CbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    internal static class AudioGuids
    {
        public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        public static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        public static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
        public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int RegisterDuckNotification(string sessionId, IntPtr duckNotification);
        [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionCount, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid overrideVal, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2
    {
        // IAudioSessionControl methods
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid overrideVal, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        // IAudioSessionControl2 methods
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    // Windows 10 20348+ / Windows 11 Process Loopback activation (capture a single app!)
    internal enum AudioClientActivationType { Default = 0, ProcessLoopback = 1 }
    internal enum ProcessLoopbackMode { IncludeTargetProcessTree = 0, ExcludeTargetProcessTree = 1 }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public ProcessLoopbackMode ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioClientActivationParams
    {
        public AudioClientActivationType ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct BlobPropVariant
    {
        [FieldOffset(0)] public ushort VarType; // VT_BLOB = 65
        [FieldOffset(8)] public uint CbSize;
        [FieldOffset(16)] public IntPtr PBlobData;
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    internal sealed class SilencedSession
    {
        public ISimpleAudioVolume Volume;
        public bool WasMuted;
    }

    internal sealed class AudioAppInfo
    {
        public uint ProcessId;
        public string DisplayName;
        public override string ToString() { return DisplayName; }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    internal class PolicyConfigClientComObject { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, IntPtr defaultPeriod, IntPtr minPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(
            AudioClientShareMode shareMode,
            AudioClientStreamFlags streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long hnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr pClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioClientProperties
    {
        public uint cbSize;
        [MarshalAs(UnmanagedType.Bool)] public bool bIsOffload;
        public int eCategory;
        public int Options;
    }

    [ComImport, Guid("726778CD-F60A-4eda-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient2
    {
        [PreserveSig] int Initialize(
            AudioClientShareMode shareMode,
            AudioClientStreamFlags streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long hnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr pClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        [PreserveSig] int IsOffloadCapable(int category, [MarshalAs(UnmanagedType.Bool)] out bool pbOffloadCapable);
        [PreserveSig] int SetClientProperties(ref AudioClientProperties pProperties);
        [PreserveSig] int GetBufferSizeLimits(IntPtr pFormat, [MarshalAs(UnmanagedType.Bool)] bool bEventDriven, out long phnsMinBufferDuration, out long phnsMaxBufferDuration);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, AudioClientBufferFlags dwFlags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint numFramesToRead, out AudioClientBufferFlags dwFlags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDB, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channelNumber, float levelDB, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channelNumber, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channelNumber, out float levelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channelNumber, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    internal sealed class AudioDeviceInfo
    {
        public string Id;
        public string Name;
        public string Description;
        public string InterfaceName;
        public string EnumeratorName;
        public EDataFlow Flow;
        public bool IsDefault;

        public bool IsBluetooth
        {
            get
            {
                if (!string.IsNullOrEmpty(EnumeratorName) &&
                    EnumeratorName.IndexOf("BTH", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                string combined = (Name ?? "") + " " + (InterfaceName ?? "") + " " + (Description ?? "");
                if (combined.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (combined.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            }
        }

        public bool IsVirtualCable
        {
            get
            {
                if (InterfaceName != null && InterfaceName.IndexOf("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (Description != null && Description.StartsWith("CABLE In", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        public bool IsPrimaryVirtualCable
        {
            get
            {
                if (!IsVirtualCable) return false;
                if (Description != null && Description.IndexOf("16ch", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                return true;
            }
        }

        public override string ToString() { return Name ?? Id; }
    }

    internal static class AudioDevices
    {
        public const int StateActive = 0x1;
        public const int CLSCTX_ALL = 23;
        const int STGM_READ = 0;
        const int STGM_READWRITE = 2;
        const ushort VT_LPWSTR = 31;
        static readonly PropertyKey PKEY_Device_FriendlyName = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
        static readonly PropertyKey PKEY_Device_DeviceDesc = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
        static readonly PropertyKey PKEY_Device_EnumeratorName = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 24);
        static readonly PropertyKey PKEY_DeviceInterface_FriendlyName = new PropertyKey("026e516e-b814-414b-83cd-856d6fef4822", 2);

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pv);

        [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            ref Guid riid,
            ref BlobPropVariant activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
        {
            public readonly System.Threading.ManualResetEvent Done = new System.Threading.ManualResetEvent(false);
            public int ResultHr = -1;
            public object ActivatedObj;

            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
            {
                try { op.GetActivateResult(out ResultHr, out ActivatedObj); }
                catch { ResultHr = -1; }
                Done.Set();
                return 0;
            }
        }

        /// <summary>Activates a Windows 10/11 Process Loopback IAudioClient targeting a specific app PID.</summary>
        public static IAudioClient ActivateProcessLoopbackClient(uint targetPid)
        {
            AudioClientActivationParams p = new AudioClientActivationParams();
            p.ActivationType = AudioClientActivationType.ProcessLoopback;
            p.ProcessLoopbackParams.TargetProcessId = targetPid;
            p.ProcessLoopbackParams.ProcessLoopbackMode = ProcessLoopbackMode.IncludeTargetProcessTree;

            IntPtr mem = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(AudioClientActivationParams)));
            try
            {
                Marshal.StructureToPtr(p, mem, false);
                BlobPropVariant pv = new BlobPropVariant();
                pv.VarType = 65; // VT_BLOB
                pv.CbSize = (uint)Marshal.SizeOf(typeof(AudioClientActivationParams));
                pv.PBlobData = mem;

                Guid iid = AudioGuids.IID_IAudioClient;
                ActivationHandler handler = new ActivationHandler();
                IActivateAudioInterfaceAsyncOperation op;
                int hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, ref pv, handler, out op);
                if (hr != 0) return null;
                if (!handler.Done.WaitOne(2000)) return null;
                if (handler.ResultHr != 0) return null;
                return handler.ActivatedObj as IAudioClient;
            }
            catch { return null; }
            finally { Marshal.FreeHGlobal(mem); }
        }

        /// <summary>Temporarily mutes all OTHER apps' audio sessions so Sync Audio measures in silence (never mutes taskbar speaker).</summary>
        public static List<SilencedSession> SilenceOtherAppSessions()
        {
            List<SilencedSession> muted = new List<SilencedSession>();
            uint selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection col = null;
            try
            {
                en = CreateEnumerator();
                if (en.EnumAudioEndpoints(EDataFlow.Render, StateActive, out col) != 0 || col == null) return muted;
                int devCount;
                if (col.GetCount(out devCount) != 0) return muted;
                Guid ctx = Guid.Empty;
                for (int d = 0; d < devCount; d++)
                {
                    IMMDevice dev;
                    if (col.Item(d, out dev) != 0 || dev == null) continue;
                    IAudioSessionManager2 mgr = null;
                    IAudioSessionEnumerator sEnum = null;
                    try
                    {
                        Guid iid = AudioGuids.IID_IAudioSessionManager2;
                        object obj;
                        if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) continue;
                        mgr = (IAudioSessionManager2)obj;
                        if (mgr.GetSessionEnumerator(out sEnum) != 0 || sEnum == null) continue;
                        int sCount;
                        if (sEnum.GetCount(out sCount) != 0) continue;
                        for (int s = 0; s < sCount; s++)
                        {
                            IAudioSessionControl ctrl;
                            if (sEnum.GetSession(s, out ctrl) != 0 || ctrl == null) continue;
                            try
                            {
                                IAudioSessionControl2 c2 = ctrl as IAudioSessionControl2;
                                uint pid = 0;
                                if (c2 != null) c2.GetProcessId(out pid);
                                if (pid == selfPid) continue;
                                ISimpleAudioVolume vol = ctrl as ISimpleAudioVolume;
                                if (vol == null) continue;
                                bool wasMuted;
                                if (vol.GetMute(out wasMuted) == 0 && !wasMuted)
                                {
                                    vol.SetMute(true, ref ctx);
                                    muted.Add(new SilencedSession { Volume = vol, WasMuted = false });
                                    ctrl = null; // keep COM reference alive until RestoreSilencedSessions
                                }
                            }
                            finally { if (ctrl != null) Marshal.ReleaseComObject(ctrl); }
                        }
                    }
                    finally
                    {
                        if (sEnum != null) Marshal.ReleaseComObject(sEnum);
                        if (mgr != null) Marshal.ReleaseComObject(mgr);
                        Marshal.ReleaseComObject(dev);
                    }
                }
            }
            catch { }
            finally
            {
                if (col != null) Marshal.ReleaseComObject(col);
                if (en != null) Marshal.ReleaseComObject(en);
            }
            return muted;
        }

        /// <summary>Safety recovery: unmutes all app sessions on active render devices in case an earlier sync was interrupted.</summary>
        public static void UnmuteAllAppSessions()
        {
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection col = null;
            try
            {
                en = CreateEnumerator();
                if (en.EnumAudioEndpoints(EDataFlow.Render, StateActive, out col) != 0 || col == null) return;
                int devCount;
                if (col.GetCount(out devCount) != 0) return;
                Guid ctx = Guid.Empty;
                for (int d = 0; d < devCount; d++)
                {
                    IMMDevice dev;
                    if (col.Item(d, out dev) != 0 || dev == null) continue;
                    IAudioSessionManager2 mgr = null;
                    IAudioSessionEnumerator sEnum = null;
                    try
                    {
                        Guid iid = AudioGuids.IID_IAudioSessionManager2;
                        object obj;
                        if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) continue;
                        mgr = (IAudioSessionManager2)obj;
                        if (mgr.GetSessionEnumerator(out sEnum) != 0 || sEnum == null) continue;
                        int sCount;
                        if (sEnum.GetCount(out sCount) != 0) continue;
                        for (int s = 0; s < sCount; s++)
                        {
                            IAudioSessionControl ctrl;
                            if (sEnum.GetSession(s, out ctrl) != 0 || ctrl == null) continue;
                            try
                            {
                                ISimpleAudioVolume vol = ctrl as ISimpleAudioVolume;
                                if (vol != null) vol.SetMute(false, ref ctx);
                            }
                            finally { Marshal.ReleaseComObject(ctrl); }
                        }
                    }
                    finally
                    {
                        if (sEnum != null) Marshal.ReleaseComObject(sEnum);
                        if (mgr != null) Marshal.ReleaseComObject(mgr);
                        Marshal.ReleaseComObject(dev);
                    }
                }
            }
            catch { }
            finally
            {
                if (col != null) Marshal.ReleaseComObject(col);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        public static void RestoreSilencedSessions(List<SilencedSession> sessions)
        {
            if (sessions == null) return;
            Guid ctx = Guid.Empty;
            foreach (SilencedSession s in sessions)
            {
                try
                {
                    if (s.Volume != null)
                    {
                        s.Volume.SetMute(s.WasMuted, ref ctx);
                        Marshal.ReleaseComObject(s.Volume);
                    }
                }
                catch { }
            }
            sessions.Clear();
        }

        /// <summary>Lists apps currently having audio sessions on active render devices (or all windowed apps if includeAll).</summary>
        public static List<AudioAppInfo> ListAudioApps(bool includeAll)
        {
            List<AudioAppInfo> apps = new List<AudioAppInfo>();
            HashSet<uint> seenPids = new HashSet<uint>();
            uint selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            seenPids.Add(selfPid);
            seenPids.Add(0);

            // 1. Active WASAPI audio sessions across active render devices
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection col = null;
            try
            {
                en = CreateEnumerator();
                if (en.EnumAudioEndpoints(EDataFlow.Render, StateActive, out col) == 0 && col != null)
                {
                    int devCount;
                    if (col.GetCount(out devCount) == 0)
                    {
                        for (int d = 0; d < devCount; d++)
                        {
                            IMMDevice dev;
                            if (col.Item(d, out dev) != 0 || dev == null) continue;
                            IAudioSessionManager2 mgr = null;
                            IAudioSessionEnumerator sEnum = null;
                            try
                            {
                                Guid iid = AudioGuids.IID_IAudioSessionManager2;
                                object obj;
                                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) continue;
                                mgr = (IAudioSessionManager2)obj;
                                if (mgr.GetSessionEnumerator(out sEnum) != 0 || sEnum == null) continue;
                                int sCount;
                                if (sEnum.GetCount(out sCount) != 0) continue;
                                for (int s = 0; s < sCount; s++)
                                {
                                    IAudioSessionControl ctrl;
                                    if (sEnum.GetSession(s, out ctrl) != 0 || ctrl == null) continue;
                                    try
                                    {
                                        IAudioSessionControl2 c2 = ctrl as IAudioSessionControl2;
                                        if (c2 == null) continue;
                                        if (c2.IsSystemSoundsSession() == 0) continue;
                                        uint pid;
                                        if (c2.GetProcessId(out pid) != 0 || !seenPids.Add(pid)) continue;
                                        string name = GetFriendlyProcessName(pid);
                                        if (!string.IsNullOrEmpty(name))
                                            apps.Add(new AudioAppInfo { ProcessId = pid, DisplayName = name });
                                    }
                                    finally { Marshal.ReleaseComObject(ctrl); }
                                }
                            }
                            finally
                            {
                                if (sEnum != null) Marshal.ReleaseComObject(sEnum);
                                if (mgr != null) Marshal.ReleaseComObject(mgr);
                                Marshal.ReleaseComObject(dev);
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (col != null) Marshal.ReleaseComObject(col);
                if (en != null) Marshal.ReleaseComObject(en);
            }

            // 2. If "Show all" is checked, also include running windowed apps
            if (includeAll)
            {
                try
                {
                    foreach (System.Diagnostics.Process proc in System.Diagnostics.Process.GetProcesses())
                    {
                        try
                        {
                            uint pid = (uint)proc.Id;
                            if (proc.MainWindowHandle == IntPtr.Zero || string.IsNullOrEmpty(proc.MainWindowTitle)) continue;
                            if (!seenPids.Add(pid)) continue;
                            string name = GetFriendlyProcessName(pid);
                            if (!string.IsNullOrEmpty(name))
                                apps.Add(new AudioAppInfo { ProcessId = pid, DisplayName = name });
                        }
                        catch { }
                        finally { proc.Dispose(); }
                    }
                }
                catch { }
            }

            apps.Sort(delegate(AudioAppInfo a, AudioAppInfo b) { return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase); });
            return apps;
        }

        static string GetFriendlyProcessName(uint pid)
        {
            try
            {
                using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById((int)pid))
                {
                    try
                    {
                        string desc = p.MainModule != null ? p.MainModule.FileVersionInfo.FileDescription : null;
                        if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
                    }
                    catch { }
                    return p.ProcessName;
                }
            }
            catch { return null; }
        }

        public static IMMDeviceEnumerator CreateEnumerator()
        {
            return (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
        }

        /// <summary>Gets the master volume (0..100, or 0 if muted) of the given or default render device.</summary>
        public static int GetMasterVolumePercent(string deviceId)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioEndpointVolume epVol = null;
            try
            {
                if (string.IsNullOrEmpty(deviceId)) deviceId = GetDefaultDeviceId(EDataFlow.Render);
                if (string.IsNullOrEmpty(deviceId)) return 100;
                en = CreateEnumerator();
                if (en.GetDevice(deviceId, out dev) != 0 || dev == null) return 100;
                Guid iid = AudioGuids.IID_IAudioEndpointVolume;
                object obj;
                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) return 100;
                epVol = (IAudioEndpointVolume)obj;
                bool muted = false;
                float level = 1.0f;
                epVol.GetMute(out muted);
                epVol.GetMasterVolumeLevelScalar(out level);
                if (muted) return 0;
                return Math.Max(0, Math.Min(100, (int)Math.Round(level * 100.0)));
            }
            catch { return 100; }
            finally
            {
                if (epVol != null) Marshal.ReleaseComObject(epVol);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        /// <summary>Sets the master volume (0..100) of the given or default render device.</summary>
        public static void SetMasterVolumePercent(string deviceId, int percent)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioEndpointVolume epVol = null;
            try
            {
                if (string.IsNullOrEmpty(deviceId)) deviceId = GetDefaultDeviceId(EDataFlow.Render);
                if (string.IsNullOrEmpty(deviceId)) return;
                en = CreateEnumerator();
                if (en.GetDevice(deviceId, out dev) != 0 || dev == null) return;
                Guid iid = AudioGuids.IID_IAudioEndpointVolume;
                object obj;
                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) return;
                epVol = (IAudioEndpointVolume)obj;
                int clamped = Math.Max(0, Math.Min(100, percent));
                Guid ctx = Guid.Empty;
                epVol.SetMasterVolumeLevelScalar(clamped / 100f, ref ctx);
                if (clamped > 0) epVol.SetMute(false, ref ctx);
            }
            catch { }
            finally
            {
                if (epVol != null) Marshal.ReleaseComObject(epVol);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        public static string GetDefaultDeviceId(EDataFlow flow)
        {
            IMMDeviceEnumerator en = CreateEnumerator();
            try
            {
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(flow, ERole.Multimedia, out dev) != 0 || dev == null) return null;
                try
                {
                    string id;
                    return dev.GetId(out id) == 0 ? id : null;
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            finally { Marshal.ReleaseComObject(en); }
        }

        public static void SetDefaultRenderDevice(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            IPolicyConfig pc = (IPolicyConfig)(new PolicyConfigClientComObject());
            try
            {
                pc.SetDefaultEndpoint(id, ERole.Console);
                pc.SetDefaultEndpoint(id, ERole.Multimedia);
            }
            finally { Marshal.ReleaseComObject(pc); }
        }

        public static void SetEndpointVisibility(string id, bool visible)
        {
            if (string.IsNullOrEmpty(id)) return;
            IPolicyConfig pc = (IPolicyConfig)(new PolicyConfigClientComObject());
            try
            {
                pc.SetEndpointVisibility(id, visible ? 1 : 0);
            }
            finally { Marshal.ReleaseComObject(pc); }
        }

        public static int RenameDevice(string id, string newName)
        {
            IMMDeviceEnumerator en = CreateEnumerator();
            try
            {
                IMMDevice dev;
                int hr = en.GetDevice(id, out dev);
                if (hr != 0 || dev == null) return hr;
                try
                {
                    IPropertyStore store;
                    hr = dev.OpenPropertyStore(STGM_READWRITE, out store);
                    if (hr != 0 || store == null) return hr;
                    try
                    {
                        PropVariant pv = new PropVariant();
                        pv.VarType = VT_LPWSTR;
                        pv.Pointer = Marshal.StringToCoTaskMemUni(newName);
                        PropertyKey key = PKEY_Device_DeviceDesc;
                        hr = store.SetValue(ref key, ref pv);
                        if (hr == 0) hr = store.Commit();
                        PropVariantClear(ref pv);
                        return hr;
                    }
                    finally { Marshal.ReleaseComObject(store); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            finally { Marshal.ReleaseComObject(en); }
        }

        /// <summary>Finds the primary VB-Audio Virtual Cable render endpoint (renamed to MultiHeadphone).</summary>
        public static AudioDeviceInfo FindVirtualSpeaker(List<AudioDeviceInfo> list)
        {
            if (list == null) list = ListDevices(EDataFlow.Render);
            foreach (AudioDeviceInfo d in list)
                if (d.IsPrimaryVirtualCable) return d;
            foreach (AudioDeviceInfo d in list)
                if (d.IsVirtualCable) return d;
            return null;
        }

        /// <summary>(Admin) Renames primary VB-Cable render endpoint to "MultiHeadphone", hides extra 16ch & capture endpoints, and restores real mic.</summary>
        public static int SetupVirtualSpeakerName()
        {
            // Restore real microphone if Windows switched default Capture to VB-Cable, and hide VB-Cable capture endpoint
            try
            {
                List<AudioDeviceInfo> caps = ListDevices(EDataFlow.Capture);
                string defCap = GetDefaultDeviceId(EDataFlow.Capture);
                bool defIsVb = false;
                string realMicId = null;
                foreach (AudioDeviceInfo c in caps)
                {
                    if (c.IsVirtualCable)
                    {
                        if (string.Equals(c.Id, defCap, StringComparison.OrdinalIgnoreCase)) defIsVb = true;
                    }
                    else if (realMicId == null)
                    {
                        realMicId = c.Id;
                    }
                }
                if (defIsVb && !string.IsNullOrEmpty(realMicId))
                    SetDefaultRenderDevice(realMicId);
                foreach (AudioDeviceInfo c in caps)
                    if (c.IsVirtualCable) { try { SetEndpointVisibility(c.Id, false); } catch { } }
            }
            catch { }

            List<AudioDeviceInfo> list = ListDevices(EDataFlow.Render);
            AudioDeviceInfo primary = null;
            foreach (AudioDeviceInfo d in list)
            {
                if (!d.IsVirtualCable) continue;
                if (d.IsPrimaryVirtualCable)
                {
                    primary = d;
                }
                else
                {
                    // Hide the extra "CABLE In 16ch" endpoint so only ONE clean "MultiHeadphone" appears in taskbar
                    try { SetEndpointVisibility(d.Id, false); } catch { }
                }
            }
            if (primary == null) return 4;
            return RenameDevice(primary.Id, "MultiHeadphone");
        }

        public static List<AudioDeviceInfo> ListDevices(EDataFlow flow)
        {
            List<AudioDeviceInfo> result = new List<AudioDeviceInfo>();
            string defId = GetDefaultDeviceId(flow);
            IMMDeviceEnumerator en = CreateEnumerator();
            IMMDeviceCollection col = null;
            try
            {
                if (en.EnumAudioEndpoints(flow, StateActive, out col) != 0 || col == null) return result;
                int count;
                if (col.GetCount(out count) != 0) return result;
                for (int i = 0; i < count; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    try
                    {
                        string id;
                        if (dev.GetId(out id) != 0 || string.IsNullOrEmpty(id)) continue;
                        string name, desc, iface, enumerator;
                        ReadProperties(dev, out name, out desc, out iface, out enumerator);
                        result.Add(new AudioDeviceInfo
                        {
                            Id = id,
                            Name = string.IsNullOrEmpty(name) ? (desc ?? id) : name,
                            Description = desc,
                            InterfaceName = iface,
                            EnumeratorName = enumerator,
                            Flow = flow,
                            IsDefault = string.Equals(id, defId, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            finally
            {
                if (col != null) Marshal.ReleaseComObject(col);
                Marshal.ReleaseComObject(en);
            }
            return result;
        }

        static void ReadProperties(IMMDevice dev, out string friendly, out string desc, out string iface, out string enumerator)
        {
            friendly = null; desc = null; iface = null; enumerator = null;
            IPropertyStore store;
            if (dev.OpenPropertyStore(STGM_READ, out store) != 0 || store == null) return;
            try
            {
                friendly = GetProp(store, PKEY_Device_FriendlyName);
                desc = GetProp(store, PKEY_Device_DeviceDesc);
                iface = GetProp(store, PKEY_DeviceInterface_FriendlyName);
                enumerator = GetProp(store, PKEY_Device_EnumeratorName);
            }
            finally { Marshal.ReleaseComObject(store); }
        }

        static string GetProp(IPropertyStore store, PropertyKey key)
        {
            PropVariant pv;
            if (store.GetValue(ref key, out pv) != 0) return null;
            try
            {
                if (pv.VarType == VT_LPWSTR && pv.Pointer != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.Pointer);
                return null;
            }
            finally { PropVariantClear(ref pv); }
        }

        public static bool IsFloatFormat(IntPtr fmtPtr)
        {
            WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmtPtr, typeof(WaveFormatEx));
            if (wf.FormatTag == 3) return true; // WAVE_FORMAT_IEEE_FLOAT
            if (wf.FormatTag == 0xFFFE && wf.CbSize >= 22)
            {
                WaveFormatExtensible wfe = (WaveFormatExtensible)Marshal.PtrToStructure(fmtPtr, typeof(WaveFormatExtensible));
                return wfe.SubFormat == AudioGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            }
            return false;
        }
    }
}
