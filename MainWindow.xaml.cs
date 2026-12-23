using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace TakeRoom;

public partial class MainWindow : Window
{
    const int Rate = 48000;
    enum Phase { Idle, Playing, Meter, Countdown, Recording }
    record InputChannel(int Index, string Name);
    readonly AudioEngine engine = new();
    readonly Library library;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly Stopwatch countdown = new();
    Preferences Pref => library.Prefs;
    Phase phase;
    Song? song;
    Item? active;
    AudioGroup group;
    List<Item> allRows=new();
    Recording? pending;
    float[]? backing, vocal, master;
    int position;
    bool ready, busy, selecting, adjusting, closing, missingBacking;
    double meterDb = -60, takePeak, masterDb = -6;
    Endpoint? Mic => Input.SelectedItem as Endpoint;
    Endpoint? Speakers => Output.SelectedItem as Endpoint;
    InputChannel? Channel => Channels.SelectedItem as InputChannel;
    Recording? Take => active?.Take;
    string PlaybackKind => active?.IsReference==true ? "原唱" : "成品";
    int Offset => Take?.VoiceFrame ?? 0;
    int SongPosition => Math.Max(0,position-lyrics.Track.ReferenceOffset*48);
    int End => Math.Max((master ?? backing)?.Length/2 ?? 0, vocal==null ? 0 : Offset+vocal.Length/2);
    bool Locked => busy || phase is Phase.Recording or Phase.Countdown;
    static float Gain(double db) => db<=-60 ? 0 : (float)Math.Pow(10,db/20);
    static Visibility ShowIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    Brush ColorOf(string key) => (Brush)FindResource(key);

    public MainWindow(Library library)
    {
        this.library = library;
        InitializeComponent();
        VersionLabel.Text="v"+ReleaseUpdate.Current;
        ConnectPrompter();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height-12);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width-12);
        StateChanged += (_,_) => {
            Frame.Margin = WindowState==WindowState.Maximized ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left+4) : new Thickness(0);
            MaxBtn.Content = WindowState==WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Meter.SizeChanged += (_,_) => {
            WarnMark.Margin = new Thickness(Meter.ActualWidth*.8,0,0,0);
            HotMark.Margin = new Thickness(Meter.ActualWidth*.95,0,0,0);
        };
        Wave.Seek += Seek;
        timer.Tick += Tick;
    }
    async void OnLoad(object sender, RoutedEventArgs e)
    {
        if (ready) return;
        ready = true;
        PreRoll.SelectedIndex = Pref.CountIn switch { 0=>0,1=>1,5=>3,_=>2 };
        ReadDevices();
        timer.Start();
        await Guard(()=>LoadLibrary(Pref.LastSong));
    }
    void Status(string message, bool warning=false)
    {
        Note.Text=message;
        Note.Foreground = warning ? ColorOf("Coral") : ColorOf("Dim");
    }
    void SavePrefs()
    {
        try { Library.Write(library.SettingsFile, Pref); }
        catch(Exception ex) { Status("设置未保存 · "+ex.Message,true); }
    }
    async Task Guard(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        try { UpdateUI(); await action(); }
        catch (Exception ex) {
            if (phase != Phase.Recording) StopSound();
            Status(ex.GetBaseException().Message,true);
        }
        finally { busy = false; UpdateUI(); }
        if (closing && !Locked) Close();
    }
    void ReadDevices()
    {
        selecting = true;
        try
        {
            var ins = AudioEngine.Devices(true);
            var outs = AudioEngine.Devices(false);
            Input.ItemsSource = ins;
            Output.ItemsSource = outs;
            Input.SelectedItem=ins.FirstOrDefault(d=>d.Id==Pref.Input) ?? ins.FirstOrDefault();
            Output.SelectedItem=outs.FirstOrDefault(d=>d.Id==Pref.Output) ?? outs.FirstOrDefault();
            FillChannels(Mic?.Id==Pref.Input ? Pref.Channel : 0);
        }
        catch(Exception ex) { Status(ex.Message,true); }
        finally { selecting=false; }
    }
    void FillChannels(int preferred)
    {
        var n = Mic?.Channels ?? 0;
        var all = Enumerable.Range(0,n).Select(i=>new InputChannel(i,n==1 ? "单声道" : $"输入 {i+1}")).ToList();
        if (n>1) all.Add(new(-1,"合为单声道"));
        Channels.ItemsSource = all;
        Channels.SelectedItem = all.FirstOrDefault(x=>x.Index==preferred) ?? all.FirstOrDefault();
    }
    void InputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || selecting) return;
        StopSound();
        selecting=true; FillChannels(0); selecting=false;
        Pref.Input=Mic?.Id; Pref.Channel=0; SavePrefs(); UpdateUI();
        Status("已切换输入。点「试麦」检查音量和声道。");
    }
    void ChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || selecting || Channel==null) return;
        bool testing = phase==Phase.Meter;
        StopSound();
        Pref.Input=Mic?.Id; Pref.Channel=Channel.Index; SavePrefs(); UpdateUI();
        if (testing) TestMic(sender,e);
    }
    void OutputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || selecting) return;
        StopSound(); Pref.Output=Speakers?.Id; SavePrefs(); UpdateUI();
        Status("已切换回放设备。录歌时建议使用有线耳机。");
    }
    void RefreshDevices(object sender,RoutedEventArgs e)
    {
        StopSound(); Status("已刷新音频设备。");
        ReadDevices(); UpdateUI();
    }
    void DelayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || PreRoll.SelectedItem is not ComboBoxItem item) return;
        Pref.CountIn=int.Parse(item.Tag.ToString()!); SavePrefs();
    }
    void UpdateUI()
    {
        bool free = !Locked, has=song!=null, live=phase==Phase.Recording, play=phase==Phase.Playing;
        bool count=phase==Phase.Countdown, test=phase==Phase.Meter;
        Imports.IsEnabled=Songs.IsEnabled=Rows.IsEnabled=RefreshSongs.IsEnabled=free;
        InstallSkillBtn.IsEnabled=UpdateBtn.IsEnabled=free;
        Input.IsEnabled=Output.IsEnabled=Channels.IsEnabled=RefreshAudio.IsEnabled=PreRoll.IsEnabled=free;
        RenameBtn.IsEnabled=AddMixBtn.IsEnabled=OriginalBtn.IsEnabled=ListenTabs.IsEnabled=free && has;
        TrashBtn.IsEnabled=free && song?.Deleted.Count>0;
        PromptBtn.IsEnabled=has && !busy;
        RenameBtn.Visibility=FolderBtn.Visibility=ShowIf(has);
        TitleText.Text=song?.Name ?? "开始录歌";
        TitleText.ToolTip=song?.MusicFile ?? "清唱";
        FolderBtn.IsEnabled=has;
        TestBtn.IsEnabled=free && Mic!=null;
        TestBtn.Content=test ? "结束" : "试麦";
        TestBtn.Foreground=ColorOf(test?"Mint":"Ink");
        ModeText.Text= live ? "正在录音" : count ? "倒计时" : busy ? "处理中" : test ? "试麦中" :
            play ? "播放中" : Mic==null ? "无输入设备" : master!=null ? PlaybackKind+"试听" : !has ? "等待导入" : missingBacking ? "伴奏缺失" : "准备就绪";
        ModePill.Background = new SolidColorBrush(live||count ? Color.FromRgb(66,37,38) : Color.FromRgb(32,42,42));
        ModeText.Foreground=ColorOf(live||count||Mic==null||missingBacking?"Coral":"Mint");
        RecordBtn.IsEnabled=!busy && (live||count|| (Mic!=null && !missingBacking && (backing==null||Speakers!=null)));
        RecordText.Text=live ? "停止并保存" : count ? "取消录音" : "开始录音";
        RecordMark.CornerRadius=new CornerRadius(live||count?2:7);
        PlayBtn.Content=play ? "\uE769" : "\uE768";
        PlayBtn.IsEnabled=free && Speakers!=null && End>0;
        RewindBtn.IsEnabled=free && End>0;
        Wave.CanSeek=free;
        Countdown.Visibility=ShowIf(count);
        EmptyMusic.Visibility=ShowIf(backing==null && master==null);
        EmptyMusic.Text=missingBacking ? "伴奏文件不可用，检查文件路径后刷新" : has ? "清唱模式   ·   只录麦克风" : "拖入伴奏文件，或直接开始清唱";
        EmptyVoice.Visibility=ShowIf(vocal==null && !live && !count);
        EmptyVoice.Text=master!=null ? $"正在试听{PlaybackKind}   ·   录音时会切回{(backing==null?"清唱":"伴奏")}" : "录音后，这里会显示人声波形";
        MusicLabel.Text=master==null?"伴奏":PlaybackKind;
        Music.IsEnabled=!busy && (backing!=null || master!=null);
        Voice.IsEnabled=free && vocal!=null;
        DryBtn.Visibility=ShowIf(active!=null);
        DryBtn.IsEnabled=free;
        DryBtn.Content=backing==null ? "回到清唱" : "只听伴奏";
        NudgePanel.Visibility=ShowIf(Take!=null && group==AudioGroup.Take);
        NudgePanel.IsEnabled=free;
        OffsetText.Content=$"{Take?.NudgeMs??0:+0;-0;0} ms";
        ExportBtn.Foreground=ColorOf(Take is {PreviewCurrent:false}?"Coral":"Dim");
        EmptyRows.Visibility=ShowIf(Rows.Items.Count==0);
        UpdatePromptControls();
        MeterLabel.Text=play?"输出电平":"输入电平";
        if (!play && !live && !test) { meterDb=-60; MeterBar.Width=0; DbValue.Text="— dBFS"; DbValue.Foreground=ColorOf("Dim"); }
        UpdateTime();
    }
    void UpdateTime()
    {
        CurrentTime.Text=$"{Item.Stamp(position/(double)Rate)}.{position/(Rate/10)%10}";
        TotalTime.Text=phase==Phase.Recording && backing==null ? "" : "/ "+Item.Stamp(End/(double)Rate);
        Wave.SetCursor(position);
        SyncPrompter();
    }
    Item? VisibleRow(string? path) => Rows.Items.Cast<Item>().FirstOrDefault(
        x=>string.Equals(x.Path,path,StringComparison.OrdinalIgnoreCase));
    void ShowGroup(string? selected)
    {
        selecting = true;
        try
        {
            void Tab(Button button,string text,string color,string background)
            {
                var kind=(AudioGroup)button.Tag;
                bool current=kind==group;
                button.Content=$"{text}  {allRows.Count(x=>x.Group==kind)}";
                button.Foreground=current ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)) : ColorOf("Dim");
                button.Background=current ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(background)) : Brushes.Transparent;
                button.FontWeight=current ? FontWeights.Bold : FontWeights.Normal;
            }
            Tab(TakesTab,"录音","#FF8C7F","#3E272A");
            Tab(MastersTab,"成品","#7EE3CC","#18332F");
            Tab(ReferencesTab,"原唱","#CFB5FF","#322846");
            EmptyRows.Text=group switch {
                AudioGroup.Master => "暂无成品。点「添加成品」，或将文件放入本曲的「后期」目录后刷新。",
                AudioGroup.Reference => "暂无原唱。点右上角「添加原唱」导入参考音频或视频。",
                _ => "录完自动保存，每一遍都会留在这里"
            };
            Rows.ItemsSource=allRows.Where(x=>x.Group==group).ToList();
            Rows.SelectedItem=VisibleRow(selected);
            if (Rows.SelectedItem!=null) Rows.ScrollIntoView(Rows.SelectedItem);
        }
        finally { selecting=false; }
    }
    void SwitchGroup(object sender,RoutedEventArgs e)
    {
        if (Locked || song==null) return;
        group=(AudioGroup)((Button)sender).Tag;
        // Browsing should not interrupt playback. Choosing another track still
        // switches in place on the song clock, including reference offsets.
        ShowGroup(active?.Path);
        UpdateUI();
        if(active!=null) Status($"当前{active.Type} · {active.Name}。点击其他条目可切换试听。");
    }
    void ReloadRows(string? selected,bool autoGroup=false)
    {
        allRows=song?.Items() ?? new();
        if(selected!=null && allRows.FirstOrDefault(x=>string.Equals(x.Path,selected,StringComparison.OrdinalIgnoreCase)) is { } target)
            group=target.Group;
        else if(autoGroup)
            group=allRows.Count==0 ? AudioGroup.Take : allRows.Min(x=>x.Group);
        ShowGroup(selected??active?.Path);
        selecting=true;
        try
        {
            Songs.Items.Refresh();
            if (song!=null) Songs.SelectedItem=song;
        }
        finally { selecting=false; }
    }
    async Task LoadLibrary(string? key)
    {
        var list=library.List();
        selecting=true;
        Songs.ItemsSource=list;
        Songs.SelectedItem=list.FirstOrDefault(x=>x.Key==key) ?? list.FirstOrDefault();
        selecting=false;
        await LoadSong(Songs.SelectedItem as Song);
    }
    void SetTracks(Item? item=null, float[]? audio=null, int frame=0)
    {
        active=item;
        lyrics.Track.ReferenceKey=item?.IsReference==true?item.Key:null;
        lyrics.ClearBrowse();
        vocal=item?.IsTake==true ? audio : null;
        master=item?.IsTake==false ? audio : null;
        adjusting=true;
        Music.Value=master!=null ? masterDb : Take?.BackingDb ?? Pref.BackingDb;
        Voice.Value=Take?.VoiceDb ?? 0;
        adjusting=false;
        ShowGains();
        Wave.SetTracks(master ?? backing,vocal,Offset);
        position=Math.Clamp(frame,0,End);
        selecting=true;
        Rows.SelectedItem=item;
        selecting=false;
        UpdateUI();
    }
    async Task LoadSong(Song? selected,float[]? decoded=null)
    {
        StopSound();
        bool changed=song?.Key!=selected?.Key;
        song=selected;
        LoadLyrics();
        backing=null;
        missingBacking=false;
        SetTracks();
        ReloadRows(null,changed);
        Pref.LastSong=song?.Key;
        if (song!=null) SavePrefs();
        if (song?.MusicFile is string path)
        {
            Status("正在读取伴奏…");
            try { backing=decoded ?? await Task.Run(()=>Media.Decode(path)); }
            catch { missingBacking=true; throw; }
        }
        SetTracks();
        Status(Mic==null ? "没有可用的麦克风。连接声卡后请点右上方刷新。" : song==null ? "拖入一首伴奏即可开始，所有录音都保存在本机。" :
            backing==null ? "清唱模式 · 试麦后按 R 开始，结束再按 R 保存。" :
            "点击波形可从任意位置补录。请戴耳机，防止伴奏串进人声。", Mic==null);
    }
    async void SongChanged(object sender, SelectionChangedEventArgs e)
    {
        if (selecting || !ready || Locked || Songs.SelectedItem is not Song selected) return;
        await Guard(()=>LoadSong(selected));
    }
    async void ReloadSongs(object sender,RoutedEventArgs e) => await Guard(()=>LoadLibrary(song?.Key));
    async Task Choose(Item item, bool playFromStart)
    {
        bool resume=phase==Phase.Playing;
        StopSound();
        int old=SongPosition;
        if (active?.Path!=item.Path)
        {
            Status("正在载入 "+item.Name+"…");
            try
            {
                var pcm=await Task.Run(()=>Media.Decode(item.Path));
                var delay=item.IsReference?Math.Clamp(lyrics.Track.ReferenceShiftMs.GetValueOrDefault(item.Key),-120000,120000)*48:0;
                SetTracks(item,pcm,playFromStart ? 0 : old+delay);
            }
            catch
            {
                selecting=true; Rows.SelectedItem=VisibleRow(active?.Path); selecting=false;
                throw;
            }
        }
        if (playFromStart) position=Math.Max(0,Take?.StartFrame48k ?? 0);
        if (position>=End) position=0;
        Status(active?.Take?.Warning ?? (item.IsTake ? $"{item.Name} · 可调整人声音量和偏移，原始录音保持不变。" :
            $"{PlaybackKind}试听 · {item.Name}。按 R 录音时会自动关闭{PlaybackKind}。"),active?.Take?.Warning!=null);
        if (playFromStart || resume) Play();
    }
    async void ItemChanged(object sender,SelectionChangedEventArgs e)
    {
        if (!ready || selecting || Locked || Rows.SelectedItem is not Item row) return;
        await Guard(()=>Choose(row,false));
    }
    async void RowPlay(object sender,RoutedEventArgs e)
    {
        if (Locked) return;
        e.Handled=true;
        await Guard(()=>Choose((Item)((Button)sender).Tag,true));
    }
    void ClearChoice(object sender,RoutedEventArgs e)
    {
        StopSound(); SetTracks(frame:backing==null?0:SongPosition); Status("已返回录音。按 Home 可以回到开头。");
    }
    void Star(object sender,RoutedEventArgs e)
    {
        if (song==null||Locked) return;
        var row=(Item)((Button)sender).Tag;
        try {
            if (song.Favorites.RemoveAll(key=>string.Equals(key,row.Key,StringComparison.OrdinalIgnoreCase))==0) song.Favorites.Add(row.Key);
            song.Save();
            ReloadRows(null);
            Status(row.Starred?"已取消标星。":"已标星，后期选段时会看到这条标记。");
        }
        catch(Exception ex) { Status(ex.Message,true); }
    }

    static string? PickFile(Window owner,string title)
    {
        var picker=new OpenFileDialog { Title=title,Filter="音频或视频|"+Library.MediaExtensions };
        return picker.ShowDialog(owner)==true ? picker.FileName : null;
    }
    string? Prompt(string title,string value)
    {
        var box = new TextBox { Text=value, FontSize=15, Padding=new Thickness(10), MaxLength=120, Background=ColorOf("Line"),
            Foreground=ColorOf("Ink"), CaretBrush=Brushes.White, BorderThickness=new Thickness(0),Margin=new Thickness(0,18,0,22) };
        var ok=new Button { Content="确定", Width=86, Style=(Style)FindResource("Accent"), IsDefault=true };
        var cancel=new Button { Content="取消", Width=86, IsCancel=true, Margin=new Thickness(0,0,10,0) };
        var panel=new StackPanel { Margin=new Thickness(26), Children={
            new TextBlock { Text=title, FontSize=19, FontWeight=FontWeights.Bold },box,
            new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right, Children={cancel,ok} }
        }};
        var dialog=new Window { Owner=(Window?)floatingWindow??this, Title=title, Width=460,SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,
            WindowStyle=WindowStyle.None, WindowStartupLocation=WindowStartupLocation.CenterOwner, Background=Background, Foreground=Foreground,
            FontFamily=FontFamily, ShowInTaskbar=false,Content=new Border{BorderBrush=ColorOf("Line"),BorderThickness=new Thickness(2),Child=panel} };
        ok.Click+=(_,_)=>{ if (!string.IsNullOrWhiteSpace(box.Text)) dialog.DialogResult=true; };
        dialog.Loaded+=(_,_)=>{ box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog()==true ? box.Text.Trim() : null;
    }
    void RenameSong(object sender,RoutedEventArgs e)
    {
        if (song==null || Locked) return;
        StopSound(); UpdateUI();
        if (Prompt("修改歌曲显示名称",song.Name) is not string name) return;
        try { song.Name=name; song.Save(); ReloadRows(null); UpdateUI(); Status("已改名。录音文件夹路径保持不变。"); }
        catch(Exception ex) { Status(ex.Message,true); }
    }
    async Task Import(string? file,bool prompt=true)
    {
        if (Locked) return;
        StopSound(); UpdateUI();
        var initial=file==null ? $"清唱 {DateTime.Now:MM-dd HH-mm}" : Path.GetFileNameWithoutExtension(file);
        string? title = prompt ? Prompt(file==null?"新建清唱":"歌曲名称",initial) : initial;
        if (title==null) return;
        await Guard(async ()=>{
            Status("正在准备新歌…");
            float[]? decoded=file==null ? null : await Task.Run(()=>Media.Decode(file));
            var created=await Task.Run(()=>library.Create(title,file));
            var songs=Songs.Items.Cast<Song>().Prepend(created).ToList();
            selecting=true; Songs.ItemsSource=songs; Songs.SelectedItem=created; Songs.ScrollIntoView(created); selecting=false;
            await LoadSong(created,decoded);
        });
    }
    async void ImportSong(object sender,RoutedEventArgs e)
    {
        if (Locked) return;
        StopSound(); UpdateUI();
        if (PickFile((Window?)floatingWindow??this,"选择伴奏") is string path) await Import(path);
    }
    async void Acapella(object sender,RoutedEventArgs e) => await Import(null);
    void AddMaster(object sender,RoutedEventArgs e) => PickVersion(false);
    void AddOriginal(object sender,RoutedEventArgs e) => PickVersion(true);
    async void PickVersion(bool original)
    {
        if (song==null || Locked) return;
        StopSound(); UpdateUI();
        if (PickFile((Window?)floatingWindow??this,original?"选择歌手原唱（音频或视频）":"添加本曲的后期成品") is not string path) return;
        await AddVersion(path,original);
    }
    async Task AddVersion(string path,bool original)
    {
        if(song==null||Locked) return;
        StopSound();
        var kind=original?"原唱":"成品";
        if(!Library.IsAudio(path)) { Status("请选择常用的音频或视频格式。",true); return; }
        await Guard(async ()=>{
            Status($"正在添加{kind}…");
            var pcm=await Task.Run(()=>Media.Decode(path));
            var target=original?song.References:song.Masters;
            Directory.CreateDirectory(target);
            var copy=path;
            if (!string.Equals(Path.GetDirectoryName(path),target,StringComparison.OrdinalIgnoreCase)) {
                copy=song.VersionPath(target,Path.GetFileName(path));
                await Task.Run(()=>Library.Copy(path,copy));
            }
            if (floatingWindow==null) SetPromptVisible(false);
            ReloadRows(copy);
            SetTracks((Item)Rows.SelectedItem,pcm);
            Status(original?"已保存歌手原唱。按空格试听，录音时会自动关闭原唱。":"成品已加入试听列表，按空格播放。");
        });
    }
    void FileOver(object sender, DragEventArgs e)
    {
        e.Effects=!Locked && e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;
        e.Handled=true;
    }
    async void FileDropped(object sender, DragEventArgs e)
    {
        if (Locked || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        if (files.Length==1 && LyricTrack.CanImport(files[0])) {
            if (song==null) { Status("请先导入伴奏或新建清唱，再拖入歌词。",true); return; }
            EditLyrics(files[0]); e.Handled=true; return;
        }
        if (files.Length!=1 || !Library.IsAudio(files[0])) { Status("请一次拖入一个音频或视频文件。",true); return; }
        await Import(files[0]);
    }
    void OpenFolder(string path, bool reveal=false)
    {
        try {
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute=false };
            if (reveal) info.Arguments="/select,\""+Path.GetFullPath(path)+"\"";
            else info.ArgumentList.Add(Path.GetFullPath(path));
            Process.Start(info);
        }
        catch(Exception ex) { Status(ex.Message,true); }
    }
    void OpenLibrary(object sender,RoutedEventArgs e) => OpenFolder(library.Root);
    void OpenSong(object sender,RoutedEventArgs e) { if(song!=null) OpenFolder(song.Folder); }
    void Reveal(object sender,RoutedEventArgs e) => OpenFolder(((Item)((Button)sender).Tag).Path,true);
    void Help(object sender,RoutedEventArgs e)
    {
        if (Locked) return;
        StopSound(); UpdateUI();
        MessageBox.Show(this,
            "导入伴奏或拖入文件，也可以清唱。选择麦克风通道，点「试麦」唱最响的一句，建议峰值在 −12 到 −6 dBFS。戴有线耳机，耳返请用声卡的直通监听。\n\n"+
            "R  开始录音 / 停止保存       Esc  取消倒计时 / 停止并保留录音\n空格  播放 / 暂停 / 停止保存       Home  回到开头\n←  →  前后跳 5 秒       Ctrl + O  导入伴奏\n\n"+
            "点波形选起点，录音只播放伴奏。每遍单独保存干声 WAV 和试听 MP3，单次最长约 30 分钟。音量滑杆不改变录音增益。\n\n"+
            "点每行左边的播放键从该遍起点听。播放中点另一行可对比同一位置。人声偏移每次调整 10 ms，按住 Shift 调整 1 ms。点数值归零，点「更新试听」重做 MP3。\n\n"+
            "L  开关提词器      F11  弹出或嵌入歌词      ↑ ↓  手动翻句      F  恢复跟随\n拖入歌词文件或直接粘贴。纯文本可点「逐句打点」，空格播放，每句开始按 T。退格撤销。\n\n"+
            "点「逐字」切换逐句显示。没有逐字时间时按句估算。要微调，选「调节」→「校准本句」，字头各按一次 T，尾音结束再按一次保存。\n\n"+
            "试听区分为录音、成品、原唱。删除后可在本曲回收站恢复。移除外部成品引用会保留源文件。\n"+
            "「添加原唱」保存歌手参考，「添加成品」保存后期版本。所有文件保留在本机。",
            "大河录歌房  ·  使用说明",MessageBoxButton.OK,MessageBoxImage.Information);
    }
    void Minimize(object sender,RoutedEventArgs e) => WindowState=WindowState.Minimized;
    void Maximize(object sender,RoutedEventArgs e) => WindowState=WindowState==WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void CloseWindow(object sender,RoutedEventArgs e) => Close();
}
