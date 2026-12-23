using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TakeRoom;

internal sealed record ReleaseUpdate(Version Version,long Size,string Hash)
{
    public const string Repo="Tigerest/Dahe-TakeRoom";
    public const string Package="Dahe-TakeRoom-win-x64.zip";
    public const string Program="大河录歌房.exe";
    public const string Site="https://github.com/"+Repo;
    public const string Latest="https://api.github.com/repos/"+Repo+"/releases/latest";
    public const long Limit=230*1024*1024;
    public static Version Current { get; }=Version.Parse(typeof(ReleaseUpdate).Assembly.GetName().Version!.ToString(3));
    public string DownloadUrl=>$"{Site}/releases/download/v{Version}/{Package}";
    public string SourceUrl=>$"{Site}/archive/refs/tags/v{Version}.zip";
    static readonly HttpClient Http=new(new HttpClientHandler { AllowAutoRedirect=false }) {
        Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=2*1024*1024
    };
    static ReleaseUpdate()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Dahe-TakeRoom/"+Current);
    }
    internal static ReleaseUpdate Parse(string json)
    {
        using var doc=JsonDocument.Parse(json);
        var release=doc.RootElement;
        string tag=release.GetProperty("tag_name").GetString()??"";
        if(release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()
            || !Regex.IsMatch(tag,@"^v[0-9]+\.[0-9]+\.[0-9]+\z") || !Version.TryParse(tag[1..],out var version)
            || "v"+version!=tag)
            throw new InvalidDataException("没有可识别的正式版本。");
        foreach(var asset in release.GetProperty("assets").EnumerateArray()) {
            if(asset.GetProperty("name").GetString()!=Package) continue;
            var size=asset.GetProperty("size").GetInt64();
            var digest=asset.TryGetProperty("digest",out var h)?h.GetString():"";
            if(size<=0 || size>Limit || !Regex.IsMatch(digest??"",@"^sha256:[a-fA-F0-9]{64}\z"))
                throw new InvalidDataException("发布包缺少可验证的长度或 SHA-256，未更新。");
            return new(version,size,digest![7..]);
        }
        throw new InvalidDataException("尚未提供 Windows x64 发布包。");
    }
    public static async Task<ReleaseUpdate> Check(CancellationToken token)
        => Parse(await Http.GetStringAsync(Latest,token));

    async Task Fetch(string path,IProgress<int> progress,CancellationToken token)
    {
        Uri uri=new(DownloadUrl);
        for(int hop=0;hop<4;hop++) {
            if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.Host is not ("github.com"
                or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                throw new InvalidDataException("下载地址不属于 GitHub。");
            using var response=await Http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location!=null) {
                uri=new Uri(uri,response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            await using var source=await response.Content.ReadAsStreamAsync(token);
            await using var target=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
            byte[] buffer=new byte[131072];
            int prior=-1;
            while(true) {
                int count=await source.ReadAsync(buffer,token);
                if(count==0) break;
                if(target.Length+count>Size) throw new InvalidDataException("更新包体积异常。");
                await target.WriteAsync(buffer.AsMemory(0,count),token);
                int percentage=(int)(target.Position*100/Size);
                if(prior!=percentage) progress.Report(prior=percentage);
            }
            return;
        }
        throw new IOException("GitHub 重定向次数过多。");
    }
    // Install only the known executable. Never unpack directories, settings or a library.
    internal string Apply(string archive,string executable,Version installed)
    {
        if(Version<=installed) throw new InvalidOperationException("不能重复安装或降级。");
        string folder=Path.GetDirectoryName(executable)!;
        string stage=Path.Combine(folder,".dahe-"+Guid.NewGuid().ToString("N")+".tmp");
        string backup=Path.Combine(folder,"大河录歌房-v"+installed+"-"+Guid.NewGuid().ToString("N")[..8]+".bak");
        using var input=File.OpenRead(archive);
        if(input.Length!=Size || Size>Limit || !Convert.ToHexString(SHA256.HashData(input)).Equals(Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载校验失败，原版本未改动。");
        input.Position=0;
        using var zip=new ZipArchive(input,ZipArchiveMode.Read);
        var entry=zip.Entries.SingleOrDefault(x=>x.FullName==Program);
        if(entry is null || entry.Length is <=0 or >Limit) throw new InvalidDataException("程序文件无效。");
        try {
            using(var source=entry.Open())
            using(var dest=new FileStream(stage,FileMode.CreateNew,FileAccess.Write)) {
                byte[] buffer=new byte[131072];
                int length;
                while((length=source.Read(buffer))>0) {
                    if(dest.Length+length>entry.Length) throw new InvalidDataException("程序长度异常。");
                    dest.Write(buffer,0,length);
                }
                if(dest.Length!=entry.Length) throw new InvalidDataException("程序下载不完整。");
            }
            var info=FileVersionInfo.GetVersionInfo(stage);
            if(info.ProductName!="大河录歌房" || new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart)!=Version)
                throw new InvalidDataException("软件名称或版本号不匹配，已取消。");
            File.Move(executable,backup);
            try { File.Move(stage,executable); }
            catch { File.Move(backup,executable); throw; }
            return backup;
        }
        finally { if(File.Exists(stage)) File.Delete(stage); }
    }
    public async Task<string> Install(IProgress<int> progress,CancellationToken token)
    {
        string exe=Environment.ProcessPath??throw new IOException("未找到当前程序。");
        if(File.Exists(Path.Combine(AppContext.BaseDirectory,"大河录歌房.dll")) || Path.GetFileName(exe).Equals("dotnet.exe",StringComparison.OrdinalIgnoreCase))
            throw new IOException("源码调试版请使用 Git 拉取并重新构建。");
        string archive=Path.Combine(Path.GetTempPath(),"dahe-"+Guid.NewGuid().ToString("N")+".zip");
        try {
            await Fetch(archive,progress,token);
            token.ThrowIfCancellationRequested();
            return await Task.Run(()=>Apply(archive,exe,Current),token);
        }
        finally {
            try { File.Delete(archive); } catch(IOException) {} catch(UnauthorizedAccessException) {}
        }
    }
}
