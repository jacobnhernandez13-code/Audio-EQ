using System;
using System.Runtime.InteropServices;
using AudioBalance.Engine.Interop;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// Watches for output device changes - headphones unplugged, Bluetooth dropping,
/// the user switching default device.
///
/// The engine's response is always the same and always blunt: tear everything down,
/// unmute everything, rebuild against the new device. Trying to migrate live streams
/// across a device change is where this class of application usually breaks, because
/// the capture clients are still bound to the old endpoint's format and you end up
/// mixing two sample rates. A hard rebuild costs a few hundred milliseconds of
/// passthrough audio and is reliable.
/// </summary>
[ComVisible(true)]
internal sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly IMMDeviceEnumerator _enumerator;
    private bool _registered;

    /// <summary>Raised when the engine should rebuild. Always marshalled off the COM callback.</summary>
    public event Action<string>? RebuildRequired;

    public DeviceWatcher()
    {
        _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        _enumerator.RegisterEndpointNotificationCallback(this);
        _registered = true;
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        // Only the console/multimedia render role matters to us. Communications-role
        // changes fire constantly when Discord starts and stops a call, and rebuilding
        // on those would tear the engine down every time a call connects.
        if (flow != DataFlow.Render) return;
        if (role == Role.Communications) return;

        Raise("default output device changed");
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState is DeviceState.Unplugged or DeviceState.NotPresent or DeviceState.Disabled)
            Raise($"device state changed to {newState}");
    }

    public void OnDeviceRemoved(string deviceId) => Raise("device removed");

    public void OnDeviceAdded(string deviceId) { /* Not interesting on its own. */ }

    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { /* Noise. */ }

    private void Raise(string reason)
    {
        // Never do real work on a COM notification callback: Core Audio calls these on
        // an internal thread and blocking it can deadlock the audio service. Hand off
        // and return immediately.
        Action<string>? handler = RebuildRequired;
        if (handler is null) return;

        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            try { handler(reason); }
            catch (Exception ex) { Log.Error("Device rebuild handler failed", ex); }
        });
    }

    public void Dispose()
    {
        if (_registered)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { /* shutting down */ }
            _registered = false;
        }

        try { Marshal.ReleaseComObject(_enumerator); } catch { /* already gone */ }
    }
}
