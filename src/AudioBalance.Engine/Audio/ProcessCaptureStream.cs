using System;
using System.Runtime.InteropServices;
using System.Threading;
using AudioBalance.Engine.Interop;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// Captures one application's audio via process loopback and pushes it into a ring
/// buffer for the render thread to pick up.
///
/// One instance per captured application, each with its own thread. A thread per
/// source rather than one polling loop over all of them, because each capture client
/// signals its own event and the whole point of event-driven WASAPI is not to poll.
/// Half a dozen mostly-sleeping threads is cheap.
/// </summary>
internal sealed class ProcessCaptureStream : IDisposable
{
    private const long BufferDurationHns = 20 * 10_000;   // 20 ms in 100-ns units

    private readonly AudioSource _source;
    private readonly WaveFormat _format;
    private readonly LoudnessMeter _loudness;
    private readonly IntPtr _bufferReadyEvent;

    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private Thread? _thread;
    private volatile bool _running;

    /// <summary>Scratch for gain-compensated samples fed to the meter. Grown as needed.</summary>
    private float[] _measureBuffer = Array.Empty<float>();

    public AudioSource Source => _source;

    /// <summary>Raised when the stream dies on its own (process exited, device lost).</summary>
    public event Action<ProcessCaptureStream, string>? Faulted;

    public ProcessCaptureStream(AudioSource source, WaveFormat format, bool endpointLoopback = false)
    {
        _source = source;
        _format = format;
        _endpointLoopback = endpointLoopback;
        _loudness = new LoudnessMeter(format.SampleRate, format.Channels);

        _bufferReadyEvent = NativeMethods.CreateEventW(IntPtr.Zero, false, false, null);
        if (_bufferReadyEvent == IntPtr.Zero)
            throw new InvalidOperationException("Could not create the capture event handle.");
    }

    /// <summary>
    /// True when this stream measures the whole output rather than one application.
    ///
    /// Used to measure what actually comes out after Equalizer APO - the only way to know
    /// how loud the levelled sound really is, since the limiter's effect on loudness
    /// depends on the material and cannot be predicted from its settings.
    /// </summary>
    private readonly bool _endpointLoopback;

    /// <summary>
    /// Opens an ordinary loopback client on the default output, created on this thread.
    ///
    /// A fresh enumerator every time, for the same reason as the master volume control:
    /// Windows audio objects do not cross threads, and reusing one created elsewhere
    /// fails outright.
    /// </summary>
    private static IAudioClient ActivateEndpointClient()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDevice? device = null;

        try
        {
            if (enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out device)
                != HResults.S_OK || device is null)
                throw new InvalidOperationException("No default output device for output metering.");

            var iid = new Guid(ComGuids.IAudioClient);
            int hr = device.Activate(ref iid, 1, IntPtr.Zero, out object client);
            if (hr != HResults.S_OK) throw new COMException("Could not open the output for metering.", hr);

            return (IAudioClient)client;
        }
        finally
        {
            if (device is not null) try { Marshal.ReleaseComObject(device); } catch { /* gone */ }
            try { Marshal.ReleaseComObject(enumerator); } catch { /* gone */ }
        }
    }

    /// <summary>
    /// The process actually captured: the one currently owning the application's audio,
    /// which is not always the one it was first seen as - an application can restart, or
    /// one of two instances can close, while its row stays in the list.
    /// </summary>
    private int MeasuredProcessId =>
        _source.CurrentProcessId != 0 ? _source.CurrentProcessId : _source.ProcessId;

    public void Start()
    {
        IntPtr formatPtr = IntPtr.Zero;
        try
        {
            _client = _endpointLoopback
                ? ActivateEndpointClient()
                : ProcessLoopback.ActivateForProcess(MeasuredProcessId, includeTree: true);

            // GetMixFormat is not available on a process-loopback client - there is no
            // real device behind it to have a mix format. We must state the format we
            // want, and we choose the output device's format so that nothing in the
            // chain ever has to resample or convert.
            formatPtr = _format.ToPointer();

            int hr = _client.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback,
                BufferDurationHns,
                0,
                formatPtr,
                IntPtr.Zero);

            if (hr != HResults.S_OK)
                throw new COMException($"Capture Initialize failed for {_source.DisplayName}.", hr);

            hr = _client.SetEventHandle(_bufferReadyEvent);
            if (hr != HResults.S_OK)
                throw new COMException($"SetEventHandle failed for {_source.DisplayName}.", hr);

            var captureIid = new Guid(ComGuids.IAudioCaptureClient);
            hr = _client.GetService(ref captureIid, out object captureService);
            if (hr != HResults.S_OK)
                throw new COMException($"GetService(IAudioCaptureClient) failed for {_source.DisplayName}.", hr);

            _capture = (IAudioCaptureClient)captureService;

            hr = _client.Start();
            if (hr != HResults.S_OK)
                throw new COMException($"Capture Start failed for {_source.DisplayName}.", hr);

            _running = true;
            _thread = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = $"Capture:{_source.DisplayName}"
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();

            Log.Info($"Capturing {_source.DisplayName} (pid {MeasuredProcessId}).");
        }
        finally
        {
            if (formatPtr != IntPtr.Zero) Marshal.FreeHGlobal(formatPtr);
        }
    }

    private void CaptureLoop()
    {
        // Register with MMCSS so the scheduler treats this as time-critical audio work.
        // Without it, a busy game will happily starve these threads and you get dropouts
        // exactly when the audio matters most.
        int taskIndex = 0;
        IntPtr mmcssHandle = NativeMethods.AvSetMmThreadCharacteristicsW("Audio", ref taskIndex);

        float[] scratch = new float[_format.SampleRate * _format.Channels / 4];

        try
        {
            while (_running)
            {
                uint wait = NativeMethods.WaitForSingleObject(_bufferReadyEvent, 200);
                if (!_running) break;

                // A timeout is not fatal. A silent application signals nothing, which
                // is normal and is precisely the state the Phase 2 ducker needs to be
                // able to distinguish from "playing".
                if (wait == NativeMethods.WAIT_TIMEOUT) continue;

                DrainPackets(scratch);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Capture loop for {_source.DisplayName} ended: {ex.Message}");
            Faulted?.Invoke(this, ex.Message);
        }
        finally
        {
            if (mmcssHandle != IntPtr.Zero) NativeMethods.AvRevertMmThreadCharacteristics(mmcssHandle);
        }
    }

    /// <summary>
    /// The lowest applied volume at which an application is still measured: 0.1%, -60 dB.
    ///
    /// This was 5%, on the reasoning that undoing a bigger attenuation amplifies a stream
    /// that has already lost resolution. That is true of 16-bit audio and not of what is
    /// captured here, which is 32-bit float - it has the same precision at 0.1% as at
    /// 100%.
    ///
    /// And 5% turned out to be a trap once levelling existed. With levelling on, the
    /// system preamp is held at +24 dB and every application is scaled down to match, so
    /// an ordinary application sits at about 6%. Anything more than 2 dB louder than the
    /// target was therefore pushed under 5%, where it stopped being measured at all - and
    /// an application that is not measured can never be corrected again, so it stayed
    /// frozen at whatever it last read. The loud applications, the ones that most needed
    /// riding, were exactly the ones that dropped out.
    /// </summary>
    private const float MinimumMeasurableGain = 0.001f;

    /// <summary>
    /// The per-application limiter's ceiling, linear, as it is at the point this capture
    /// taps the stream. Zero when there is no such limiter (levelling off).
    ///
    /// Shared by every capture because there is only one ceiling - Equalizer APO runs the
    /// same configuration for every application's stream. Set by the engine whenever it
    /// writes the ceiling.
    /// </summary>
    public static float AppCeiling
    {
        get => Volatile.Read(ref _appCeiling);
        set => Volatile.Write(ref _appCeiling, value);
    }

    private static float _appCeiling;

    private float _ceilingFraction;
    private float _rawPeakMax;

    /// <summary>
    /// Loudest raw sample seen since this was last asked, linear, exactly as captured -
    /// not corrected for the application's volume. For the diagnostic log: beside the
    /// ceiling it shows whether an application is being caught by its limiter, sitting
    /// under it, or - if it reads well above - not passing through it at all.
    /// </summary>
    public float TakeRawPeak()
    {
        float peak = _rawPeakMax;
        _rawPeakMax = 0f;
        return peak;
    }

    /// <summary>
    /// Keeps a running answer to "how much of this application's sound is up against its
    /// own limiter?" - the fraction of recent LOUD packets (those within 12 dB of the
    /// ceiling) whose peak is on it.
    ///
    /// Loud packets only, and that was learned the hard way within an hour of shipping
    /// 1.0.3. The first version counted every packet within 30 dB of the ceiling. On
    /// Discord, on the machine this was written for, that read a comfortable 15% - while
    /// riding had pushed Discord up 23 dB, to the very end of its range, and every word
    /// was flat against the limiter. The reading was low because the gain had also
    /// lifted the breaths and pauses between words into "within 30 dB", and there are
    /// far more of those than there are loud syllables: the more an application was
    /// over-driven, the more quiet packets diluted the count. Measured against the loud
    /// packets alone, the same situation reads close to 100%, which is what it is.
    ///
    /// WHY THE EQUALIZER NEEDS IT. This capture hears the application AFTER its limiter
    /// (measured - see EqualizerApoPreamp). So once an application is pushed into the
    /// ceiling, turning it up further no longer makes it measure louder: the limiter takes
    /// back whatever was added. An equalizer that only looks at loudness would read that
    /// as "still too quiet" and keep turning it up, all the way to its limit, flattening
    /// the application completely and dragging its background noise up with it. This
    /// fraction is how it can tell "too quiet" from "already at the ceiling".
    ///
    /// A smoothed fraction rather than the last packet, because one peak touching the
    /// ceiling is normal and wanted - that is the limiter doing its job on a loud moment.
    /// </summary>
    private void TrackCeiling(float rawPeak)
    {
        if (rawPeak > _rawPeakMax) _rawPeakMax = rawPeak;

        float ceiling = AppCeiling;
        if (ceiling <= 0f)
        {
            _ceilingFraction = 0f;
            _source.CeilingFraction = 0f;
            return;
        }

        // Only packets within 12 dB of the ceiling are asked the question. See above for
        // what counting the quieter ones did.
        if (rawPeak < ceiling * 0.25f) return;

        // Within half a decibel of the ceiling counts as on it. About half a second of
        // loud sound to turn over, at the usual ten-millisecond packet - quick enough to
        // stop riding before it has pushed far past the point of no return.
        float hit = rawPeak >= ceiling * 0.944f ? 1f : 0f;
        _ceilingFraction += (hit - _ceilingFraction) * 0.02f;
        _source.CeilingFraction = _ceilingFraction;
    }

    private void DrainPackets(float[] scratch)
    {
        while (_running)
        {
            int hr = _capture!.GetBuffer(out IntPtr data, out int frames,
                out AudioClientBufferFlags flags, out _, out _);

            if (hr == HResults.AUDCLNT_S_BUFFER_EMPTY) return;

            if (HResults.IsDeviceLost(hr))
            {
                _running = false;
                Faulted?.Invoke(this, "device invalidated");
                return;
            }

            if (hr != HResults.S_OK)
            {
                Log.Warn($"GetBuffer for {_source.DisplayName} returned 0x{hr:X8}");
                return;
            }

            if (frames == 0)
            {
                _capture.ReleaseBuffer(0);
                return;
            }

            int sampleCount = frames * _format.Channels;
            if (sampleCount > scratch.Length) scratch = new float[sampleCount];

            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                // Windows tells us "this packet is silence" rather than sending zeros.
                // Honouring the flag is cheaper than copying, and writing real zeros
                // keeps the mixer's timing aligned - skipping the packet entirely would
                // slowly drift this source ahead of the others.
                Array.Clear(scratch, 0, sampleCount);
                _source.PeakLevel = 0f;
                _loudness.Add(scratch.AsSpan(0, sampleCount));
            }
            else
            {
                Marshal.Copy(data, scratch, 0, sampleCount);

                // MEASURED POST-VOLUME. Verified on hardware: halving an application's
                // Windows volume drops its captured loudness by the same amount, so what
                // arrives here is the app's audio *after* our own gain has been applied.
                //
                // And after Equalizer APO's pre-mix stage, also verified: with a limiter
                // there, this read the limited level. While levelling is on that stage
                // holds the per-application limiter, so an overshoot is measured as it is
                // heard - already caught - rather than as the application sent it.
                //
                // That has to be undone before measuring, or the equalizer feeds on its
                // own output: it turns an app down, measures it quieter, turns it down
                // again, and walks it to silence over a few minutes. Dividing the gain
                // back out means the meter always sees the application's native loudness,
                // independent of whatever correction is currently applied.
                float applied = _source.AppliedGain;
                float compensation = applied > MinimumMeasurableGain ? 1.0f / applied : 0.0f;

                float peak = 0f;
                for (int i = 0; i < sampleCount; i++)
                {
                    float magnitude = Math.Abs(scratch[i]);
                    if (magnitude > peak) peak = magnitude;
                }

                if (!_endpointLoopback) TrackCeiling(peak);

                // Report the native peak too, so "is this app making sound" does not
                // change meaning just because the app is currently turned down.
                _source.PeakLevel = compensation > 0f ? Math.Min(1.0f, peak * compensation) : peak;

                if (compensation > 0f)
                {
                    if (_measureBuffer.Length < sampleCount) _measureBuffer = new float[sampleCount];

                    for (int i = 0; i < sampleCount; i++)
                        _measureBuffer[i] = scratch[i] * compensation;

                    _loudness.Add(_measureBuffer.AsSpan(0, sampleCount));
                }

                // Below MinimumMeasurableGain the packet is dropped from the measurement
                // rather than measured badly. See the constant for why it is so low.
            }

            _source.ShortTermLufs = _loudness.ShortTermLufs;
            _source.LoudnessRangeLu = _loudness.LoudnessRangeLu;
            _source.ActivityFraction = _loudness.ActivityFraction;
            _source.LoudLufs = _loudness.LoudLufs;
            _source.QuietLufs = _loudness.QuietLufs;
            _source.IntegratedLufs = _loudness.IntegratedLufs;
            _source.MeasurementSettled = _loudness.HasSettled;

            _capture.ReleaseBuffer(frames);
        }
    }

    /// <summary>Spread between the quiet and loud parts of this app's recent audio, in LU.</summary>
    public double LoudnessRangeLu => _loudness.LoudnessRangeLu;

    /// <summary>How consistently this app is actually producing sound, 0 to 1.</summary>
    public double ActivityFraction => _loudness.ActivityFraction;

    /// <summary>
    /// How far back the loudness measurement remembers, in seconds. Applies immediately
    /// to the running measurement rather than only to blocks captured from now on.
    /// </summary>
    public double MemorySeconds
    {
        get => _loudness.MemorySeconds;
        set => _loudness.MemorySeconds = value;
    }

    /// <summary>
    /// Discards everything measured so far and starts the loudness history over.
    ///
    /// Used when the user resets an application's learned profile - an integrated value
    /// is cumulative by design, so it will not move on its own for a long time.
    /// </summary>
    public void ResetMeasurement()
    {
        _loudness.Reset();
        _source.IntegratedLufs = double.NegativeInfinity;
        _source.ShortTermLufs = double.NegativeInfinity;
        _source.MeasurementSettled = false;
    }

    public void Stop()
    {
        _running = false;
        NativeMethods.SetEvent(_bufferReadyEvent);   // wake the thread so it exits promptly

        if (_thread is not null && _thread.IsAlive && !_thread.Join(1000))
            Log.Warn($"Capture thread for {_source.DisplayName} did not exit cleanly.");

        _thread = null;

        try { _client?.Stop(); } catch { /* already dead */ }
    }

    public void Dispose()
    {
        Stop();

        if (_capture is not null)
        {
            try { Marshal.ReleaseComObject(_capture); } catch { /* already gone */ }
            _capture = null;
        }

        if (_client is not null)
        {
            try { Marshal.ReleaseComObject(_client); } catch { /* already gone */ }
            _client = null;
        }

        if (_bufferReadyEvent != IntPtr.Zero) NativeMethods.CloseHandle(_bufferReadyEvent);
    }
}
