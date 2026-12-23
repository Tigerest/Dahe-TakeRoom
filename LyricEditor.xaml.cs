using Microsoft.Win32;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TakeRoom;

public partial class LyricEditor : Window
{
    public LyricTrack Track { get; private set; }
    public LyricEditor(string name,LyricTrack track,string? path=null)
    {
        Track=track;
        InitializeComponent();
        SongName.Text=name;
        Words.Text=track.Text;
        Inspect();
        if(path!=null) Read(path);
        Loaded+=(_,_)=>{ Words.Focus(); if(path==null) Words.SelectAll(); };
    }
    void Report(string info,bool error=false)
    {
        Info.Foreground=(Brush)FindResource(error?"Coral":"Mint"); Info.Text=info;
    }
    void Inspect()
    {
        var current=Words.Text;
        Hint.Visibility=string.IsNullOrWhiteSpace(current)?Visibility.Visible:Visibility.Collapsed;
        try
        {
            var sheet=LyricSheet.Parse(current);
            int count=sheet.Lines.Count;
            bool clear=string.IsNullOrWhiteSpace(current)&&Track.Count>0;
            SaveBtn.IsEnabled=count>0||clear;
            SaveBtn.Content=clear?"清空提词":"保存并显示";
            if(count==0) { Report(clear?"将清空当前歌曲的提词，上一版会保留在歌曲文件夹。":"请粘贴或导入歌词。"); return; }
            string note=sheet.Timed?$"已识别时间轴  ·  {count} 句  ·  首句 {Item.Stamp(sheet.Lines[0].Seconds)}":
                $"纯文本  ·  {count} 句  ·  保存后可调速或逐句打点";
            int tagged=sheet.Lines.Count(c=>c.HasWordTime);
            if(tagged>0) note+=$"  ·  {tagged} 句含字级时间";
            if(Track.Marks.Count>0) note+=sheet.Timed||count!=Track.Count?"  ·  原打点将备份":"  ·  保留打点";
            Report(note);
        }
        catch(Exception ex) { SaveBtn.IsEnabled=false; Report(ex.Message,true); }
    }
    void Changed(object sender,RoutedEventArgs e) { if(IsInitialized) Inspect(); }
    void Read(string path)
    {
        try {
            var text=LyricSheet.ReadFile(path);
            if(LyricSheet.Parse(text).Lines.Count==0) throw new InvalidDataException("文件中没有可显示的歌词。");
            Words.Text=text; Words.CaretIndex=0; Words.ScrollToHome();
        }
        catch(Exception ex) { Report(ex.Message,true); }
    }
    public static string? SelectFile(Window owner)
    {
        var picker=new OpenFileDialog{Title="选择歌词文件", Filter="歌词和字幕|*.lrc;*.txt;*.srt;*.vtt"};
        return picker.ShowDialog(owner)==true?picker.FileName:null;
    }
    void Pick(object sender,RoutedEventArgs e) { if(SelectFile(this) is string file) Read(file); }
    void Paste(object sender,RoutedEventArgs e)
    {
        try {
            string text=Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text)) { Report("剪贴板里还没有文字。",true); return; }
            Words.Text=text; Words.ScrollToHome(); Words.Focus();
        } catch(Exception ex) { Report(ex.Message,true); }
    }
    void Save(object sender,RoutedEventArgs e)
    {
        if(!SaveBtn.IsEnabled) return;
        try { Track=Track.WithText(Words.Text); DialogResult=true; }
        catch(Exception ex) { Report(ex.Message,true); }
    }
    void Keys(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.Control) { e.Handled=true; Save(this,e); }
    }
    void DragFile(object sender,DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled=true; e.Effects=DragDropEffects.Copy;
    }
    void DropFile(object sender,DragEventArgs e)
    {
        if(e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled=true;
        if(files.Length==1&&LyricTrack.CanImport(files[0])) Read(files[0]);
        else Report("一次拖入一个 LRC、TXT、SRT 或 VTT 文件。",true);
    }
}
