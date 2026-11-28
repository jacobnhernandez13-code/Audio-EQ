using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AudioBalance.Engine;
using AudioBalance.Engine.Audio;
using AudioBalance.Engine.Interop;

// Test rig for the levelling. Not part of the product.
//
//   Probe xmod <perAppLimiter true|false> <pidA> <pidB> [settleSeconds] [measureSeconds]
//
// Runs the real engine with levelling on, mutes everything except two tone players,
// and measures at the output how far tone B (440 Hz, steady) is pushed down each time
// tone A (1 kHz, quiet with a loud burst every 6 s) bursts.
internal static class Program
{
    private static string F(double v) => double.IsInfinity(v) || double.IsNaN(v) ? "    -" : v.ToString("0.0", CultureInfo.InvariantCulture).PadLeft(6);

    [MTAThread]
    private static int Main(string[] args)
    {
        bool perApp = bool.Parse(args[1]);
        int pidA = int.Parse(args[2]);
        int pidB = int.Parse(args[3]);
        int settle = args.Length > 4 ? int.Parse(args[4]) : 30;
        int measure = args.Length > 5 ? int.Parse(args[5]) : 25;

        Log.MinimumLevel = LogLevel.Debug;

        var engine = new AudioEngine();
        engine.Config.PerAppLimiter = perApp;
        engine.LimiterEnabled = true;
        engine.DuckingEnabled = false;
        engine.Start();

        var saved = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var capture = new OutputTap();

        try
        {
            Console.WriteLine($"perAppLimiter={perApp} limiterAvailable={engine.LimiterAvailable} boost={engine.BoostAvailable}");
            capture.Start();

            DateTime end = DateTime.UtcNow.AddSeconds(settle + measure);
            DateTime measureFrom = DateTime.UtcNow.AddSeconds(settle);
            int second = 0;

            while (DateTime.UtcNow < end)
            {
                foreach (AudioSource s in engine.Sources)
                {
                    bool tone = s.ProcessIds.Contains(pidA) || s.ProcessIds.Contains(pidB);
                    if (tone || s.UserGain <= 0.0001f) continue;
                    if (!saved.ContainsKey(s.ExecutablePath)) saved[s.ExecutablePath] = s.UserGain;
                    engine.SetUserGain(s.ExecutablePath, 0f);
                }

                if (capture.Recording == false && DateTime.UtcNow >= measureFrom) capture.Recording = true;

                if (second % 5 == 0)
                {
                    foreach (AudioSource s in engine.Sources.Where(x => x.ProcessIds.Contains(pidA) || x.ProcessIds.Contains(pidB)))
                    {
                        double eq = 20 * Math.Log10(Math.Max(1e-6, s.EqualizationGain));
                        Console.WriteLine($"  t={second,3}s {s.DisplayName,-8} int={F(s.IntegratedLufs)} eq={F(eq)}dB applied={s.AppliedGain:P1} onceiling={s.CeilingFraction:P0} out={F(engine.OutputLufs)}");
                    }
                }

                Thread.Sleep(1000);
                second++;
            }
        }
        finally
        {
            capture.Stop();
            foreach (KeyValuePair<string, float> pair in saved) engine.SetUserGain(pair.Key, pair.Value);
            engine.Dispose();
        }

        capture.Report(Path.Combine(AppContext.BaseDirectory, $"xmod-{(perApp ? "perapp" : "mixonly")}.csv"));
        return 0;
    }
}

/// <summary>Loopback capture of the output with a 440 Hz and a 1 kHz level per 50 ms block.</summary>
internal sealed class OutputTap
{
    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private Thread? _thread;
    private volatile bool _running;
    private int _rate, _channels;
    public volatile bool Recording;

    private readonly List<(double b440, double a1k)> _blocks = new();

    public void Start()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out IMMDevice device);
        var iid = new Guid(ComGuids.IAudioClient);
        device.Activate(ref iid, 1, IntPtr.Zero, out object obj);
        _client = (IAudioClient)obj;

        _client.GetMixFormat(out IntPtr fp);
        WaveFormat format = WaveFormat.FromPointer(fp).AsFloat();
        _rate = format.SampleRate;
        _channels = format.Channels;

        IntPtr formatPtr = format.ToPointer();
        int hr = _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 200 * 10_000, 0, formatPtr, IntPtr.Zero);
        Marshal.FreeHGlobal(formatPtr);
        if (hr != HResults.S_OK) throw new COMException("loopback init", hr);

        var captureIid = new Guid(ComGuids.IAudioCaptureClient);
        _client.GetService(ref captureIid, out object service);
        _capture = (IAudioCaptureClient)service;
        _client.Start();

        _running = true;
        _thread = new Thread(Loop) { IsBackground = true };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void Loop()
    {
        int blockSize = _rate / 20;
        var block = new float[blockSize];
        int filled = 0;
        float[] scratch = new float[_rate * _channels];

        while (_running)
        {
            Thread.Sleep(10);

            while (true)
            {
                int hr = _capture!.GetBuffer(out IntPtr data, out int frames, out AudioClientBufferFlags flags, out _, out _);
                if (hr != HResults.S_OK || frames == 0) { if (hr == HResults.S_OK) _capture.ReleaseBuffer(0); break; }

                int count = frames * _channels;
                if (count > scratch.Length) scratch = new float[count];
                if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(scratch, 0, count);
                else Marshal.Copy(data, scratch, 0, count);
                _capture.ReleaseBuffer(frames);

                for (int i = 0; i < frames; i++)
                {
                    block[filled++] = scratch[i * _channels];
                    if (filled < blockSize) continue;
                    filled = 0;
                    if (Recording) lock (_blocks) _blocks.Add((Goertzel(block, 440), Goertzel(block, 1000)));
                }
            }
        }
    }

    /// <summary>Amplitude in dBFS of one frequency in the block.</summary>
    private double Goertzel(float[] x, double frequency)
    {
        double w = 2 * Math.PI * frequency / _rate, c = 2 * Math.Cos(w), s1 = 0, s2 = 0;
        foreach (float v in x) { double s0 = v + c * s1 - s2; s2 = s1; s1 = s0; }
        double power = s1 * s1 + s2 * s2 - c * s1 * s2;
        double amplitude = 2 * Math.Sqrt(Math.Max(power, 1e-30)) / x.Length;
        return 20 * Math.Log10(Math.Max(amplitude, 1e-9));
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(1000);
        try { _client?.Stop(); } catch { }
    }

    public void Report(string csvPath)
    {
        (double b440, double a1k)[] blocks;
        lock (_blocks) blocks = _blocks.ToArray();
        if (blocks.Length < 40) { Console.WriteLine("too few blocks"); return; }

        var csv = new StringBuilder("block,b440,a1k\n");
        for (int i = 0; i < blocks.Length; i++)
            csv.Append(i).Append(',').Append(blocks[i].b440.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
               .Append(blocks[i].a1k.ToString("0.00", CultureInfo.InvariantCulture)).Append('\n');
        File.WriteAllText(csvPath, csv.ToString());

        double[] a = blocks.Select(b => b.a1k).OrderBy(v => v).ToArray();
        double aBed = a[a.Length / 2];
        double[] bAll = blocks.Select(b => b.b440).OrderBy(v => v).ToArray();
        Console.WriteLine($"RESULT blocks={blocks.Length} A bed={aBed:0.0} dBFS, B median={bAll[bAll.Length / 2]:0.0} dBFS");

        int index = 0, burst = 0;
        var dips = new List<double>();
        while (index < blocks.Length)
        {
            if (blocks[index].a1k < aBed + 6) { index++; continue; }

            int start = index;
            while (index < blocks.Length && blocks[index].a1k >= aBed + 6) index++;
            int stop = index;
            if (start < 20) continue;

            double[] before = blocks.Skip(start - 20).Take(16).Select(b => b.b440).OrderBy(v => v).ToArray();
            double bBefore = before[before.Length / 2];
            double bMin = blocks.Skip(start).Take(stop - start).Min(b => b.b440);
            double aPeak = blocks.Skip(start).Take(stop - start).Max(b => b.a1k);
            dips.Add(bBefore - bMin);
            Console.WriteLine($"RESULT burst {++burst}: A {aBed:0.0} -> {aPeak:0.0} dBFS ({aPeak - aBed:+0.0} dB) for {(stop - start) * 50} ms; B {bBefore:0.0} -> {bMin:0.0} dBFS, pushed down {bBefore - bMin:0.0} dB");
        }

        if (dips.Count > 0) Console.WriteLine($"RESULT mean push-down of B = {dips.Average():0.0} dB over {dips.Count} bursts");
    }
}
