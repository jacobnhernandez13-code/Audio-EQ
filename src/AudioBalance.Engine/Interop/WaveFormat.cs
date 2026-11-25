using System;
using System.Runtime.InteropServices;

namespace AudioBalance.Engine.Interop;

/// <summary>
/// Managed view of a WAVEFORMATEXTENSIBLE, plus marshalling to/from the
/// unmanaged blocks Core Audio hands us.
///
/// The engine works exclusively in 32-bit float, because that is what shared-mode
/// WASAPI mixes in natively and because doing gain in float means we never have to
/// think about clipping intermediate values - only at the final limiter.
/// </summary>
internal sealed class WaveFormat
{
    public const ushort WAVE_FORMAT_PCM = 1;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT =
        new("00000003-0000-0010-8000-00AA00389B71");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM =
        new("00000001-0000-0010-8000-00AA00389B71");

    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitsPerSample { get; init; }
    public bool IsFloat { get; init; }
    public uint ChannelMask { get; init; }

    public int BlockAlign => Channels * (BitsPerSample / 8);
    public int BytesPerSecond => SampleRate * BlockAlign;

    public override string ToString() =>
        $"{SampleRate} Hz, {Channels} ch, {BitsPerSample}-bit {(IsFloat ? "float" : "PCM")}";

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    /// <summary>Reads a format block returned by GetMixFormat (which we must CoTaskMemFree).</summary>
    public static WaveFormat FromPointer(IntPtr ptr)
    {
        var ex = Marshal.PtrToStructure<WaveFormatEx>(ptr);
        bool isFloat = ex.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
        uint mask = 0;

        if (ex.wFormatTag == WAVE_FORMAT_EXTENSIBLE && ex.cbSize >= 22)
        {
            var extensible = Marshal.PtrToStructure<WaveFormatExtensible>(ptr);
            isFloat = extensible.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            mask = extensible.dwChannelMask;
        }

        return new WaveFormat
        {
            SampleRate = (int)ex.nSamplesPerSec,
            Channels = ex.nChannels,
            BitsPerSample = ex.wBitsPerSample,
            IsFloat = isFloat,
            ChannelMask = mask
        };
    }

    /// <summary>
    /// Allocates an unmanaged WAVEFORMATEXTENSIBLE describing this format.
    /// Caller frees with Marshal.FreeHGlobal.
    ///
    /// We always emit EXTENSIBLE rather than plain WAVEFORMATEX: process loopback
    /// capture will not accept a bare IEEE_FLOAT tag on some driver stacks, and
    /// EXTENSIBLE is accepted everywhere shared mode is.
    /// </summary>
    public IntPtr ToPointer()
    {
        var extensible = new WaveFormatExtensible
        {
            Format = new WaveFormatEx
            {
                wFormatTag = WAVE_FORMAT_EXTENSIBLE,
                nChannels = (ushort)Channels,
                nSamplesPerSec = (uint)SampleRate,
                nAvgBytesPerSec = (uint)BytesPerSecond,
                nBlockAlign = (ushort)BlockAlign,
                wBitsPerSample = (ushort)BitsPerSample,
                cbSize = 22
            },
            wValidBitsPerSample = (ushort)BitsPerSample,
            dwChannelMask = ChannelMask != 0 ? ChannelMask : DefaultChannelMask(Channels),
            SubFormat = IsFloat ? KSDATAFORMAT_SUBTYPE_IEEE_FLOAT : KSDATAFORMAT_SUBTYPE_PCM
        };

        int size = Marshal.SizeOf<WaveFormatExtensible>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(extensible, ptr, false);
        return ptr;
    }

    private static uint DefaultChannelMask(int channels) => channels switch
    {
        1 => 0x4,           // FRONT_CENTER
        2 => 0x3,           // FRONT_LEFT | FRONT_RIGHT
        6 => 0x3F,          // 5.1
        8 => 0x63F,         // 7.1
        _ => 0
    };

    /// <summary>
    /// The format the engine runs in: same rate and channel count as the output
    /// device, forced to 32-bit float. Capture clients are initialised with this
    /// too, so no resampling or conversion happens anywhere in the chain.
    /// </summary>
    public WaveFormat AsFloat() => new()
    {
        SampleRate = SampleRate,
        Channels = Channels,
        BitsPerSample = 32,
        IsFloat = true,
        ChannelMask = ChannelMask
    };
}
