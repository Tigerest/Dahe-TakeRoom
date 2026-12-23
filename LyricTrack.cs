using System.Text.Json.Serialization;

namespace TakeRoom;

/// <summary>Keep the text and hand-tapped timings separate from all audio and external lyrics.</summary>
public sealed partial class LyricTrack
{
    public string Text { get; set; } = "";
    public double Period { get; set; } = 4;
    public int ShiftMs { get; set; }
    // File time = accompaniment time + the extra intro of this singer's recording.
    public Dictionary<string,int> ReferenceShiftMs { get; set; } = new();
    // Alternate performances can have their own lines and phrasing, on the same song clock.
    public Dictionary<string,string> ReferenceLyrics { get; set; } = new();
    readonly Dictionary<string,LyricSheet> performances=new();
    LyricSheet backingSheet=LyricSheet.Parse("");
    [JsonIgnore] public int FirstVocal => Sheet.FirstVocal;
    [JsonIgnore] public string? ReferenceKey { get; set; }
    [JsonIgnore] public int ReferenceOffset => ReferenceKey!=null ?
        Math.Clamp(ReferenceShiftMs.GetValueOrDefault(ReferenceKey),-120000,120000) : 0;
    [JsonIgnore] public int Adjustment {
        get => ReferenceKey==null ? ShiftMs : ReferenceOffset;
        set {
            if(ReferenceKey==null) ShiftMs=value;
            else if(value==0) ReferenceShiftMs.Remove(ReferenceKey);
            else ReferenceShiftMs[ReferenceKey]=value;
        }
    }
    [JsonIgnore] double EffectiveShift => (ShiftMs+ReferenceOffset)/1000d;
    public int Size { get; set; } = 30;
    public bool ShowFurigana { get; set; } = true;
    [JsonIgnore] internal Dictionary<string,Furigana.Part[]> Readings { get; private set; } = new();
    public List<double> Marks { get; set; } = new();
    [JsonIgnore] public LyricSheet Sheet => ReferenceKey!=null && performances.TryGetValue(ReferenceKey,out var alt)
        ? alt : backingSheet;
    [JsonIgnore] public bool HasAlternate => Sheet!=backingSheet;
    [JsonIgnore] public int Count => Sheet.Lines.Count;
    [JsonIgnore] public string Origin { get; private set; } = "";
    [JsonIgnore] public string FileName { get; private set; } = "";
    [JsonIgnore] public bool Full => Sheet.Timed || Count>0 && Marks.Count==Count;
    public static bool CanImport(string file) =>
        Path.GetExtension(file).ToLowerInvariant() is ".lrc" or ".srt" or ".vtt" or ".txt";
    public static LyricTrack Load(Song? song)
    {
        if (song==null) return new();
        string file=Path.Combine(song.Folder,"提词.json");
        var track=new LyricTrack { FileName=file };
        if (File.Exists(file))
        {
            track=Library.Load<LyricTrack>(file) ?? throw new InvalidDataException("提词.json 无法读取，请先检查歌曲文件夹。");
            track.FileName=file;
        }
        else
        {
            // Match only the precise audio basename or an explicitly named lyric file in this song.
            string? source = new [] { ".lrc", ".srt", ".vtt", ".txt" }.SelectMany(ext => new[] {
                Path.Combine(song.Folder,"歌词"+ext),
                Path.ChangeExtension(song.MusicFile,ext),
                Path.ChangeExtension(song.Source,ext)
            }).FirstOrDefault(p=>p!=null && File.Exists(p));
            if (source!=null)
            {
                track.Text=LyricSheet.ReadFile(source);
                track.Origin=source;
            }
        }
        track.backingSheet=LyricSheet.Parse(track.Text);
        track.Readings=Furigana.Load(song.Folder);
        track.LoadTiming(song.Folder);
        track.Period=Math.Clamp(track.Period,0.5,30);
        track.ShiftMs=Math.Clamp(track.ShiftMs,-120000,120000);
        track.ReferenceShiftMs??=new();
        track.ReferenceLyrics??=new();
        foreach(var pair in track.ReferenceLyrics)
        {
            try {
                var alt=LyricSheet.Parse(pair.Value);
                if(alt.Timed) track.performances[pair.Key]=alt;
            }
            catch(InvalidDataException) { /* An invalid reference must not hide the song. */ }
        }
        track.Size=Math.Clamp(track.Size,18,60);
        if(track.Marks==null || track.Sheet.Timed || track.Marks.Count>track.Count ||
           track.Marks.Where((m,i)=>!double.IsFinite(m) || i>0 && m<=track.Marks[i-1]).Any())
            track.Marks=new();
        return track;
    }
    public LyricTrack WithText(string text)
    {
        text=text.Trim();
        var sheet=LyricSheet.Parse(text);
        if (text.Length!=0 && sheet.Lines.Count==0)
            throw new InvalidDataException("没有识别到可显示的歌词，请检查文件。");
        bool same = !sheet.Timed && !backingSheet.Timed && sheet.Lines.Count==backingSheet.Lines.Count;
        var track = new LyricTrack { FileName=FileName, Text=text, backingSheet=sheet, Size=Size, Period=Period,
            Readings=Readings, ShowFurigana=ShowFurigana,
            WordSync=WordSync, WordEdits=new(WordEdits), songTiming=songTiming,
            ReferenceKey=ReferenceKey, ReferenceShiftMs=new(ReferenceShiftMs),
            ReferenceLyrics=new(ReferenceLyrics),
            Marks=same?Marks.ToList():new(), ShiftMs=text==Text.Trim() || same ? ShiftMs : 0 };
        foreach(var pair in performances) track.performances.Add(pair.Key,pair.Value);
        if (File.Exists(FileName) && text!=Text.Trim())
            File.Copy(FileName,Path.Combine(Path.GetDirectoryName(FileName)!,"提词.上一版.json"),true);
        track.Save();
        return track;
    }
    public void Save()
    {
        if (FileName.Length==0) throw new InvalidOperationException("请先选择歌曲。");
        Library.Write(FileName,this);
    }
    public double Start(int index)
    {
        double baseTime = Sheet.Timed ? Sheet.Lines[index].Seconds :
            index<Marks.Count ? Marks[index] :
            Marks.Count>0 ? Marks[^1]+(index-Marks.Count+1)*Period : index*Period;
        return baseTime+EffectiveShift;
    }
    public int At(double seconds)
    {
        if(Count==0) return -1;
        if (Sheet.Timed) return Sheet.At(Math.Round(seconds-EffectiveShift,6));
        int lo=0,hi=Count;
        while(lo<hi) {
            int mid=(lo+hi)/2;
            if(Start(mid)<=seconds) lo=mid+1;
            else hi=mid;
        }
        return lo-1;
    }
    public void Mark(double time)
    {
        if (Full) throw new InvalidOperationException("所有句子都已经有时间了。");
        double raw=time-EffectiveShift;
        if(Marks.Count>0 && raw<=Marks[^1]+.05) throw new InvalidOperationException("请播放到上一句之后再打点，或先撤销上一句。");
        Marks.Add(raw);
        try { Save(); } catch { Marks.RemoveAt(Marks.Count-1); throw; }
    }
    public void Undo()
    {
        if (Marks.Count==0) return;
        double last=Marks[^1];
        Marks.RemoveAt(Marks.Count-1);
        try { Save(); } catch { Marks.Add(last); throw; }
    }
}
