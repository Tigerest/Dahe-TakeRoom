using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TakeRoom;

public static partial class Media
{
    const int Rate = 48000;
    const int MaxFrames = 30 * 60 * Rate;

    public static float[] Decode(string path)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到音频文件。", path);
        if(FindTool("ffprobe.exe")==null || FindTool("ffmpeg.exe")==null) return DecodeWindows(path);
        int channels = 0;
        double seconds = 0;
        Run("ffprobe.exe", new[] { "-protocol_whitelist", "file", "-select_streams", "a:0",
            "-show_entries", "stream=channels,duration", "-of", "json", "-i", path }, stream =>
        {
            using var json = JsonDocument.Parse(stream);
            if (!json.RootElement.TryGetProperty("streams", out var tracks) || tracks.GetArrayLength() == 0)
                throw new InvalidDataException("文件中没有可读取的音轨。");
            channels = tracks[0].GetProperty("channels").GetInt32();
            if (tracks[0].TryGetProperty("duration", out var duration))
                double.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
        });
        // Compressed streams may report encoder padding. Enforce the exact limit on decoded frames.
        if (seconds > MaxFrames / Rate + 1) throw TooLong();
        var samples = Array.Empty<float>();
        // FFmpeg's default mono-to-stereo matrix would attenuate the dry vocal by 3 dB.
        Run("ffmpeg.exe", new[] { "-nostdin", "-xerror", "-protocol_whitelist", "file",
            "-i", path, "-map", "0:a:0", "-af", channels == 1 ? "pan=stereo|c0=c0|c1=c0" : "anull",
            "-ar", "48000", "-ac", "2", "-f", "f32le", "pipe:1" },
            stream => samples = ReadStereo(stream, seconds));
        return samples;
    }

    static InvalidDataException TooLong() => new("单个音频最多支持 30 分钟。");

    static float[] ReadStereo(Stream stream, double seconds)
    {
        int expected = seconds > 0 ? Math.Min(MaxFrames, (int)Math.Round(seconds * Rate)) : Rate * 15;
        var samples = GC.AllocateUninitializedArray<float>(2 * expected);
        int used = 0;
        Span<byte> firstFrame = stackalloc byte[8];
        while (true)
        {
            var space = MemoryMarshal.AsBytes(samples.AsSpan(used));
            int count = stream.ReadAtLeast(space, space.Length, throwOnEndOfStream: false);
            if (count % 8 != 0) throw new InvalidDataException("音频数据不完整。");
            used += count / sizeof(float);
            if (count < space.Length) break;
            int extra = stream.ReadAtLeast(firstFrame, 8, false);
            if (extra == 0) break;
            if (extra < 8) throw new InvalidDataException("音频数据不完整。");
            if (used == 2 * MaxFrames) throw TooLong();
            Array.Resize(ref samples, Math.Min(2 * MaxFrames, used + Math.Max(Rate * 30, used / 4 * 2)));
            firstFrame.CopyTo(MemoryMarshal.AsBytes(samples.AsSpan(used)));
            used += 2;
        }
        if (used == 0) throw new InvalidDataException("音频中没有可播放的内容。");
        Array.Resize(ref samples, used);
        return samples;
    }

    // Match the stronger sung phrases across takes. Never boost silence or rewrite the recording.
    public static float SuggestVoiceGain(float[] voice)
    {
        const int window = Rate / 10 * 2;
        var levels = new List<float>();
        for (int start = 0; start < voice.Length; start += window)
        {
            int end = Math.Min(start + window, voice.Length);
            double sum = 0;
            for (int i = start; i < end; i++) sum += voice[i] * voice[i];
            float rms = (float)Math.Sqrt(sum / (end - start));
            if (rms > 0.0056f && float.IsFinite(rms)) levels.Add(rms); // gate at -45 dBFS
        }
        if (levels.Count == 0) return 1;
        levels.Sort();
        return Math.Clamp(0.126f / levels[levels.Count * 4 / 5], 0.25f, 8f); // -18 dBFS
    }

    public static void Export(string path, float[]? backing, float[]? voice, int voiceStartFrame,
        float musicGain, float voiceGain)
    {
        path = Path.GetFullPath(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".mp3" or ".wav")) throw new ArgumentException("请选择 MP3 或 WAV 格式。");
        int end = Math.Max((backing?.Length ?? 0) / 2, voice == null ? 0 : checked(voiceStartFrame + voice.Length / 2));
        if (end <= 0) throw new InvalidDataException("没有可导出的声音。");
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, $".{Guid.NewGuid():N}{ext}");
        try
        {
            var args = new List<string> { "-nostdin", "-xerror", "-n", "-f", "f32le", "-ar", "48000",
                "-ac", "2", "-i", "pipe:0", "-c:a", ext == ".wav" ? "pcm_s24le" : "libmp3lame" };
            if (ext == ".mp3") args.AddRange(new[] { "-b:a", "256k" });
            args.Add(temp);
            if(FindTool("ffmpeg.exe")==null) ExportWindows(temp,backing,voice,voiceStartFrame,musicGain,voiceGain,end);
            else Run("ffmpeg.exe", args, stream =>
            {
                var buffer = new float[8192 * 2];
                for (int pos = 0; pos < end;)
                {
                    int frames = Math.Min(buffer.Length / 2, end - pos);
                    TrackMixer.Read(backing, voice, voiceStartFrame, pos, musicGain, voiceGain, buffer, 0, frames);
                    stream.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, frames * 2)));
                    pos += frames;
                }
            }, write: true);
            if (new FileInfo(temp).Length == 0) throw new IOException("试听文件为空。");
            try { File.Move(temp, path, overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"无法保存“{Path.GetFileName(path)}”。请关闭占用它的播放器，并检查文件夹写入权限。", e);
            }
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static void Run(string tool, IEnumerable<string> args, Action<Stream> transfer, bool write = false)
    {
        var info = new ProcessStartInfo(FindTool(tool)??throw new IOException("未找到 "+tool)) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8, RedirectStandardOutput = !write, RedirectStandardInput = write
        };
        info.ArgumentList.Add("-v");
        info.ArgumentList.Add("error");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception e) { throw new IOException($"无法启动 {tool}，请检查 FFmpeg 安装和 PATH。", e); }
        var errors = process.StandardError.ReadToEndAsync();
        void Stop()
        {
            try
            {
                if (process.HasExited) return;
                process.Kill();
                process.WaitForExit(3000);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }
        using var timeout = new System.Threading.Timer(_ => Stop(), null, 180000, Timeout.Infinite);
        try
        {
            using (var stream = write ? process.StandardInput.BaseStream : process.StandardOutput.BaseStream)
                transfer(stream);
            process.WaitForExit();
            string error = errors.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0)
                throw new InvalidDataException(error.Length > 0 ? error[..Math.Min(error.Length, 400)] : $"{tool} 处理失败或超时。");
        }
        finally { Stop(); }
    }
}

public static class TrackMixer
{
    // Frame positions are on the song timeline. The destination offset counts individual floats.
    public static void Read(float[]? backing, float[]? voice, int voiceStartFrame, int positionFrame,
        float musicGain, float voiceGain, float[] dest, int offset, int frames)
    {
        int musicLength = (backing?.Length ?? 0) / 2;
        int voiceLength = (voice?.Length ?? 0) / 2;
        for (int i = 0; i < frames; i++)
        {
            int pos = positionFrame + i, v = pos - voiceStartFrame;
            float left = 0, right = 0;
            if ((uint)pos < (uint)musicLength)
            {
                left = backing![2 * pos] * musicGain;
                right = backing[2 * pos + 1] * musicGain;
            }
            if ((uint)v < (uint)voiceLength)
            {
                left += voice![2 * v] * voiceGain;
                right += voice[2 * v + 1] * voiceGain;
            }
            dest[offset++] = Limit(left);
            dest[offset++] = Limit(right);
        }
    }

    static float Limit(float value)
    {
        float magnitude = MathF.Abs(value);
        if (magnitude <= 0.9f) return value;
        if (!float.IsFinite(value)) return 0f;
        return MathF.CopySign(0.9f + 0.1f * MathF.Tanh(10f * (magnitude - 0.9f)), value);
    }
}
