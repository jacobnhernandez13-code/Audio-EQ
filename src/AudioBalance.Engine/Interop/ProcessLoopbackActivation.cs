using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AudioBalance.Engine.Interop;

// ---------------------------------------------------------------------------
// Process loopback activation.
//
// This is the single API the whole product rests on. Normal WASAPI gives you the
// mix of everything on a device; this gives you the audio of one process tree,
// before it is mixed. Windows 11 / Windows 10 build 20348+ only.
//
// The awkward part is that it is only reachable through ActivateAudioInterfaceAsync,
// which is asynchronous and requires us to implement a COM completion handler that
// is also agile (IAgileObject) so the runtime does not try to marshal it back to a
// single-threaded apartment that may not be pumping messages.
// ---------------------------------------------------------------------------

internal enum AudioClientActivationType { Default = 0, ProcessLoopback = 1 }

internal enum ProcessLoopbackMode
{
    IncludeTargetProcessTree = 0,
    ExcludeTargetProcessTree = 1
}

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

[ComImport, Guid(ComGuids.IActivateAudioInterfaceAsyncOperation)]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig]
    int GetActivateResult(out int activateResult,
        [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport, Guid(ComGuids.IActivateAudioInterfaceCompletionHandler)]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport, Guid(ComGuids.IAgileObject)]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject { }

/// <summary>
/// Completion handler for ActivateAudioInterfaceAsync. Implements IAgileObject so
/// COM will not attempt apartment marshalling - without it the callback can simply
/// never arrive on an STA thread, which presents as a silent hang rather than an
/// error, and is a miserable thing to debug.
/// </summary>
[ComVisible(true)]
internal sealed class ActivateCompletionHandler
    : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    private readonly ManualResetEventSlim _completed = new(false);

    public int ActivateResult { get; private set; } = HResults.S_OK;
    public object? ActivatedInterface { get; private set; }

    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
    {
        try
        {
            int hr = operation.GetActivateResult(out int activateResult, out object iface);
            ActivateResult = hr != HResults.S_OK ? hr : activateResult;
            ActivatedInterface = activateResult == HResults.S_OK ? iface : null;
        }
        catch (Exception ex)
        {
            ActivateResult = ex.HResult;
            ActivatedInterface = null;
        }
        finally
        {
            _completed.Set();
        }
    }

    public bool Wait(int millisecondsTimeout) => _completed.Wait(millisecondsTimeout);
}

internal static class ProcessLoopback
{
    /// <summary>
    /// Pseudo device path for the virtual process-loopback endpoint. This is not a
    /// real device; it is the token that tells mmdevapi we want the loopback path.
    /// </summary>
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";

    [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    /// <summary>
    /// Activates an IAudioClient that captures the audio of <paramref name="processId"/>
    /// and its child processes.
    ///
    /// Including the process *tree* matters more than it sounds: Chrome, Discord and
    /// most Electron apps render audio from a child process, not the one you see in
    /// Task Manager. Targeting only the parent PID gets you a client that produces
    /// nothing but silence, forever, with no error.
    /// </summary>
    public static IAudioClient ActivateForProcess(int processId, bool includeTree = true)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationType.ProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = includeTree
                    ? ProcessLoopbackMode.IncludeTargetProcessTree
                    : ProcessLoopbackMode.ExcludeTargetProcessTree
            }
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr variantPtr = IntPtr.Zero;

        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, false);

            // The activation params are passed as a VT_BLOB PROPVARIANT. Building it
            // by hand because the managed PropVariant marshaller does not know BLOB.
            var variant = new PropVariant
            {
                vt = PropVariant.VT_BLOB,
                p = new IntPtr(paramsSize),   // BLOB.cbSize
                p2 = paramsPtr                 // BLOB.pBlobData
            };

            variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
            Marshal.StructureToPtr(variant, variantPtr, false);

            var iid = new Guid(ComGuids.IAudioClient);
            var handler = new ActivateCompletionHandler();

            ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback, ref iid, variantPtr, handler, out _);

            if (!handler.Wait(5000))
                throw new TimeoutException(
                    $"Process loopback activation for PID {processId} did not complete within 5s.");

            if (handler.ActivateResult != HResults.S_OK || handler.ActivatedInterface is null)
                throw new COMException(
                    $"Process loopback activation failed for PID {processId}.",
                    handler.ActivateResult);

            return (IAudioClient)handler.ActivatedInterface;
        }
        finally
        {
            if (variantPtr != IntPtr.Zero) Marshal.FreeHGlobal(variantPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }
}
