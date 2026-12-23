using System.Windows;

namespace TakeRoom;

// A rehearsal is pinned to the chosen cue. Nothing is persisted until release.
internal sealed class WordTapSession
{
    public readonly int Index;
    public readonly WordTiming Line;
    readonly List<int> points=new();
    readonly List<(int At,string Text)> units=new();
    public int Count=>points.Count;
    public int Total=>units.Count;
    public int Position=>Count<Total?units[Count].At:Line.Count;
    public string Next=>Count<Total?units[Count].Text:"收音";
    public WordTapSession(int index,WordTiming line)
    {
        Index=index; Line=line;
        int[] o=line.Offsets;
        string t=line.Text;
        for(int i=0;i<line.Count;) {
            int a=i++;
            if(WordTiming.Silent(t,o[a])) continue;
            if(char.IsAsciiLetterOrDigit(t[o[a]]))
                while(i<line.Count && (char.IsAsciiLetterOrDigit(t[o[i]])||t[o[i]] is '\'' or '’')) i++;
            units.Add((a,t[o[a]..o[i]]));
        }
    }
    public void Undo() { if(Count>0) points.RemoveAt(Count-1); }
    public int[]? Add(int ms,int start,int? next)
    {
        bool final=Count==Total;
        if(ms<start-200 || (next.HasValue && ms>next+(final?650:0)))
            throw new InvalidOperationException("请在本句范围内打点，可点「重来」重新播放这一句。");
        ms=Math.Clamp(ms,start,next??int.MaxValue);
        if(Count>0 && ms<=points[^1]+15) throw new InvalidOperationException("请在上一拍之后再按 T。");
        if(!final) { points.Add(ms); return null; }
        var times=new int[Line.Count+1];
        for(int i=0;i<Total;i++) {
            int a=units[i].At, b=i+1<Total?units[i+1].At:Line.Count;
            int end=i+1<Total?points[i+1]:ms;
            int last=b;
            while(last>a+1 && WordTiming.Silent(Line.Text,Line.Offsets[last-1])) last--;
            for(int n=a;n<b;n++) times[n]=points[i]+(int)Math.Round((end-points[i])*(Math.Min(n,last)-a)/(double)(last-a));
        }
        for(int n=0;n<units[0].At;n++) times[n]=points[0];
        times[^1]=ms;
        return times;
    }
}

public partial class Prompter
{
    void Paint()
    {
        if(currentLine==null) return;
        var timing=currentLine.Timing;
        currentLine.Paint(wordTap!=null?wordTap.Position:timing.Position(Track.RawMs(time)));
    }
    void TimingControls(WordTiming? line=null)
    {
        line??=Track.Timing(shown);
        WordOptions.Visibility=Vis(line!=null);
        RetryBtn.Visibility=Vis(wordTap!=null);
        if(wordTap is { } w) {
            Mode.Text=$"逐字校准  {w.Count} / {w.Total}";
            Hint.Text=w.Count==w.Total?"在尾音结束时再按一次 T 保存":"空格播放，在字头按 T，退格撤销";
            MarkBtn.Content=w.Count==w.Total?"T   收音并保存":$"T   {w.Next}";
            MarkBtn.IsEnabled=!locked;
            UndoBtn.IsEnabled=!locked && w.Count>0;
            return;
        }
        string sync=Track.WordSync && line!=null ? (line.Source=="按句估算"?"逐字估算":"逐字同步"):"逐句同步";
        Mode.Text=Track.Count==0?"":marking?$"打点  {Track.Marks.Count} / {Track.Count}":
            browsing!=null?"手动浏览":Track.HasAlternate?"原唱 · "+sync:
            Track.Full?sync:Track.Marks.Count>0?$"已标 {Track.Marks.Count} 句":$"{Track.Period:0.#} 秒 / 句";
        WordSource.Text="本句  ·  "+line?.Source;
        Calibrate.IsEnabled=!locked && canSeek && (Track.Sheet.Timed || Track.Full);
        Calibrate.ToolTip=Calibrate.IsEnabled?"回到本句前 1.5 秒，按 T 逐字打点，最后再按 T 记录收音。":
            "请先载入音频并完成逐句打点。录音期间不能校准。";
        ResetWord.Visibility=Vis(line?.Source=="手动校准");
        ResetWord.IsEnabled=!locked;
    }
    void StartWordTap(object sender,RoutedEventArgs e)
    {
        if(locked || !canSeek || !Track.Full || Track.Timing(shown) is not { } timing) return;
        Options.IsOpen=false;
        var session=new WordTapSession(shown,timing);
        if(session.Total==0) return;
        wordTap=session;
        browsing=null;
        RenderControls();
        double at=Math.Max(0,Track.Start(shown)-1.5);
        SeekRequest?.Invoke(at);
        Sync(time,true);
    }
    void TapWord(double seconds)
    {
        if(wordTap is not { } w) return;
        try {
            if(w.Add(Track.RawMs(seconds),Track.LineMs(w.Index),Track.NextMs(w.Index)) is { } times) {
                bool was=Track.WordSync;
                Track.WordSync=true;
                try { Track.SaveTiming(w.Index,w.Line.Text,times); }
                catch { Track.WordSync=was; throw; }
                EndMarking();
                Notify($"第 {w.Index+1} 句已校准，可在调节中还原。");
            } else { TimingControls(); Paint(); }
        }
        catch(Exception ex) { Notify(ex.Message); }
    }
    void ResetWordTap(object sender,RoutedEventArgs e)
    {
        if(locked || Track.Timing(shown) is not { Source:"手动校准" } timing) return;
        try {
            Track.SaveTiming(shown,timing.Text,null);
            Options.IsOpen=false;
            Sync(time,true);
            Notify("已恢复本句原来的时间。");
        } catch(Exception ex) { Notify(ex.Message); }
    }
}
