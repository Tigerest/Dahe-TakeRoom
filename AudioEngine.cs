using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TakeRoom;

public record Endpoint(string Id, string Name, int Channels, int SampleRate, bool Default);

/// <summary>
/// The input and output clients live on a single worker. Capture follows the
/// Windows endpoint's native mix rate. The backing never enters the WAV writer.
/// All timeline positions outside this class are 48 kHz frames.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    const int TimelineRate = 48000;
    const long BufferDuration = 800_000; // 80 ms in 100 ns units, shared mode
    const AudioClientStreamFlags ConvertFlags =
        AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
    readonly object gate = new();
    readonly ManualResetEvent quit = new(false);
    Thread? worker;
    bool disposed;
    volatile bool ended = true;
    volatile string? error;
    volatile int position;
    volatile float musicGain, voiceGain;
    float peak;
    double rawStart;

    public bool Ended => ended;
    public string? Error => error;
    public float Peak => Interlocked.Exchange(ref peak, 0);
    public int PositionFrame => position;
    public double RawStartSeconds => Volatile.Read(ref rawStart);

    public static List<Endpoint> Devices(bool input)
    {
        using var mm = new MMDeviceEnumerator();
        var flow = input ? DataFlow.Capture : DataFlow.Render;
        string? defaultId = null;
        if (mm.HasDefaultAudioEndpoint(flow, Role.Multimedia))
        {
            using var selected = mm.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            defaultId = selected.ID;
        }
        var devices = new List<Endpoint>();
        foreach (var device in mm.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    using var client = device.AudioClient;
                    var format = client.MixFormat;
                    devices.Add(new Endpoint(device.ID, device.FriendlyName, format.Channels,
                        format.SampleRate, device.ID == defaultId));
                }
                catch (COMException) { /* An endpoint disappeared during enumeration. */ }
            }
        }
        return devices.OrderByDescending(d => d.Default).ThenBy(d => d.Name).ToList();
    }

    public void StartMeter(string inputId, int channel) =>
        Start(inputId, channel, null, null, null, null, 0, 0, 0, 0);

    public void Record(string inputId, int channel, string? outputId, string rawPath,
        float[]? backing, int startFrame, float gain)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) throw new ArgumentException("缺少人声保存路径。");
        if (backing is not null && outputId is null) throw new ArgumentException("请选择伴奏输出设备。");
        Start(inputId, channel, backing is null ? null : outputId, rawPath,
            backing, null, 0, startFrame, gain, 0);
    }

    public void Play(string outputId, float[]? backing, float[]? voice, int voiceStartFrame,
        int startFrame, float musicGain, float voiceGain)
    {
        if (backing is null && voice is null) throw new ArgumentException("没有可播放的音轨。");
        Start(null, 0, outputId, null, backing, voice, voiceStartFrame, startFrame, musicGain, voiceGain);
    }

    public void SetGains(float musicGain, float voiceGain)
    {
        this.musicGain = musicGain;
        this.voiceGain = voiceGain;
    }

    void Start(string? inputId, int channel, string? outputId, string? rawPath,
        float[]? backing, float[]? voice, int voiceStart, int startFrame, float music, float vocal)
    {
        if (startFrame < 0) throw new ArgumentOutOfRangeException(nameof(startFrame));
        if (inputId is null && outputId is null) throw new ArgumentException("未选择音频设备。");
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(AudioEngine));
            StopCore();
            quit.Reset();
            error = null;
            ended = false;
            position = startFrame;
            Volatile.Write(ref rawStart, (double)startFrame / TimelineRate);
            Interlocked.Exchange(ref peak, 0);
            SetGains(music, vocal);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker = new Thread(() =>
            {
                try
                {
                    Run(ready, inputId, channel, outputId, rawPath, backing, voice, voiceStart, startFrame);
                }
                catch (Exception ex)
                {
                    error = ex is COMException
                        ? $"音频设备不可用，请检查连接或独占模式后重试。{ex.Message}"
                        : ex.Message;
                }
                finally
                {
                    ended = true;
                    ready.TrySetResult(false);
                }
            }) { IsBackground = true, Name = "TakeRoom WASAPI", Priority = ThreadPriority.AboveNormal };
            worker.Start();
            if (!ready.Task.GetAwaiter().GetResult())
            {
                StopCore();
                throw new InvalidOperationException(error ?? "无法启动音频设备。");
            }
        }
    }

    static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    void Run(TaskCompletionSource<bool> ready, string? inputId, int channel, string? outputId,
        string? rawPath, float[]? backing, float[]? voice, int voiceStart, int startFrame)
    {
        using var mm = new MMDeviceEnumerator();
        using var mic = inputId is null ? null : mm.GetDevice(inputId);
        using var speakers = outputId is null ? null : mm.GetDevice(outputId);
        using var input = mic?.AudioClient;
        using var output = speakers?.AudioClient;
        int channels = 0, rate = 0;
        if (input != null)
        {
            var native = input.MixFormat;
            channels = native.Channels;
            rate = native.SampleRate;
            if (channel < -1 || channel >= channels)
                throw new ArgumentException("当前麦克风没有这个声道，请重新选择。");
            var fmt = native is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : native;
            bool useNative = fmt.Encoding == WaveFormatEncoding.IeeeFloat && native.BitsPerSample == 32;
            input.Initialize(AudioClientShareMode.Shared, useNative ? AudioClientStreamFlags.None : ConvertFlags,
                BufferDuration, 0, useNative ? native : WaveFormat.CreateIeeeFloatWaveFormat(rate, channels), Guid.Empty);
        }
        output?.Initialize(AudioClientShareMode.Shared, ConvertFlags, BufferDuration, 0,
            WaveFormat.CreateIeeeFloatWaveFormat(TimelineRate, 2), Guid.Empty);

        // These services are owned and disposed by their AudioClient.
        var capture = input?.AudioCaptureClient;
        var render = output?.AudioRenderClient;
        var clock = output?.AudioClockClient;
        var frequency = clock?.Frequency ?? 0;
        var packet = new float[(input?.BufferSize ?? 0) * channels];
        var mono = new float[input?.BufferSize ?? 0];
        int renderCapacity = output?.BufferSize ?? 0;
        var mix = new float[renderCapacity * 2];
        int submitted = 0;
        int end = Math.Max((backing?.Length ?? 0) / 2, voice is null ? 0 : voiceStart + voice.Length / 2);
        long received = 0, nextDeviceFrame = -1;
        double? firstCapture = null;
        bool haveCaptureTime = false, haveRenderTime = false;
        using var writer = rawPath is null ? null : new MonoFile(rawPath, rate);

        void FillOutput(int count)
        {
            if (count <= 0) return;
            TrackMixer.Read(backing, voice, voiceStart, startFrame + submitted,
                musicGain, voiceGain, mix, 0, count);
            if (capture is null) Measure(mix, count * 2);
            var ptr = render!.GetBuffer(count);
            try { Marshal.Copy(mix, 0, ptr, count * 2); }
            finally { render.ReleaseBuffer(count, AudioClientBufferFlags.None); }
            submitted += count;
        }

        FillOutput(renderCapacity);
        input?.Start();
        double renderStart = Now;
        output?.Start();
        double lastInput = renderStart, lastOutput = renderStart;
        ready.SetResult(true);
        try
        {
            while (true)
            {
                // Both WASAPI timestamps use the same QPC domain in 100 ns units.
                // Ignore zero clock positions before the render device actually starts.
                if (output != null)
                {
                    int padding = output.CurrentPadding;
                    int played = Math.Max(0, submitted - padding);
                    if (frequency > 0 && clock!.GetPosition(out var ticks, out var qpc) && ticks > 0)
                    {
                        double elapsed = (double)ticks / frequency;
                        played = (int)Math.Min(submitted, elapsed * TimelineRate);
                        double origin = qpc * 1e-7 - elapsed;
                        if (!haveRenderTime && elapsed >= 0.01 && Math.Abs(origin - renderStart) < 1)
                        {
                            renderStart = origin;
                            haveRenderTime = true;
                        }
                    }
                    else if (frequency > 0 && !haveRenderTime && Now - renderStart < 0.25) played = 0;
                    if (capture is null)
                    {
                        position = Math.Min(end, Math.Max(position, startFrame + played));
                        if (position >= end) break;
                    }
                    if (padding < renderCapacity)
                    {
                        FillOutput(renderCapacity - padding);
                        lastOutput = Now;
                    }
                    else if (Now - lastOutput > 3) throw new IOException("输出设备已停止响应。");
                }

                if (capture != null)
                {
                    while (capture.GetNextPacketSize() > 0)
                    {
                        var ptr = capture.GetBuffer(out int count, out var flags, out long deviceFrame, out long qpc);
                        try
                        {
                            if (count == 0) break;
                            if ((flags & AudioClientBufferFlags.Silent) != 0)
                                Array.Clear(mono, 0, count);
                            else
                            {
                                Marshal.Copy(ptr, packet, 0, count * channels);
                                SelectChannel(packet, channels, channel, mono, count);
                            }
                        }
                        finally { capture.ReleaseBuffer(count); }
                        lastInput = Now;
                        // A gap in the device stream mustn't shift the rest of the song earlier.
                        if (nextDeviceFrame >= 0 && deviceFrame > nextDeviceFrame &&
                            (flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                        {
                            long gap = deviceFrame - nextDeviceFrame;
                            if (gap > rate * 2) throw new IOException("录音设备中断超过两秒，请检查连接。");
                            writer?.Silence((int)gap);
                            received += gap;
                        }
                        nextDeviceFrame = deviceFrame + count;
                        firstCapture ??= lastInput - (double)count / rate;
                        if (!haveCaptureTime && (flags & AudioClientBufferFlags.TimestampError) == 0 &&
                            Math.Abs(qpc * 1e-7 - lastInput) < 1)
                        {
                            firstCapture = qpc * 1e-7 - (double)received / rate;
                            haveCaptureTime = true;
                        }
                        Measure(mono, count);
                        writer?.Append(mono, count);
                        received += count;
                    }
                    if (Now - lastInput > 3) throw new IOException("未收到麦克风数据，请检查设备和录音权限。");
                    if (firstCapture.HasValue)
                    {
                        // Without a backing, the first recorded sample is the requested start.
                        double bias = output == null ? 0 : firstCapture.Value - renderStart;
                        Volatile.Write(ref rawStart, (double)startFrame / TimelineRate + bias);
                        // The first non-zero render clock can refine the origin by
                        // more than a packet. Never move the live cursor backwards.
                        position = Math.Max(position, startFrame +
                            (int)Math.Round((bias + (double)received / rate) * TimelineRate));
                    }
                }
                if (quit.WaitOne(5)) break;
            }
        }
        finally
        {
            try { input?.Stop(); }
            finally { output?.Stop(); }
        }
    }

    internal static void SelectChannel(float[] source, int channels, int channel, float[] mono, int frames)
    {
        for (int i = 0, start = 0; i < frames; i++, start += channels)
        {
            float sample = 0;
            if (channel >= 0) sample = source[start + channel];
            else
            {
                for (int c = 0; c < channels; c++) sample += source[start + c];
                sample /= channels;
            }
            mono[i] = float.IsFinite(sample) ? sample : 0;
        }
    }

    void Measure(float[] samples, int count)
    {
        float level = 0;
        for (int i = 0; i < count; i++) level = Math.Max(level, Math.Abs(samples[i]));
        float previous;
        do
        {
            previous = Volatile.Read(ref peak);
            if (previous >= level || !float.IsFinite(level)) return;
        } while (Interlocked.CompareExchange(ref peak, level, previous) != previous);
    }

    void StopCore()
    {
        if (worker is null) return;
        quit.Set();
        worker.Join(); // Includes finalizing the WAV, even on an endpoint failure.
        worker = null;
    }

    public void Stop()
    {
        lock (gate) StopCore();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            StopCore();
            quit.Dispose();
            disposed = true;
        }
    }
}

/// <summary>Bounded disk queue. Refresh RIFF lengths twice a second for crash recovery.</summary>
internal sealed class MonoFile : IDisposable
{
    readonly BlockingCollection<(byte[] Bytes, int Length)> blocks = new(256);
    readonly Task disk;

    public MonoFile(string path, int rate)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try
        {
            var wav = new WaveFileWriter(file, WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
            wav.Flush();
            disk = Task.Factory.StartNew(() =>
            {
                using (wav)
                {
                    int pending = 0;
                    foreach (var (bytes, length) in blocks.GetConsumingEnumerable())
                    {
                        try { wav.Write(bytes, 0, length); }
                        finally { ArrayPool<byte>.Shared.Return(bytes); }
                        pending += length;
                        if (pending < rate * sizeof(float) / 2) continue;
                        wav.Flush();
                        pending = 0;
                    }
                }
            }, TaskCreationOptions.LongRunning);
        }
        catch { file.Dispose(); throw; }
    }

    public void Silence(int frames) => Append(new float[frames], frames);

    public void Append(float[] samples, int frames)
    {
        if (disk.IsFaulted) disk.GetAwaiter().GetResult();
        int length = frames * sizeof(float);
        var bytes = ArrayPool<byte>.Shared.Rent(length);
        Buffer.BlockCopy(samples, 0, bytes, 0, length);
        if (blocks.TryAdd((bytes, length))) return;
        ArrayPool<byte>.Shared.Return(bytes);
        throw new IOException("硬盘写入过慢，已停止录音。");
    }

    public void Dispose()
    {
        blocks.CompleteAdding();
        try { disk.GetAwaiter().GetResult(); }
        finally
        {
            while (blocks.TryTake(out var block)) ArrayPool<byte>.Shared.Return(block.Bytes);
            blocks.Dispose();
        }
    }
}
