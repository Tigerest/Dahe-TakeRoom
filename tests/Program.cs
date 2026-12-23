using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.Wave;
using TakeRoom;

static class Smoke
{
    static void Assert(bool condition,string name) {
        if(!condition) throw new Exception(name);
        Console.WriteLine("ok  "+name);
    }
    [STAThread]
    public static void Main(string[] args)
    {
        string root=Directory.CreateTempSubdirectory("dahe-test-").FullName;
        try {
            var lib=new Library(Path.Combine(root,"录音库"));
            var song=lib.Create("春天的风",null);
            var rec=song.CreateTake(new Endpoint("mock","mock",1,44100,true),"1",null,0,-9);
            using(var w=new WaveFileWriter(rec.Raw,WaveFormat.CreateIeeeFloatWaveFormat(44100,1))) {
                for(int i=0;i<44100;i++) w.WriteSample((float)(.2*Math.Sin(i*2*Math.PI*440/44100)));
            }
            rec.Finished=true;rec.LengthSeconds=1;rec.Save();
            var original=File.ReadAllBytes(rec.Raw);
            var env=Environment.GetEnvironmentVariable("PATH");
            try {
                Environment.SetEnvironmentVariable("PATH","");
                float[] samples=Media.Decode(rec.Raw);
                Assert(Math.Abs(samples.Length-96000)<64 && Math.Abs(samples.Max()-.2)<.01,"float WAV 44100 -> 48000 stereo");
                Media.Export(rec.Preview,null,samples,4800,1,1);
                var playback=Media.Decode(rec.Preview);
                Assert(playback.Length>=104000 && playback.Length<117000 && playback.Max()>.1,"Windows MP3 export and playback");
                string wav=Path.Combine(song.Masters,"新版本.wav");
                Media.Export(wav,null,samples,0,1,1);
                Assert(Media.Decode(wav).Length==samples.Length,"24-bit WAV export and playback");
            } finally { Environment.SetEnvironmentVariable("PATH",env); }
            song.Remove(song.Items().Single(r=>r.IsTake));
            song=lib.List().Single();
            song.Restore(song.Deleted.Single());
            Assert(File.ReadAllBytes(rec.Raw).SequenceEqual(original) && File.Exists(rec.Preview),"restore whole take");
            var home=Path.Combine(root,"test home");
            Assert(SkillPackage.Install(home,lib.Root)==null,"new skill");
            string target=SkillPackage.Target(home);
            Assert(SkillPackage.Files.All(file=>File.Exists(Path.Combine(target,file))),"embedded skill files");
            var config=JsonDocument.Parse(File.ReadAllText(Path.Combine(target,"library.json")));
            Assert(config.RootElement.GetProperty("root").GetString()==lib.Root,"library path");
            File.WriteAllText(Path.Combine(target,"custom.txt"),"keep");
            var backup=SkillPackage.Install(home,lib.Root);
            Assert(File.Exists(Path.Combine(backup!,"custom.txt")) && !File.Exists(Path.Combine(target,"custom.txt")),"preserve prior skill");
            var lrc=LyricSheet.Parse("[00:02.10]<00:02.10>春<00:02.60>天<00:03.10>");
            Assert(lrc.Lines.Single().HasWordTime && lrc.Lines[0].Text=="春天","enhanced LRC");
            Assert(ReleaseUpdate.ReadTag(new Uri(ReleaseUpdate.Site+"/releases/tag/v1.5.0"))==new Version(1,5,0),"public release tag");
            foreach(var uri in new []{"https://example.org/releases/tag/v1.5.0",ReleaseUpdate.Site+"/releases/tag/v1.5.0-rc1"}) {
                try { ReleaseUpdate.ReadTag(new Uri(uri)); throw new Exception("bad tag accepted"); }
                catch(InvalidDataException) { Assert(true,"reject untrusted or pre-release location"); }
            }
            try { ReleaseUpdate.ReadHash(new string('F',64)+"  other.zip"); throw new Exception("wrong file accepted"); }
            catch(InvalidDataException) { Assert(true,"reject unrelated checksum"); }
            foreach(string file in args) {
                var hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
                Assert(ReleaseUpdate.ReadHash(File.ReadAllText(file+".sha256")).Equals(hash,StringComparison.OrdinalIgnoreCase),"release checksum");
                var payload=JsonSerializer.Serialize(new {tag_name="v"+ReleaseUpdate.Current,draft=false,prerelease=false,
                    assets=new[]{new {name=ReleaseUpdate.Package,size=new FileInfo(file).Length,digest="sha256:"+hash}}});
                var release=ReleaseUpdate.Parse(payload);
                var dummy=Path.Combine(root,"copy.exe");
                File.WriteAllText(dummy,"old");
                try { (release with {Hash=new string('0',64)}).Apply(file,dummy,new Version(1,0,0)); throw new Exception("hash accepted"); }
                catch(InvalidDataException) { Assert(File.ReadAllText(dummy)=="old","reject wrong hash"); }
                try { release.Apply(file,dummy,release.Version); throw new Exception("downgrade allowed"); }
                catch(InvalidOperationException) { Assert(File.ReadAllText(dummy)=="old","reject reinstall"); }
                var old=release.Apply(file,dummy,new Version(1,0,0));
                using var zip=ZipFile.OpenRead(file);
                Assert(File.ReadAllText(old)=="old" && new FileInfo(dummy).Length==zip.GetEntry(ReleaseUpdate.Program)!.Length,
                    "verified update, old version backup");
                Assert(File.ReadAllBytes(rec.Raw).SequenceEqual(original),"library unchanged");
            }
        }
        finally { Directory.Delete(root,true); }
    }
}
