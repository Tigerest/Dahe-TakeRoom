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
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { return Parse(await Http.GetStringAsync(Latest,timeout.Token)); }
        catch(HttpRequestException) when(!token.IsCancellationRequested) { }
        catch(OperationCanceledException) when(!token.IsCancellationRequested) { }
        return await CheckViaSite(token);
    }
    // Shared networks may exhaust the unauthenticated REST quota. The public
    // release redirect supplies the stable tag. Pin both assets to that tag.
    internal static Version ReadTag(Uri? url)
    {
        string prefix=Site+"/releases/tag/v";
        if(url==null || !url.IsAbsoluteUri || !url.AbsoluteUri.StartsWith(prefix,StringComparison.Ordinal)
            || !Version.TryParse(url.AbsoluteUri[prefix.Length..],out var version)
            || version.Build<0 || version.Revision>=0 || url.AbsoluteUri!=prefix+version)
            throw new InvalidDataException("无法验证 GitHub 正式版本标签。");
        return version;
    }
    internal static string ReadHash(string text)
    {
        var m=Regex.Match(text,@"\A([A-Fa-f0-9]{64})  "+Regex.Escape(Package)+@"\r?\n?\z");
        if(!m.Success) throw new InvalidDataException("发布页校验文件格式不正确。");
        return m.Groups[1].Value;
    }
    internal static async Task<ReleaseUpdate> CheckViaSite(CancellationToken token)
    {
        using var page=await Http.GetAsync(Site+"/releases/latest",HttpCompletionOption.ResponseHeadersRead,token);
        if((int)page.StatusCode is not (301 or 302 or 303 or 307 or 308))
            throw new IOException("未能取得 GitHub 正式版地址。");
        var version=ReadTag(page.Headers.Location);
        var url=$"{Site}/releases/download/v{version}/{Package}";
        using var checksum=await Asset(url+".sha256",HttpMethod.Get,token);
        await checksum.Content.LoadIntoBufferAsync(512,token);
        var hash=ReadHash(await checksum.Content.ReadAsStringAsync(token));
        using var package=await Asset(url,HttpMethod.Head,token);
        if(package.Content.Headers.ContentLength is not long size || size<=0 || size>Limit)
            throw new InvalidDataException("无法确认 GitHub 发布包大小。");
        return new(version,size,hash);
    }
    static async Task<HttpResponseMessage> Asset(string url,HttpMethod method,CancellationToken token)
    {
        Uri uri=new(url);
        for(int hop=0;hop<4;hop++) {
            if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.Host is not ("github.com"
                or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                throw new InvalidDataException("下载地址不属于 GitHub。");
            using var request=new HttpRequestMessage(method,uri);
            var response=await Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location!=null) {
                using(response) uri=new Uri(uri,response.Headers.Location);
                continue;
            }
            if(response.IsSuccessStatusCode) return response;
            using(response) response.EnsureSuccessStatusCode();
        }
        throw new IOException("GitHub 重定向次数过多。");
    }
    async Task Fetch(string path,IProgress<int> progress,CancellationToken token)
    {
        using var response=await Asset(DownloadUrl,HttpMethod.Get,token);
        if(response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength!=Size)
            throw new InvalidDataException("GitHub 文件长度与发布记录不符。");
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
