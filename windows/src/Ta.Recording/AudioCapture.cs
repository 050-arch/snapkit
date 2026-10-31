using System.Runtime.InteropServices;

namespace Ta.Recording;

/// <summary>接收一段 16 位立体声 PCM（只在回调内有效）。</summary>
internal delegate void PcmSink(ReadOnlySpan<byte> pcm);

/// <summary>
/// 录屏声音采集，WASAPI 共享模式，输出 16 位立体声 PCM（AAC 编码器只收 16 位 PCM）。
///
/// - 电脑声音（V2b，<see cref="TryCreateSystem"/>）：回环（loopback）抓默认播放设备正在放的声音，
///   不需要麦克风权限，也不需要“立体声混音”设备。没有声音在播放时 WASAPI 不出数据包，
///   由调用方按时间补静音（见 <see cref="AudioTrackBuilder"/>）。
/// - 麦克风（V2c，<see cref="TryCreateMicrophone"/>）：默认录音设备，让系统音频引擎直接转成
///   与电脑声音相同的采样率，两路可以逐样本混音（见 <see cref="AudioMixer"/>）。
/// </summary>
internal sealed class AudioCapture : IDisposable
{
    private const long BufferDuration100ns = 2_000_000; // 200 ms

    private readonly IAudioClient _client;
    private readonly IAudioCaptureClient _capture;
    private readonly int _sourceChannels;
    private readonly int _sourceBits;
    private readonly bool _sourceIsFloat;
    private readonly int _decimation;
    private byte[] _scratch = Array.Empty<byte>();
    private bool _disposed;

    private AudioCapture(IAudioClient client, IAudioCaptureClient capture, int sampleRate, int channels, int bits, bool isFloat, int decimation)
    {
        _client = client;
        _capture = capture;
        _sourceChannels = channels;
        _sourceBits = bits;
        _sourceIsFloat = isFloat;
        _decimation = decimation;
        SampleRate = sampleRate / decimation;
    }

    /// <summary>输出采样率（44100 或 48000）。</summary>
    public int SampleRate { get; }

    /// <summary>输出声道数，固定立体声。</summary>
    public const int Channels = 2;

    /// <summary>输出每帧字节数（16 位立体声）。</summary>
    public const int BytesPerFrame = 4;

    /// <summary>打开默认播放设备的回环采集；没有播放设备或格式不支持时返回 null 并给出原因。</summary>
    public static AudioCapture? TryCreateSystem(out string? error)
    {
        error = null;
        IntPtr format = IntPtr.Zero;
        try
        {
            var client = ActivateDefault(EDataFlow.Render);
            if (client is null)
            {
                error = "没有可用的播放设备";
                return null;
            }

            Marshal.ThrowExceptionForHR(client.GetMixFormat(out format));
            var tag = (ushort)Marshal.ReadInt16(format, 0);
            var channels = Marshal.ReadInt16(format, 2);
            var rate = Marshal.ReadInt32(format, 4);
            var bits = Marshal.ReadInt16(format, 14);
            var isFloat = tag == WAVE_FORMAT_IEEE_FLOAT;
            if (tag == WAVE_FORMAT_EXTENSIBLE)
            {
                var subFormat = Marshal.PtrToStructure<Guid>(format + 24);
                isFloat = subFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                if (!isFloat && subFormat != KSDATAFORMAT_SUBTYPE_PCM)
                {
                    error = $"不支持的声音格式 {subFormat}";
                    return null;
                }
            }
            else if (tag != WAVE_FORMAT_PCM && tag != WAVE_FORMAT_IEEE_FLOAT)
            {
                error = $"不支持的声音格式 {tag}";
                return null;
            }

            if (!(isFloat ? bits == 32 : bits is 16 or 24 or 32) || channels < 1)
            {
                error = $"不支持的声音格式 {bits} 位 {channels} 声道";
                return null;
            }

            // AAC 编码器只收 44.1/48 kHz：高采样率设备按整数倍抽取。
            var decimation = rate switch
            {
                44100 or 48000 => 1,
                88200 or 96000 => 2,
                176400 or 192000 => 4,
                _ => 0,
            };
            if (decimation == 0)
            {
                error = $"不支持的采样率 {rate} Hz";
                return null;
            }

            Marshal.ThrowExceptionForHR(client.Initialize(
                AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, BufferDuration100ns, 0, format, IntPtr.Zero));

            return new AudioCapture(client, CaptureService(client), rate, channels, bits, isFloat, decimation);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            error = $"无法打开系统声音：{ex.Message}";
            return null;
        }
        finally
        {
            if (format != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(format);
            }
        }
    }

    /// <summary>
    /// 打开默认录音设备（麦克风），输出 <paramref name="sampleRate"/> Hz 16 位立体声。
    /// 格式转换交给系统音频引擎（AUTOCONVERTPCM），所以 16 kHz 耳机麦克风、单声道麦克风都能用。
    /// 没有麦克风、被禁用或 Windows 隐私设置不允许时返回 null 并给出原因。
    /// </summary>
    public static AudioCapture? TryCreateMicrophone(int sampleRate, out string? error)
    {
        error = null;
        var format = Marshal.AllocCoTaskMem(18);
        try
        {
            var client = ActivateDefault(EDataFlow.Capture);
            if (client is null)
            {
                error = "没有找到麦克风";
                return null;
            }

            // WAVEFORMATEX：PCM，立体声，16 位。
            Marshal.WriteInt16(format, 0, (short)WAVE_FORMAT_PCM);
            Marshal.WriteInt16(format, 2, (short)Channels);
            Marshal.WriteInt32(format, 4, sampleRate);
            Marshal.WriteInt32(format, 8, sampleRate * BytesPerFrame);
            Marshal.WriteInt16(format, 12, (short)BytesPerFrame);
            Marshal.WriteInt16(format, 14, 16);
            Marshal.WriteInt16(format, 16, 0);

            var hr = client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                BufferDuration100ns, 0, format, IntPtr.Zero);
            if (hr == E_ACCESSDENIED)
            {
                Marshal.ReleaseComObject(client);
                error = "Windows 不允许使用麦克风（设置 → 隐私和安全性 → 麦克风）";
                return null;
            }

            Marshal.ThrowExceptionForHR(hr);
            return new AudioCapture(client, CaptureService(client), sampleRate, Channels, 16, isFloat: false, decimation: 1);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            error = ex.HResult == E_ACCESSDENIED
                ? "Windows 不允许使用麦克风（设置 → 隐私和安全性 → 麦克风）"
                : $"无法打开麦克风：{ex.Message}";
            return null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(format);
        }
    }

    /// <summary>激活默认播放 / 录音设备的 IAudioClient；没有设备时返回 null。</summary>
    private static IAudioClient? ActivateDefault(EDataFlow flow)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        if (enumerator.GetDefaultAudioEndpoint(flow, ERole.Console, out var device) != 0 || device is null)
        {
            return null;
        }

        var iid = typeof(IAudioClient).GUID;
        Marshal.ThrowExceptionForHR(device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var clientObject));
        return (IAudioClient)clientObject;
    }

    private static IAudioCaptureClient CaptureService(IAudioClient client)
    {
        var captureIid = typeof(IAudioCaptureClient).GUID;
        Marshal.ThrowExceptionForHR(client.GetService(ref captureIid, out var captureObject));
        return (IAudioCaptureClient)captureObject;
    }

    public void Start() => Marshal.ThrowExceptionForHR(_client.Start());

    /// <summary>取出目前已到的全部数据，转换成 16 位立体声后交给 <paramref name="sink"/>。</summary>
    public void Drain(PcmSink sink)
    {
        while (_capture.GetNextPacketSize(out var packetFrames) == 0 && packetFrames > 0)
        {
            if (_capture.GetBuffer(out var data, out var frames, out var flags, out _, out _) != 0)
            {
                return;
            }

            try
            {
                var outFrames = (int)frames / _decimation;
                var needed = outFrames * BytesPerFrame;
                if (_scratch.Length < needed)
                {
                    _scratch = new byte[needed];
                }

                var output = _scratch.AsSpan(0, needed);
                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero)
                {
                    output.Clear();
                }
                else
                {
                    Convert(data, (int)frames, output);
                }

                sink(output);
            }
            finally
            {
                _capture.ReleaseBuffer(frames);
            }
        }
    }

    /// <summary>源格式 → 16 位立体声：多声道取前两路，单声道复制成两路，高采样率按块平均抽取。</summary>
    private unsafe void Convert(IntPtr data, int frames, Span<byte> output)
    {
        var bytesPerSample = _sourceBits / 8;
        var stride = bytesPerSample * _sourceChannels;
        var source = (byte*)data;
        var outFrames = frames / _decimation;

        for (var f = 0; f < outFrames; f++)
        {
            double left = 0, right = 0;
            for (var k = 0; k < _decimation; k++)
            {
                var frame = source + (long)(f * _decimation + k) * stride;
                var l = Sample(frame);
                left += l;
                right += _sourceChannels > 1 ? Sample(frame + bytesPerSample) : l;
            }

            var o = f * BytesPerFrame;
            WriteInt16(output, o, left / _decimation);
            WriteInt16(output, o + 2, right / _decimation);
        }
    }

    /// <summary>读一个样本，归一化到 [-1, 1]。</summary>
    private unsafe double Sample(byte* p)
    {
        if (_sourceIsFloat)
        {
            return *(float*)p;
        }

        return _sourceBits switch
        {
            16 => *(short*)p / 32768.0,
            24 => ((p[0] << 8) | (p[1] << 16) | (p[2] << 24)) / 2147483648.0,
            _ => *(int*)p / 2147483648.0,
        };
    }

    private static void WriteInt16(Span<byte> output, int offset, double value)
    {
        var s = (short)Math.Clamp(Math.Round(value * 32767), short.MinValue, short.MaxValue);
        output[offset] = (byte)s;
        output[offset + 1] = (byte)(s >> 8);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _client.Stop();
        }
        catch (COMException)
        {
        }

        Marshal.ReleaseComObject(_capture);
        Marshal.ReleaseComObject(_client);
    }

    // ── WASAPI 互操作 ───────────────────────────────────────────────

    private const int CLSCTX_ALL = 0x17;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const int AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const int AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = unchecked((int)0x80000000);
    private const int E_ACCESSDENIED = unchecked((int)0x80070005);
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    private enum EDataFlow
    {
        Render = 0,
        Capture = 1,
    }

    private enum ERole
    {
        Console = 0,
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint frames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint frames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr format);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr handle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint frames);

        [PreserveSig]
        int GetNextPacketSize(out uint frames);
    }
}
