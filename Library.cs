global using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using System.Globalization;
using NAudio.Wave;

namespace TakeRoom;

public sealed class Preferences
{
    public string? LastSong { get; set; }
    public string? Input { get; set; }
    public string? Output { get; set; }
    public int Channel { get; set; }
    public int CountIn { get; set; } = 3;
    public double BackingDb { get; set; } = -9;
    public bool ShowPrompter { get; set; }
}

public sealed class Recording
{
    public int Number { get; set; }
    public DateTimeOffset Date { get; set; }
    public string InputDevice { get; set; } = "";
    public string? OutputDevice { get; set; }
    public string InputChannel { get; set; } = "";
    public int SampleRate { get; set; }
    public int StartFrame48k { get; set; }
    public double RawStartSeconds { get; set; }
    public double LengthSeconds { get; set; }
    public double VocalPeak { get; set; }
    public double VoiceDb { get; set; }
    public double BackingDb { get; set; }
    public int NudgeMs { get; set; }
    public bool Finished { get; set; }
    public bool PreviewCurrent { get; set; }
    public string? Warning { get; set; }
    [JsonIgnore] public string Folder { get; set; } = "";
    [JsonIgnore] public string Raw => Path.Combine(Folder, "原始人声.wav");
    [JsonIgnore] public string Preview => Path.Combine(Folder, "快速试听.mp3");
    [JsonIgnore] public int VoiceFrame => (int)Math.Round(RawStartSeconds * 48000) + NudgeMs * 48;
    public void Save() => Library.Write(Path.Combine(Folder, "录音.json"), this);
}

public sealed record Link(string Name, string File);

public sealed partial class Song
{
    public string Name { get; set; } = "";
    public string? Backing { get; set; }
    public string? Source { get; set; }
    public List<Link> Mixes { get; set; } = new();
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.Now;
    public List<string> Favorites { get; set; } = new();
    [JsonIgnore] public string Folder { get; set; } = "";
    [JsonIgnore] public string? MusicFile => Backing == null ? null : Resolve(Backing);
    [JsonIgnore] public string References => Path.Combine(Folder, "原唱");
    [JsonIgnore] public string Masters => Path.Combine(Folder, "后期");
    [JsonIgnore] public string Sessions => Path.Combine(Folder, "录音");
    [JsonIgnore] public string Key => Path.GetFileName(Folder);
    [JsonIgnore] public string Initial => string.IsNullOrEmpty(Name) ? "♪" : StringInfo.GetNextTextElement(Name);
    [JsonIgnore] public string CoverColor => new[] { "#7E4159", "#215D58", "#475482", "#705036", "#4F477D" }[Name.Sum(x=>(int)x)%5];
    [JsonIgnore] public string Subtitle { get; set; } = "";
    private string Resolve(string path) => Path.GetFullPath(path,Folder);
    public void Save() => Library.Write(Path.Combine(Folder, "歌曲.json"), this);

    public void EnsureLocalBacking()
    {
        if (MusicFile is not string src || Path.GetDirectoryName(src) == Folder) return;
        string target = Library.Unique(Folder, "伴奏" + Path.GetExtension(src));
        Library.Copy(src, target);
        Backing = Path.GetFileName(target);
        Save();
    }

    public List<Item> Items()
    {
        var rows = new List<Item>();
        if (Directory.Exists(Sessions))
        {
            foreach (var dir in Directory.EnumerateDirectories(Sessions).OrderByDescending(Path.GetFileName))
            {
                string raw = Path.Combine(dir, "原始人声.wav");
                if (!File.Exists(raw)) continue;
                var take = Library.Load<Recording>(Path.Combine(dir, "录音.json")) ??
                    new Recording { Date = File.GetCreationTime(raw), Warning = "缺少录音信息" };
                take.Folder = dir;
                if (!take.Finished)
                {
                    try
                    {
                        using var reader = new WaveFileReader(raw);
                        take.LengthSeconds = reader.TotalTime.TotalSeconds;
                        take.SampleRate = reader.WaveFormat.SampleRate;
                    }
                    catch { /* 原文件保留在录音文件夹，用户可尝试修复 */ }
                }
                rows.Add(new Item(this, $"第 {take.Number:00} 遍", raw, take));
            }
        }
        void AddMedia(string folder, bool reference)
        {
            if (!Directory.Exists(folder)) return;
            var files = Directory.EnumerateFiles(folder).Where(Library.IsAudio)
                .OrderByDescending(File.GetLastWriteTime).ThenBy(x => x, StringComparer.OrdinalIgnoreCase);
            rows.AddRange(files.Select(x => new Item(this, Path.GetFileNameWithoutExtension(x), x, null, reference)));
        }
        AddMedia(References, true);
        AddMedia(Masters, false);
        foreach (var link in Mixes)
        {
            string path = Resolve(link.File);
            if (File.Exists(path) && !rows.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
                rows.Add(new Item(this, link.Name, path, null, linked:true));
        }
        int takes = rows.Count(x => x.IsTake), references = rows.Count(x => x.IsReference);
        int masters = rows.Count - takes - references;
        Subtitle = references > 0
            ? $"录音{takes} · 原唱{references} · 成品{masters}"
            : $"{takes} 遍录音   ·   {masters} 版成品";
        return rows;
    }

    public Recording CreateTake(Endpoint input, string channel, string? output, int startFrame, double backingDb)
    {
        Directory.CreateDirectory(Sessions);
        // A take can still be restored after a restart. Never recycle its number.
        var dirs = Directory.EnumerateDirectories(Sessions).Select(Path.GetFileName)
            .Concat(Deleted.Where(x=>x.Group==AudioGroup.Take).Select(x=>Path.GetFileName(Path.GetDirectoryName(x.Key))));
        int next = checked(dirs.Select(x =>
            int.TryParse(x?.Split('_')[0], out int n) ? n : 0).DefaultIfEmpty(0).Max()+1);
        string folder = Path.Combine(Sessions, $"{next:D4}_{DateTime.Now:yyyyMMdd_HHmmss_fff}");
        Directory.CreateDirectory(folder);
        var record = new Recording {
            Number = next, Folder = folder, Date = DateTimeOffset.Now, InputDevice = input.Name,
            InputChannel = channel, OutputDevice = output, SampleRate = input.SampleRate,
            StartFrame48k = startFrame, RawStartSeconds = startFrame / 48000d, BackingDb = backingDb
        };
        record.Save();
        return record;
    }
}

public enum AudioGroup { Take, Master, Reference }

public sealed class Item
{
    public Item(Song song, string name, string path, Recording? take, bool reference = false, bool linked = false)
    {
        Name = name;
        Path = path;
        Take = take;
        IsReference = reference && take == null;
        IsLink = linked;
        Key = System.IO.Path.GetRelativePath(song.Folder,path);
        Starred = song.Favorites.Contains(Key,StringComparer.OrdinalIgnoreCase);
        if (take != null)
        {
            Details = $"{take.Date.LocalDateTime:MM/dd  HH:mm}     从 {Stamp(take.StartFrame48k/48000d)} 开始";
            Duration = Stamp(take.LengthSeconds);
        }
        else
        {
            Details = $"{File.GetLastWriteTime(path):MM/dd  HH:mm}     {System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}";
            try
            {
                if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) {
                    using var reader = new WaveFileReader(path);
                    Duration = Stamp(reader.TotalTime.TotalSeconds);
                }
            }
            catch { }
        }
    }
    public string Key { get; }
    public string Name { get; }
    public string Path { get; }
    public Recording? Take { get; }
    public bool IsTake => Take != null;
    public bool IsReference { get; }
    public bool IsLink { get; }
    public string RemoveLabel => IsLink ? "移除" : "删除";
    public string RemoveHint => IsLink ? "移除引用，保留外部文件" : $"将这{(IsTake?"遍录音":"个"+Type)}移到本曲回收站";
    public AudioGroup Group => IsTake ? AudioGroup.Take : IsReference ? AudioGroup.Reference : AudioGroup.Master;
    public string Type => IsTake ? "录音" : IsReference ? "原唱" : "成品";
    public string Color => IsTake ? "#FF8C7F" : IsReference ? "#CFB5FF" : "#7EE3CC";
    public string TypeBg => IsTake ? "#3E272A" : IsReference ? "#322846" : "#18332F";
    public string Details { get; }
    public string Duration { get; } = "";
    public bool Starred { get; }
    public string Star => Starred ? "\uE735" : "\uE734";
    public string StarColor => Starred ? "#F9C868" : "#868E99";
    public string Flag => Take switch {
        { Finished:false } => "待检查",
        { Warning:not null } => "有提示",
        { VocalPeak:>=.999 } => "峰值过高",
        { VocalPeak:<.001 } => "信号过弱",
        _ => ""
    };
    public static string Stamp(double sec) => $"{(int)(Math.Max(sec,0)/60):00}:{(int)Math.Max(sec,0)%60:00}";
}

public sealed class Library
{
    internal static readonly JsonSerializerOptions Json = new() {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public const string MediaExtensions = "*.wav;*.flac;*.mp3;*.aac;*.m4a;*.wma;*.ogg;*.opus;*.aif;*.aiff;*.mp4;*.mkv;*.mov;*.webm;*.m4v;*.mka;*.avi;*.flv;*.ape;*.wv;*.mpg;*.mpeg;*.ac3";
    public static bool IsAudio(string path) => MediaExtensions.Split(';').Contains("*"+Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);
    public string Root { get; }
    public string SettingsFile => Path.Combine(Root,"设置.json");
    public Preferences Prefs { get; }
    public Library(string directory)
    {
        Root = Path.GetFullPath(directory);
        Directory.CreateDirectory(Root);
        Prefs = Load<Preferences>(SettingsFile) ?? new();
    }
    public static T? Load<T>(string file) where T:class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }
    public static void Write<T>(string path, T obj)
    {
        var temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(obj, Json));
        File.Move(temp, path, true);
    }
    public static string Unique(string folder, string name, bool dir=false, Func<string,bool>? reserved=null)
    {
        string stem = dir ? name : Path.GetFileNameWithoutExtension(name);
        string suffix = dir ? "" : Path.GetExtension(name);
        string path = Path.Combine(folder,name);
        for(int n=2; File.Exists(path)||Directory.Exists(path)||reserved?.Invoke(path)==true; n++)
            path = Path.Combine(folder, $"{stem} ({n}){suffix}");
        return path;
    }
    public static void Copy(string input,string output)
    {
        string temp=output+"."+Guid.NewGuid().ToString("N")+".part";
        try { File.Copy(input,temp); File.Move(temp,output); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public List<Song> List()
    {
        var songs = new List<Song>();
        foreach(var dir in Directory.GetDirectories(Root))
        {
            var song = Load<Song>(Path.Combine(dir,"歌曲.json"));
            if (song == null) continue;
            song.Folder = dir;
            song.Items();
            songs.Add(song);
        }
        return songs.OrderByDescending(x=>x.Updated).ToList();
    }
    public Song Create(string name, string? backing)
    {
        var clean = new string(name.Select(c=>Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).Take(60).ToArray()).Trim(' ','.');
        if (string.IsNullOrWhiteSpace(clean)) clean = "未命名";
        if (System.Text.RegularExpressions.Regex.IsMatch(clean,@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase)) clean = "_"+clean;
        var folder = Unique(Root, clean, true);
        Directory.CreateDirectory(folder);
        var song = new Song { Name = name, Folder = folder, Source = backing };
        if (backing != null)
        {
            song.Backing = "伴奏"+Path.GetExtension(backing);
            Copy(backing, Path.Combine(folder,song.Backing));
        }
        Directory.CreateDirectory(song.Masters);
        Directory.CreateDirectory(song.Sessions);
        song.Save();
        song.Items();
        return song;
    }
}
