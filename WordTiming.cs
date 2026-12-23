using System.Globalization;
using System.Text.Json.Serialization;

namespace TakeRoom;

// Times are absolute on the unshifted song clock. One boundary per text element,
// plus a final release, so an instrumental gap never stretches the last vowel.
public sealed record WordRow(int StartMs, string Text, int[] Times, string? ReferenceKey=null);

internal sealed class WordTiming
{
    public string Text { get; }
    public int[] Offsets { get; }
    public int[] Times { get; }
    public string Source { get; }
    public int Count => Offsets.Length-1;
    public int IndexAt(int ms) {
        int lo=0,hi=Times.Length;
        while(lo<hi) {
            int m=(lo+hi)/2;
            if(Times[m]<=ms) lo=m+1;
            else hi=m;
        }
        return lo-1;
    }
    public double Position(int ms)
    {
        int i=IndexAt(ms);
        return i<0 ? 0 : i>=Count ? Count : i+(ms-Times[i])/(double)(Times[i+1]-Times[i]);
    }
    WordTiming(string text,int[] offsets,int[] times,string source)
        => (Text,Offsets,Times,Source)=(text,offsets,times,source);
    internal static int[] Split(string text) => StringInfo.ParseCombiningCharacters(text).Append(text.Length).ToArray();
    internal static bool Silent(string text,int i)
    {
        if(char.IsWhiteSpace(text,i) || char.IsPunctuation(text,i) || "♪♫…".Contains(text[i])) return true;
        // Readings such as 能力（チカラ） do not introduce additional sung syllables.
        static bool Kana(char c) => c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ' or 'ー' or 'ゝ' or 'ゞ';
        if(!Kana(text[i])) return false;
        int left=i-1,right=i+1;
        while(left>=0 && i-left<=64 && Kana(text[left])) left--;
        if(left<1 || text[left]!='（' || text[left-1] is not (>= '㐀' and <= '鿿' or '々')) return false;
        while(right<text.Length && right-left<=64 && Kana(text[right])) right++;
        return right<text.Length && text[right]=='）';
    }
    static double Weight(string text,int i)
    {
        char c=text[i];
        if(Silent(text,i)) return 0;
        if(char.IsAsciiLetterOrDigit(c)) return .37;
        if("ゃゅょぁぃぅぇぉャュョァィゥェォ".Contains(c)) return .24;
        return 1;
    }

    // Distribute only the gaps between actual timestamp anchors. For a plain
    // line the whole span is estimated. UI explicitly distinguishes this case.
    public static WordTiming Create(Cue line,int start,int? next,int fallback,WordRow? tapped,WordRow? file)
    {
        string text=line.Text.Split('\n',2)[0];
        var offsets=Split(text);
        int n=offsets.Length-1;
        bool Valid(WordRow? r) {
            if(r==null || r.Times==null || r.Times.Length!=n+1 || r.StartMs!=start || r.Text!=text) return false;
            int[] a=r.Times;
            if(a[0]<start || a[^1]<=a[0] || a[^1]>(next??start+300000)) return false;
            for(int i=1;i<a.Length;i++) if(a[i]<a[i-1]) return false;
            return true;
        }
        if(Valid(tapped)) return new(text,offsets,tapped!.Times,"手动校准");
        var marks=new SortedDictionary<int,int>();
        foreach(var (index,ms) in line.Anchors)
        {
            if(index>text.Length || ms<start || next.HasValue && ms>next) continue;
            int i=Array.BinarySearch(offsets,index);
            if(i>=0) marks[i]=ms;
        }
        bool tagged=marks.Count>1 || marks.Count==1 && !marks.ContainsKey(0);
        if(!tagged && Valid(file)) return new(text,offsets,file!.Times,"随曲时间轴");
        int[] result=new int[n+1];
        var weight=new double[n+1];
        for(int i=0;i<n;i++) weight[i+1]=weight[i]+Weight(text,offsets[i]);
        int naturalEnd=start+Math.Min(30000,(int)(1300+weight[n]*520));
        int end=line.EndMs>start ? line.EndMs.Value :
            next.HasValue ? Math.Min(next.Value,naturalEnd) : start+fallback;
        if(next.HasValue) end=Math.Min(next.Value,end);
        marks.TryAdd(0,start);
        var last=marks.Last();
        if(last.Key<n && end<=last.Value)
            end=Math.Min(next??int.MaxValue,last.Value+Math.Max(260,(int)((weight[n]-weight[last.Key])*390)));
        marks.TryAdd(n,end);
        int a=0;
        foreach(var (b,time) in marks)
        {
            result[b]=time;
            double total=weight[b]-weight[a];
            for(int j=a+1;j<b;j++) {
                double part=total>0 ? (weight[j]-weight[a])/total : (double)(j-a)/(b-a);
                result[j]=result[a]+(int)Math.Round(part*(time-result[a]));
            }
            a=b;
        }
        return new(text,offsets,result,tagged?"内嵌时间轴":"按句估算");
    }
}

public sealed partial class LyricTrack
{
    public bool WordSync { get; set; } = true;
    public List<WordRow> WordEdits { get; set; } = new();
    Dictionary<(string?,int,string),WordRow> songTiming=new();
    internal string? WordKey=>HasAlternate?ReferenceKey:null;
    internal int RawMs(double seconds)=>(int)Math.Round(seconds*1000)-ShiftMs-ReferenceOffset;
    internal int LineMs(int index)=>RawMs(Start(index));
    internal int? NextMs(int index)=>index+1<Count?LineMs(index+1):null;
    void LoadTiming(string folder)
    {
        WordEdits??=new();
        WordEdits.RemoveAll(x=>x==null||string.IsNullOrWhiteSpace(x.Text)||x.Times==null);
        var path=Path.Combine(folder,"逐字.json");
        if(!File.Exists(path)) return;
        try {
            if(new FileInfo(path).Length>16*1024*1024 || Library.Load<List<WordRow>>(path) is not {} file) return;
            foreach(var row in file)
                if(row is { Text.Length: >0,Times.Length: >1 })
                    songTiming[(row.ReferenceKey,row.StartMs,row.Text)]=row;
        } catch(Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    internal WordTiming? Timing(int index)
    {
        if(index<0 || index>=Count) return null;
        var line=Sheet.Lines[index];
        if(!LyricSheet.Vocal(line.Text)) return null;
        int start=LineMs(index);
        string text=line.Text.Split('\n',2)[0];
        var edited=WordEdits.LastOrDefault(r=>r.ReferenceKey==WordKey && r.StartMs==start && r.Text==text);
        return WordTiming.Create(line,start,NextMs(index),(int)Math.Round(1000*Period),edited,
            songTiming.GetValueOrDefault((WordKey,start,text)));
    }
    internal void SaveTiming(int i,string text,int[]? times)
    {
        int start=LineMs(i);
        var prior=WordEdits;
        WordEdits=prior.Where(r=>r.ReferenceKey!=WordKey || r.StartMs!=start || r.Text!=text).ToList();
        if(times!=null) WordEdits.Add(new WordRow(start,text,times,WordKey));
        try { Save(); } catch { WordEdits=prior; throw; }
    }
}
