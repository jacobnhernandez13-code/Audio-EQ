using System;
using System.Runtime.InteropServices;

namespace AudioBalance.Engine.Interop;

// ---------------------------------------------------------------------------
// Core Audio (MMDevice API) COM declarations.
//
// Everything here is hand-declared rather than taken from a NuGet wrapper. The
// reason: we need IAudioClient anyway for process loopback capture, which no
// wrapper exposes, and mixing a wrapper's COM objects with our own raw ones for
// the same underlying interfaces invites subtle lifetime bugs. One consistent
// layer, no package version surprises.
//
// PreserveSig is used on methods where a non-S_OK HRESULT is a normal outcome
// we want to branch on (buffer empty, device gone). Everywhere else the default
// throw-on-failure behaviour is what we want.
// ---------------------------------------------------------------------------

internal static class ComGuids
{
    public const string IMMDeviceEnumerator = "A95664D2-9614-4F35-A746-DE8DB63617E6";
    public const string MMDeviceEnumeratorClass = "BCDE0395-E52F-467C-8E3D-C4579291692E";
    public const string IMMDevice = "D666063F-1587-4E43-81F1-B948E807363F";
    public const string IMMDeviceCollection = "0BD7A1BE-7A1A-44DB-8397-CC5392387B5E";
    public const string IMMNotificationClient = "7991EEC9-7E89-4D85-8390-6C703CEC60C0";
    public const string IPropertyStore = "886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99";

    public const string IAudioClient = "1CB9AD4C-DBFA-4C32-B178-C2F568A703B2";
    public const string IAudioRenderClient = "F294ACFC-3146-4483-A7BF-ADDCA7C260E2";
    public const string IAudioCaptureClient = "C8ADBD64-E71E-48A0-A4DE-185C395CD317";

    public const string IAudioSessionManager2 = "77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F";
    public const string IAudioSessionEnumerator = "E2F5BB11-0570-40CA-ACDD-3AA01277DEE8";
    public const string IAudioSessionControl = "F4B1A599-7266-4319-A8CA-E70ACB11E8CD";
    public const string IAudioSessionControl2 = "BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D";
    public const string ISimpleAudioVolume = "87CE5498-68D6-44E5-9215-6DA47EF883D8";
    public const string IAudioMeterInformation = "C02216F6-8C67-4B5B-9D00-D008E73E0064";

    public const string IActivateAudioInterfaceCompletionHandler = "41D949AB-9862-444A-80F6-C261334DA5EB";
    public const string IActivateAudioInterfaceAsyncOperation = "72A22D78-CDE4-431D-B8CC-843A71199B6D";
    public const string IAgileObject = "94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90";
}

internal enum DataFlow { Render = 0, Capture = 1, All = 2 }

internal enum Role { Console = 0, Multimedia = 1, Communications = 2 }

[Flags]
internal enum DeviceState : uint
{
    Active = 0x1,
    Disabled = 0x2,
    NotPresent = 0x4,
    Unplugged = 0x8,
    All = 0xF
}

internal enum AudioClientShareMode { Shared = 0, Exclusive = 1 }

[Flags]
internal enum AudioClientStreamFlags : uint
{
    None = 0,
    CrossProcess = 0x00010000,
    Loopback = 0x00020000,
    EventCallback = 0x00040000,
    NoPersist = 0x00080000,
    AutoConvertPcm = 0x80000000,
    SrcDefaultQuality = 0x08000000
}

[Flags]
internal enum AudioClientBufferFlags
{
    None = 0,
    DataDiscontinuity = 0x1,
    Silent = 0x2,
    TimestampError = 0x4
}

internal static class HResults
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;
    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    public const int AUDCLNT_E_RESOURCES_INVALIDATED = unchecked((int)0x88890026);
    public const int AUDCLNT_E_DEVICE_IN_USE = unchecked((int)0x8889000A);
    public const int AUDCLNT_E_UNSUPPORTED_FORMAT = unchecked((int)0x88890008);

    /// <summary>True for the family of errors that mean "this endpoint is gone, rebuild".</summary>
    public static bool IsDeviceLost(int hr) =>
        hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_RESOURCES_INVALIDATED;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct PropertyKey
{
    public Guid FormatId;
    public int PropertyId;

    public PropertyKey(Guid formatId, int propertyId)
    {
        FormatId = formatId;
        PropertyId = propertyId;
    }

    public static readonly PropertyKey DeviceFriendlyName =
        new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    public ushort vt;
    public ushort wReserved1;
    public ushort wReserved2;
    public ushort wReserved3;
    public IntPtr p;      // pointer-sized payload (or blob size + pointer, see below)
    public IntPtr p2;

    public const ushort VT_EMPTY = 0;
    public const ushort VT_LPWSTR = 31;
    public const ushort VT_BLOB = 65;

    public string? AsString() => vt == VT_LPWSTR ? Marshal.PtrToStringUni(p) : null;
}

[ComImport, Guid(ComGuids.MMDeviceEnumeratorClass)]
internal class MMDeviceEnumeratorComObject { }

[ComImport, Guid(ComGuids.IMMDeviceEnumerator), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    int EnumAudioEndpoints(DataFlow dataFlow, DeviceState stateMask, out IMMDeviceCollection devices);
    int GetDefaultAudioEndpoint(DataFlow dataFlow, Role role, out IMMDevice endpoint);
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    int RegisterEndpointNotificationCallback(IMMNotificationClient client);
    int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
}

[ComImport, Guid(ComGuids.IMMDeviceCollection), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    int GetCount(out int count);
    int Item(int index, out IMMDevice device);
}

[ComImport, Guid(ComGuids.IMMDevice), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    int OpenPropertyStore(uint access, out IPropertyStore properties);
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    int GetState(out DeviceState state);
}

[ComImport, Guid(ComGuids.IPropertyStore), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    int GetCount(out int count);
    int GetAt(int index, out PropertyKey key);
    int GetValue(ref PropertyKey key, out PropVariant value);
    int SetValue(ref PropertyKey key, ref PropVariant value);
    int Commit();
}

[ComImport, Guid(ComGuids.IMMNotificationClient), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMNotificationClient
{
    void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, DeviceState newState);
    void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
    void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
    void OnDefaultDeviceChanged(DataFlow flow, Role role, [MarshalAs(UnmanagedType.LPWStr)] string defaultDeviceId);
    void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
}

[ComImport, Guid(ComGuids.IAudioClient), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig]
    int Initialize(AudioClientShareMode shareMode, AudioClientStreamFlags streamFlags,
        long hnsBufferDuration, long hnsPeriodicity, IntPtr format, IntPtr audioSessionGuid);

    [PreserveSig] int GetBufferSize(out int bufferFrameCount);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out int paddingFrames);
    [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, IntPtr format, out IntPtr closestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
}

[ComImport, Guid(ComGuids.IAudioRenderClient), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(int frameCount, out IntPtr buffer);
    [PreserveSig] int ReleaseBuffer(int frameCount, AudioClientBufferFlags flags);
}

[ComImport, Guid(ComGuids.IAudioCaptureClient), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out IntPtr buffer, out int frameCount, out AudioClientBufferFlags flags,
        out long devicePosition, out long qpcPosition);

    [PreserveSig] int ReleaseBuffer(int frameCount);
    [PreserveSig] int GetNextPacketSize(out int frameCount);
}

[ComImport, Guid(ComGuids.IAudioSessionManager2), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    // IAudioSessionManager (base) - declared to keep the vtable aligned.
    int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IAudioSessionControl session);
    int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out ISimpleAudioVolume volume);
    // IAudioSessionManager2
    int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
    int RegisterSessionNotification(IntPtr notification);
    int UnregisterSessionNotification(IntPtr notification);
    int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
    int UnregisterDuckNotification(IntPtr notification);
}

[ComImport, Guid(ComGuids.IAudioSessionEnumerator), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    int GetCount(out int count);
    int GetSession(int index, out IAudioSessionControl session);
}

[ComImport, Guid(ComGuids.IAudioSessionControl), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl
{
    int GetState(out int state);
    int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eventContext);
    int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr eventContext);
    int GetGroupingParam(out Guid groupingParam);
    int SetGroupingParam(ref Guid groupingParam, IntPtr eventContext);
    int RegisterAudioSessionNotification(IntPtr newNotifications);
    int UnregisterAudioSessionNotification(IntPtr newNotifications);
}

[ComImport, Guid(ComGuids.IAudioSessionControl2), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    // IAudioSessionControl
    int GetState(out int state);
    int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eventContext);
    int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr eventContext);
    int GetGroupingParam(out Guid groupingParam);
    int SetGroupingParam(ref Guid groupingParam, IntPtr eventContext);
    int RegisterAudioSessionNotification(IntPtr newNotifications);
    int UnregisterAudioSessionNotification(IntPtr newNotifications);
    // IAudioSessionControl2
    int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetProcessId(out int processId);
    [PreserveSig] int IsSystemSoundsSession();
    int SetDuckingPreference(bool optOut);
}

[ComImport, Guid(ComGuids.ISimpleAudioVolume), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, IntPtr eventContext);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute(bool mute, IntPtr eventContext);
    [PreserveSig] int GetMute(out bool mute);
}

[ComImport, Guid(ComGuids.IAudioMeterInformation), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak);
    [PreserveSig] int GetMeteringChannelCount(out int channels);
    [PreserveSig] int GetChannelsPeakValues(int channelCount, [Out] float[] peaks);
    [PreserveSig] int QueryHardwareSupport(out int response);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    int RegisterControlChangeNotify(IntPtr notify);
    int UnregisterControlChangeNotify(IntPtr notify);
    int GetChannelCount(out int count);
    [PreserveSig] int SetMasterVolumeLevel(float levelDb, IntPtr eventContext);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr eventContext);
    [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
}

internal static class NativeMethods
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags,
        [Out] System.Text.StringBuilder exeName, ref int size);

    /// <summary>
    /// Enough access to ask a process its name, and nothing more.
    ///
    /// This is the whole point: PROCESS_QUERY_LIMITED_INFORMATION is granted for
    /// processes an ordinary user cannot otherwise touch - elevated ones, and games
    /// running under anti-cheat protection. Process.MainModule needs VM_READ, which those
    /// processes refuse, so an anti-cheat game simply never appeared in the list.
    /// </summary>
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(IntPtr ptr);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState,
        [MarshalAs(UnmanagedType.LPWStr)] string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetEvent(IntPtr handle);

    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 258;

    [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref int taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
