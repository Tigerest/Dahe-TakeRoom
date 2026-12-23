using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TakeRoom;

public static partial class Media
{
    // Prefer explicit absolute tools over the shell's current-directory search.
    static string? FindTool(string tool)
    {
        var dirs=(Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)
            .Prepend(Path.Combine(AppContext.BaseDirectory,"tools"));
        foreach(string value in dirs) {
            string folder=value.Trim().Trim('"');
            if(!Path.IsPathFullyQualified(folder)) continue;
            var file=Path.Combine(folder,tool);
            if(File.Exists(file)) return file;
        }
        return null;
    }
    sealed class SampleStream(ISampleProvider source,long length) : WaveStream
    {
        readonly IWaveProvider provider=new SampleToWaveProvider(source);
        long position;
        public override WaveFormat WaveFormat=>provider.WaveFormat;
        public override long Length=>length;
        public override long Position { get=>position;set=>throw new NotSupportedException(); }
        public override int Read(byte[] buffer,int offset,int count) {
            int n=provider.Read(buffer,offset,count);
            position+=n;
            return n;
        }
    }
    static float[] DecodeWindows(string path)
    {
        try {
            using WaveStream reader=Path.GetExtension(path).Equals(".wav",StringComparison.OrdinalIgnoreCase)
                ? new WaveFileReader(path) : new MediaFoundationReader(path);
            double seconds=reader.TotalTime.TotalSeconds;
            if(seconds>MaxFrames/Rate+1) throw TooLong();
            ISampleProvider input=reader.ToSampleProvider();
            if(input.WaveFormat.Channels==1) input=new MonoToStereoSampleProvider(input);
            if(input.WaveFormat.Channels!=2) throw new NotSupportedException();
            if(input.WaveFormat.SampleRate!=Rate) input=new WdlResamplingSampleProvider(input,Rate);
            using var provider=new SampleStream(input,(long)(seconds*Rate*8));
            return ReadStereo(provider,seconds);
        } catch(Exception e) when(e is not InvalidDataException and not OutOfMemoryException) {
            throw new InvalidDataException("Windows 无法读取此音轨。请检查文件，或将 ffmpeg.exe 和 ffprobe.exe 放入软件的 tools 文件夹。");
        }
    }

    sealed class MixProvider(float[]? music,float[]? voice,int start,float bg,float gain,int end) : ISampleProvider
    {
        int frame;
        public WaveFormat WaveFormat { get; }=WaveFormat.CreateIeeeFloatWaveFormat(Rate,2);
        public int Read(float[] buffer,int offset,int count)
        {
            int n=Math.Min(end-frame,count/2);
            TrackMixer.Read(music,voice,start,frame,bg,gain,buffer,offset,n);
            frame+=n;
            return n*2;
        }
    }
    static void ExportWindows(string path,float[]? backing,float[]? voice,int start,float bg,float gain,int end)
    {
        var provider=new MixProvider(backing,voice,start,bg,gain,end);
        if(Path.GetExtension(path).Equals(".mp3",StringComparison.OrdinalIgnoreCase)) {
            MediaFoundationEncoder.EncodeToMp3(new SampleToWaveProvider16(provider),path,256000);
            return;
        }
        using var writer=new WaveFileWriter(path,new WaveFormat(Rate,24,2));
        var data=new float[8192];
        int n;
        while((n=provider.Read(data,0,data.Length))>0) writer.WriteSamples(data,0,n);
    }
}
