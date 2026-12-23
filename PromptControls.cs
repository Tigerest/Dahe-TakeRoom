using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TakeRoom;

public partial class LyricWindow : Window
{
    public LyricWindow()
    {
        InitializeComponent();
        StateChanged+=(_,_)=>{
            bool max=WindowState==WindowState.Maximized;
            Frame.Margin=new Thickness(max?SystemParameters.WindowResizeBorderThickness.Left+4:0);
            MaxBtn.Content=max?"\uE923":"\uE922";
        };
    }
    void Pin(object sender,RoutedEventArgs e)
    {
        Topmost=!Topmost;
        PinBtn.Content=Topmost?"已置顶":"置顶";
        PinBtn.Foreground=(Brush)FindResource(Topmost?"Mint":"Dim");
    }
    void Maximize(object sender,RoutedEventArgs e) =>
        WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
    void Return(object sender,RoutedEventArgs e)=>Close();
}

public partial class MainWindow
{
    readonly Prompter lyrics=new();
    LyricWindow? floatingWindow;
    bool docked;
    bool PromptOpen=>docked||floatingWindow!=null;
    void ConnectPrompter()
    {
        LyricHost.Content=lyrics;
        lyrics.EditRequest+=()=>EditLyrics();
        lyrics.ImportRequest+=()=>{
            if(Locked) return;
            StopSound(); UpdateUI();
            if(LyricEditor.SelectFile((Window?)floatingWindow??this) is string file) EditLyrics(file);
        };
        lyrics.SeekRequest+=seconds=>{
            if(seconds>End/(double)Rate) { lyrics.Notify("这句超出了当前音频时长。"); return; }
            Seek((int)Math.Round(seconds*Rate));
        };
        lyrics.FloatRequest+=FloatLyrics;
        lyrics.HideRequest+=()=>{
            floatingWindow?.Close(); SetPromptVisible(false);
        };
    }
    void LoadLyrics()
    {
        string? error=null;
        try { lyrics.SetTrack(LyricTrack.Load(song)); }
        catch(Exception ex) { lyrics.SetTrack(new LyricTrack()); error=ex.Message; }
        if(song==null) floatingWindow?.Close();
        bool show=song!=null && (Pref.ShowPrompter || lyrics.Track.Origin.Length!=0);
        SetPromptVisible(show,false);
        if(error!=null) lyrics.Notify(error);
    }
    void SetPromptVisible(bool show,bool save=true)
    {
        docked=show && song!=null && floatingWindow==null;
        if(!PromptOpen) lyrics.EndMarking();
        if(save && Pref.ShowPrompter!=PromptOpen) {
            Pref.ShowPrompter=PromptOpen; SavePrefs();
        }
        LyricHost.Visibility=ShowIf(docked);
        ListHeader.Visibility=Rows.Visibility=ShowIf(!docked);
        EmptyRows.Visibility=ShowIf(!docked&&Rows.Items.Count==0);
        WaveRow.Height=new GridLength(docked?.84:1.35,GridUnitType.Star);
        WaveRow.MinHeight=docked?148:184;
        WaveRow.MaxHeight=docked?250:370;
        PromptBtn.Background=PromptOpen?ColorOf("Mint"):new SolidColorBrush(Color.FromRgb(28,55,51));
        PromptBtn.Foreground=PromptOpen?new SolidColorBrush(Color.FromRgb(14,41,35)):ColorOf("Mint");
        UpdatePromptControls();
        if(PromptOpen) lyrics.Sync(position/(double)Rate,true);
    }
    void UpdatePromptControls()
    {
        EmptyRows.Visibility=ShowIf(!docked&&Rows.Items.Count==0);
        lyrics.SetTransport(Locked,End>0,phase==Phase.Countdown);
        if (floatingWindow is not { } win) return;
        win.SongName.Text=song?.Name??"";
        win.Phase.Text=ModeText.Text;
        win.Phase.Foreground=ModeText.Foreground;
        win.Play.Content=PlayBtn.Content;
        win.Play.IsEnabled=PlayBtn.IsEnabled;
        win.Record.Content=RecordText.Text;
        win.Record.IsEnabled=RecordBtn.IsEnabled;
    }
    void SyncPrompter()
    {
        if(!PromptOpen) return;
        lyrics.Sync(position/(double)Rate);
        if(floatingWindow is { } win)
            win.Timer.Text=phase==Phase.Countdown?"准备  "+CountText.Text:CurrentTime.Text;
    }
    void ShowLyrics(object sender,RoutedEventArgs e)
    {
        if(song==null||busy) return;
        if(floatingWindow!=null) { floatingWindow.Activate(); return; }
        SetPromptVisible(!docked);
    }
    void FloatLyrics()
    {
        if(song==null) return;
        if(floatingWindow!=null) { floatingWindow.Close(); return; }
        LyricHost.Content=null;
        var win=floatingWindow=new LyricWindow { Owner=this };
        win.Host.Content=lyrics;
        win.Play.Click+=PlayClick;
        win.Record.Click+=RecordClick;
        win.PreviewKeyDown+=Shortcut;
        win.DragOver+=FileOver;
        win.Drop+=FileDropped;
        win.Closed+=(_,_)=>{
            win.Host.Content=null;
            floatingWindow=null;
            if(closing) return;
            LyricHost.Content=lyrics;
            lyrics.SetFloating(false);
            SetPromptVisible(song!=null);
        };
        lyrics.SetFloating(true);
        SetPromptVisible(true);
        SyncPrompter();
        win.Show();
    }
    void EditLyrics(string? file=null)
    {
        if(song==null || Locked) return;
        StopSound(); UpdateUI();
        if(!PromptOpen) SetPromptVisible(true);
        if(lyrics.Track.FileName.Length==0) { lyrics.Notify("无法读取本曲提词文件，请先检查歌曲目录。"); return; }
        var dlg=new LyricEditor(song.Name+(lyrics.Track.HasAlternate?"  ·  编辑完整伴奏歌词":""),lyrics.Track,file){Owner=(Window?)floatingWindow??this};
        if(dlg.ShowDialog()!=true) return;
        lyrics.SetTrack(dlg.Track);
        UpdatePromptControls(); SyncPrompter();
        Status(dlg.Track.HasAlternate?"伴奏歌词已更新，当前显示原唱的独立提词。":
            dlg.Track.Count==0?"本曲提词已清空。":$"已保存 {dlg.Track.Count} 句。滚轮翻句，按 F 恢复跟随，按 F11 弹出大字窗。");
    }
    bool LyricShortcut(KeyEventArgs e)
    {
        if (song==null||Keyboard.Modifiers!=ModifierKeys.None) return false;
        if(e.Key==Key.F11) { if(!e.IsRepeat) FloatLyrics(); return true; }
        if(e.Key==Key.L) {
            if(!e.IsRepeat) {
                if(floatingWindow!=null) { floatingWindow.Close(); SetPromptVisible(false); }
                else ShowLyrics(this,e);
            }
            return true;
        }
        if(!PromptOpen) return false;
        switch(e.Key)
        {
            case Key.Up: lyrics.Browse(-1); return true;
            case Key.Down: lyrics.Browse(1); return true;
            case Key.F: lyrics.ClearBrowse(); return true;
            case Key.T when lyrics.Marking:
                if(!e.IsRepeat) lyrics.Tap((phase==Phase.Playing?engine.PositionFrame:position)/(double)Rate);
                return true;
            case Key.Back when lyrics.Marking: if(!e.IsRepeat) lyrics.RemoveMark(); return true;
            default: return false;
        }
    }
}
