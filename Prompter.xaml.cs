using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TakeRoom;

public partial class Prompter : UserControl
{
    public event Action? EditRequest, ImportRequest, FloatRequest, HideRequest;
    public event Action<double>? SeekRequest;
    public LyricTrack Track { get; private set; } = new();
    readonly DispatcherTimer toastTimer=new() { Interval=TimeSpan.FromSeconds(2.5) };
    bool floating, marking, locked, canSeek, preparing, beforeEntry;
    int? browsing;
    LyricSheet? displayedSheet;
    KaraokeLine? currentLine;
    WordTapSession? wordTap;
    int shown=-1;
    double time;
    public int Current => shown;
    public bool Marking => marking || wordTap!=null;
    public Prompter()
    {
        InitializeComponent();
        toastTimer.Tick+=(_,_)=>{ Toast.Visibility=Visibility.Collapsed; toastTimer.Stop(); };
        Loaded+=(_,_)=>Draw(false);
    }
    static Visibility Vis(bool visible)=>visible ? Visibility.Visible : Visibility.Collapsed;
    Brush Ink(string name)=>(Brush)FindResource(name);
    public void SetTrack(LyricTrack track)
    {
        Track=track;
        shown=-1; marking=false; browsing=null; wordTap=null; currentLine=null;
        Options.IsOpen=false;
        Toast.Visibility=Visibility.Collapsed;
        Stage.Children.Clear();
        RenderControls(); Sync(0,true);
    }
    public void SetFloating(bool value)
    {
        floating=value;
        PopLabel.Text=value?"嵌入":"弹出";
        RenderControls(); Draw(false);
    }
    public void SetTransport(bool editingLocked,bool seekAvailable,bool countIn)
    {
        locked=editingLocked; canSeek=seekAvailable; preparing=countIn;
        if (locked && Marking) { marking=false; wordTap=null; shown=-1; }
        RenderControls();
    }
    public void ClearBrowse()
    {
        if (browsing==null) return;
        browsing=null; RenderControls(); Sync(time,true);
    }
    void RenderControls()
    {
        bool any=Track.Count>0;
        Empty.Visibility=Vis(!any);
        WordBtn.Visibility=Vis(any&&!Marking);
        WordBtn.Foreground=Ink(Track.WordSync?"Mint":"Dim");
        WordBtn.Background=Track.WordSync?new SolidColorBrush(Color.FromRgb(28,55,51)):Brushes.Transparent;
        WordBtn.Content=Track.WordSync?"逐字":"逐句";
        RubyBtn.Visibility=Vis(any && !Marking && Track.Readings.Count>0);
        RubyBtn.Foreground=Ink(Track.ShowFurigana?"Mint":"Dim");
        Follow.Visibility=Vis(any&&!Marking);
        Follow.Content=browsing==null?"自动跟随":"恢复跟随";
        Follow.Foreground=Ink(browsing==null?"Mint":"Coral");
        TapMode.Visibility=Vis(any && (!Track.Sheet.Timed || wordTap!=null));
        TapMode.IsEnabled=UndoBtn.IsEnabled=!locked;
        TapMode.Content=wordTap!=null?"取消校准":marking?"结束打点":"逐句打点";
        Settings.Visibility=Progress.Visibility=Vis(any&&!Marking);
        EditBtn.Visibility=Vis(any && wordTap==null);
        EditBtn.IsEnabled=OpenFile.IsEnabled=PasteText.IsEnabled=!locked;
        MarkBar.Visibility=UndoBtn.Visibility=Vis(Marking);
        UndoBtn.IsEnabled=Track.Marks.Count>0;
        MarkBtn.IsEnabled=!Track.Full;
        Hint.Text=Track.Full?"全部打点已保存，结束打点即可跟唱":"空格播放，在每句开头按 T，时间自动保存";
        MarkBtn.Content=Track.Full?"已完成":$"T   标记第 {Track.Marks.Count+1} 句";
        TimingControls();
        SizeLabel.Text=$"{Track.Size}";
        PeriodLabel.Text=$"{Track.Period:0.0#} 秒";
        ShiftTitle.Text=Track.ReferenceKey==null?"歌词偏移":"仅此原唱";
        ShiftLabel.Content=$"{Track.Adjustment/1000d:+0.0;-0.0;0.0} 秒";
        PeriodRow.Visibility=Vis(!Track.Full);
    }
    public void Sync(double seconds,bool force=false)
    {
        time=seconds;
        if(displayedSheet!=Track.Sheet) {
            displayedSheet=Track.Sheet; shown=-1; currentLine=null; wordTap=null; force=true;
            Stage.Children.Clear();
            RenderControls();
        }
        if (Track.Count==0) {
            CueInfo.Text=""; EntryGuide.Visibility=Visibility.Collapsed; beforeEntry=false;
            return;
        }
        int now=Track.At(seconds);
        // Derive the cue from media time, including both offsets. Never start a second clock.
        int first=Track.FirstVocal;
        bool timed=first>=0 && (Track.Sheet.Timed || first<Track.Marks.Count);
        double remaining=timed ? Math.Round(Track.Start(first)-seconds,6) : 0;
        bool preview=!Marking && browsing==null && remaining>0;
        if(preview!=beforeEntry) { beforeEntry=preview; force=true; }
        bool counting=preview && !preparing && remaining<=3;
        EntryGuide.Visibility=Vis(counting);
        if(counting) {
            EntryNumber.Text=Math.Ceiling(remaining).ToString();
            EntryLeft.Width=EntryRight.Width=78*(1-remaining/3);
        }
        int index=wordTap?.Index??(preview?first:marking?Math.Min(Track.Marks.Count,Track.Count-1):browsing??Math.Max(0,now));
        double? nextTime=preview ? Track.Start(first) : now+1<Track.Count ? Track.Start(now+1) : null;
        var info=$"{index+1} / {Track.Count}";
        if(!Marking && browsing==null && nextTime is double next) {
            double left=Math.Max(0,next-seconds);
            if(counting) info+="   准备开唱";
            else if(preview || now==-1 || left>=6) info+=(preview||now<0?"   开唱 ":"   下句 ")+(left>60?Item.Stamp(left):$"{left:0.0}s");
            else if(left<=4) info+=$"   ·   {left:0.0}s";
        }
        CueInfo.Text=Marking?"":info;
        var start=Track.Start(index);
        var end=index+1<Track.Count ? Track.Start(index+1) : start+Track.Period;
        Meter.Width=Progress.ActualWidth*Math.Clamp((time-start)/Math.Max(.01,end-start),0,1);
        if(!force && shown==index) { Paint(); return; }
        int delta=index-shown;
        bool animate=!force && shown>=0 && Math.Abs(delta)==1;
        shown=index;
        Draw(animate,delta);
    }
    void ResizeStage(object sender,SizeChangedEventArgs e) => Sync(time,true);
    void Draw(bool animate,int delta=0)
    {
        Stage.Children.Clear();
        currentLine=null;
        double w=Stage.ActualWidth,h=Stage.ActualHeight;
        if(shown<0||shown>=Track.Count||w<10||h<10) return;
        double font=Track.Size*(floating ? 1.48 : 1);
        if(floating && h>540) font*=1.18;
        // Equal space above and below the active cue, with room for a two-line translation.
        bool annotated=Track.ShowFurigana && Track.Readings.Count>0;
        var timing=Track.Timing(shown);
        if(timing!=null && (wordTap!=null || Track.WordSync && !beforeEntry && !marking && browsing==null))
            currentLine=new KaraokeLine(timing,Ink("Coral"),Ink("Mint"),Ink("Ink"),Ink("Dim"));
        TimingControls(timing);
        double fontLimit=Math.Max(16,h/(annotated ? 4.98 : Track.Sheet.Lines[shown].Text.Contains('\n') ? 3.55 : 2.95));
        font=Math.Min(font,fontLimit);
        double contextFont=font*(floating?.69:.70);
        double width=Math.Max(10,w-34);
        double Add(int i,double anchor,int direction)
        {
            bool hot=i==shown;
            string words=Track.Sheet.Lines[i].Text;
            double size=hot?font:contextFont;
            var ink=Ink(hot&&!beforeEntry?"Coral":i<shown?"Muted":"Ink");
            FrameworkElement label=annotated && Track.Readings.TryGetValue(words,out var parts)
                ? Furigana.Line(parts,size,hot,ink,Ink(hot?"Mint":i<shown?"Muted":"Dim"),hot?currentLine:null)
                : new TextBlock {
                Text=words, TextAlignment=TextAlignment.Center, Foreground=ink,
                FontSize=size, FontWeight=hot?FontWeights.Bold:FontWeights.Normal,
                TextWrapping=TextWrapping.Wrap, MaxWidth=width*1.12, TextTrimming=TextTrimming.None
            };
            if(hot && label is TextBlock plain) currentLine?.Bind(plain);
            label.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            double bandHeight=Math.Min(label.DesiredSize.Height*Math.Min(1,width/Math.Max(1,label.DesiredSize.Width)),h*(hot?.56:.38));
            var box=new Viewbox { Stretch=Stretch.Uniform, StretchDirection=StretchDirection.DownOnly, Child=label,
                Width=width, Height=Math.Max(1,bandHeight), HorizontalAlignment=HorizontalAlignment.Center };
            double gap=annotated?Math.Min(font*.32,Math.Max(2,(h-font*4.42)/3)):Math.Min(font*.37,Math.Max(3,(h-3*bandHeight)/4));
            double top=direction switch { -1=>anchor-bandHeight-gap, 1=>anchor+gap, _=>anchor-bandHeight/2 };
            if(!hot && (top<0 || top+bandHeight>h)) return direction<0 ? -1 : h+1;
            double alpha=hot?1:Math.Abs(shown-i)==1?(i>shown?.83:.75):Math.Max(.12,.57-Math.Abs(i-shown)*.09);
            var hit=new Border { Background=Brushes.Transparent, Child=box, Width=width,
                Opacity=alpha,Cursor=Cursors.Hand,Tag=i, ToolTip=$"{Item.Stamp(Track.Start(i))}   {words}" };
            hit.MouseLeftButtonUp+=LineClick;
            Canvas.SetLeft(hit,17);
            Canvas.SetTop(hit,top);
            Stage.Children.Add(hit);
            if(animate)
            {
                var slide=new TranslateTransform();
                hit.RenderTransform=slide;
                slide.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(delta*font*.82,0,TimeSpan.FromMilliseconds(168)){
                    EasingFunction=new QuadraticEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop
                });
            }
            return direction<0?top:top+bandHeight;
        }
        double bottom=Add(shown,h/2,0);
        double upper=h-bottom;
        if(beforeEntry) {
            // Fit in the blank space above the actual measured lyric, including translations.
            double height=Math.Min(floating ? 92 : 64,upper*.84);
            EntryGuide.Height=height;
            EntryGuide.Margin=new Thickness(0,(upper-height)/2,0,0);
        }
        else for(int i=shown-1;i>=0&&upper>0;i--) upper=Add(i,upper,-1);
        for(int i=shown+1;i<Track.Count&&bottom<h;i++) bottom=Add(i,bottom,1);
        Paint();
    }
    void LineClick(object sender, MouseButtonEventArgs e)
    {
        if(Marking) return;
        int i=(int)((Border)sender).Tag;
        if(canSeek && !locked)
        {
            browsing=null; RenderControls();
            SeekRequest?.Invoke(Math.Max(0,Track.Start(i)));
        }
        else BrowseTo(i);
        e.Handled=true;
    }
    void BrowseTo(int i)
    {
        if(Track.Count==0 || Marking) return;
        browsing=Math.Clamp(i,0,Track.Count-1); RenderControls(); Sync(time,true);
    }
    public void Browse(int delta)=>BrowseTo(shown+delta);
    void Resume(object sender,RoutedEventArgs e)
    {
        if(browsing==null) BrowseTo(shown);
        else ClearBrowse();
    }
    void Wheel(object sender,MouseWheelEventArgs e)
    {
        if(Marking) { e.Handled=true; return; }
        if(Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) Change("size"+(e.Delta>0?"+":"-"));
        else Browse(e.Delta>0?-1:1);
        e.Handled=true;
    }
    void ShowOptions(object sender,RoutedEventArgs e)=>Options.IsOpen=!Options.IsOpen;
    void Adjust(object sender,RoutedEventArgs e)=>Change((string)((Button)sender).Tag);
    public void Change(string key)
    {
        if(Track.Count==0) return;
        int side=key.EndsWith('+')?1:-1;
        int step=Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)?1000:100;
        if(key=="kana") Track.ShowFurigana=!Track.ShowFurigana;
        if(key=="words") Track.WordSync=!Track.WordSync;
        if(key.StartsWith("size")) Track.Size=Math.Clamp(Track.Size+side*2,18,60);
        if(key.StartsWith("period")) Track.Period=Math.Clamp(Math.Round(Track.Period+side*.25,2),.5,30);
        if(key.StartsWith("shift")) Track.Adjustment=key=="shift0"?0:Math.Clamp(Track.Adjustment+side*step,-120000,120000);
        try { Track.Save(); }
        catch(Exception ex) { Notify(ex.Message); }
        RenderControls(); Sync(time,true);
    }
    public void Notify(string text)
    {
        Message.Text=text; Toast.Visibility=Visibility.Visible;
        toastTimer.Stop(); toastTimer.Start();
    }
    void ToggleMark(object sender,RoutedEventArgs e)
    {
        if(wordTap!=null) { EndMarking(); return; }
        if(locked || Track.Sheet.Timed || Track.Count==0) return;
        marking=!marking; browsing=null;
        RenderControls(); Sync(time,true);
    }
    public void Tap(double seconds)
    {
        if(wordTap!=null && !locked) { TapWord(seconds); return; }
        if(!marking||locked||Track.Full) return;
        try {
            Track.Mark(seconds);
            RenderControls(); Sync(seconds);
        }
        catch(Exception ex) { Notify(ex.Message); }
    }
    public void RemoveMark()
    {
        if(wordTap!=null && !locked) { wordTap.Undo(); TimingControls(); Paint(); return; }
        if(!marking||locked) return;
        try { Track.Undo(); RenderControls(); Sync(time,true); }
        catch(Exception ex) { Notify(ex.Message); }
    }
    public void EndMarking()
    {
        if(!Marking) return;
        marking=false; wordTap=null; RenderControls(); Sync(time,true);
    }
    void Stamp(object sender,RoutedEventArgs e) => Tap(time);
    void Undo(object sender,RoutedEventArgs e) => RemoveMark();
    void Import(object sender,RoutedEventArgs e)=>ImportRequest?.Invoke();
    void Edit(object sender,RoutedEventArgs e)=>EditRequest?.Invoke();
    void Float(object sender,RoutedEventArgs e)=>FloatRequest?.Invoke();
    void HidePanel(object sender,RoutedEventArgs e)=>HideRequest?.Invoke();
}
