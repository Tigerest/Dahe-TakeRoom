using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NAudio.Wave;

namespace TakeRoom;

public partial class MainWindow
{
    void ShowGains()
    {
        static string Db(double n)=> n<=-60 ? "静音" : $"{n:+0;-0;0} dB";
        MusicDB.Text=Db(Music.Value);
        VoiceDB.Text=Db(Voice.Value);
    }
    void SaveMix()
    {
        if (Take is not Recording take) return;
        take.PreviewCurrent = false;
        ExportBtn.Foreground=ColorOf("Coral");
        try { take.Save(); Status("试听设置已保存。点「更新试听」可同步到 MP3。"); }
        catch(Exception ex) { Status("未能保存试听设置 · "+ex.Message,true); }
    }
    void GainChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || adjusting) return;
        ShowGains();
        if (phase is Phase.Recording or Phase.Playing) engine.SetGains(Gain(Music.Value),Gain(Voice.Value));
        if (master!=null) masterDb=Music.Value;
        else if (Take!=null) {
            Take.BackingDb=Music.Value;
            Take.VoiceDb=Voice.Value;
            SaveMix();
        }
        else if (sender==Music) {
            Pref.BackingDb=Music.Value;
            if (pending!=null) pending.BackingDb=Music.Value;
            SavePrefs();
        }
    }
    void Nudge(int amount)
    {
        if (Locked || Take==null) return;
        bool resume=phase==Phase.Playing; StopSound();
        int step=Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 10;
        Take.NudgeMs=amount==0 ? 0 : Math.Clamp(Take.NudgeMs+amount*step,-2000,2000);
        Wave.SetOffset(Offset); SaveMix();
        position=Math.Clamp(position,0,End);
        if (resume) Play();
        UpdateUI();
    }
    void Earlier(object sender,RoutedEventArgs e)=>Nudge(-1);
    void Later(object sender,RoutedEventArgs e)=>Nudge(1);
    void ResetOffset(object sender,RoutedEventArgs e)=>Nudge(0);
    async Task ExportPreview(Recording take,float[] pcm)
    {
        if (missingBacking) throw new IOException("伴奏文件缺失，保留已有的试听文件。");
        Status("原始人声已保存，正在生成试听 MP3…");
        float bg=Gain(take.BackingDb), voice=Gain(take.VoiceDb);
        await Task.Run(()=>Media.Export(take.Preview,backing,pcm,take.VoiceFrame,bg,voice));
        take.PreviewCurrent=true; take.Save();
        Status($"第 {take.Number:00} 遍已保存 · 原始人声.wav 和 快速试听.mp3。按空格回听。");
    }
    async void ExportClick(object sender,RoutedEventArgs e)
    {
        if (Locked || Take==null || vocal==null) return;
        StopSound();
        await Guard(()=>ExportPreview(Take,vocal));
    }
    void StopSound()
    {
        if (phase==Phase.Recording) return;
        if (phase==Phase.Playing) position=Math.Clamp(engine.PositionFrame,0,End);
        engine.Stop();
        phase=Phase.Idle;
        countdown.Reset();
    }
    void TestMic(object sender,RoutedEventArgs e)
    {
        if (Locked || Mic==null || Channel==null) return;
        bool already=phase==Phase.Meter;
        StopSound();
        if (already) Status("试麦已结束，没有保存音频。");
        else
        {
            try {
                engine.StartMeter(Mic.Id,Channel.Index);
                phase=Phase.Meter;
                Status($"试麦 · {Mic.SampleRate/1000d:0.##} kHz · 唱最响的一句，峰值建议在 −12 到 −6 dBFS。试麦不写文件。");
            }
            catch(Exception ex) { Status(ex.Message,true); }
        }
        UpdateUI();
    }
    void Play()
    {
        if (End<=0) return;
        if (Speakers==null) { Status("请选择回放设备。",true); return; }
        if (position>=End) position=0;
        try
        {
            engine.Play(Speakers.Id,master ?? backing,vocal,Offset,position,Gain(Music.Value),Gain(Voice.Value));
            phase=Phase.Playing;
            Status(master!=null ? $"正在试听{PlaybackKind} · "+active!.Name+"。播放中点另一行可从同一位置切换。" :
                vocal!=null ? $"正在试听 {active!.Name} · 播放中点另一行可从同一位置对比。" : "正在播放伴奏。按 R 可从当前位置录音。");
        }
        catch(Exception ex) { phase=Phase.Idle; Status(ex.Message,true); }
        UpdateUI();
    }
    void PlayClick(object sender,RoutedEventArgs e)
    {
        if (Locked) return;
        bool pause=phase==Phase.Playing;
        StopSound();
        if (pause) Status("已暂停。按空格继续，按 R 从这里补录。");
        else Play();
        UpdateUI();
    }
    void Seek(int frame)
    {
        if (Locked) return;
        lyrics.ClearBrowse();
        bool resume=phase==Phase.Playing;
        StopSound();
        position=Math.Clamp(frame,0,End);
        if(resume && position<End) Play();
        else Status($"已定位到 {Item.Stamp(position/(double)Rate)}。按空格试听，按 R 从这里录。");
        UpdateUI();
    }
    void Rewind(object sender,RoutedEventArgs e)=>Seek(0);
    async void RecordClick(object sender,RoutedEventArgs e) => await ToggleRecording();

    async Task ToggleRecording()
    {
        if (busy) return;
        if (phase==Phase.Recording) { await Finish(); return; }
        if (phase==Phase.Countdown) { StopSound(); UpdateUI(); Status("倒计时已取消。"); return; }
        if (Mic==null || Channel==null) { Status("请连接并选择麦克风。",true); return; }
        if (missingBacking || (backing!=null && Speakers==null)) { Status("请检查伴奏文件和耳机输出。",true); return; }
        StopSound();
        if (song==null) await Import(null,false);
        if (song==null || closing) return;
        lyrics.EndMarking();
        lyrics.ClearBrowse();
        await Guard(async ()=>{
            var disk=Path.GetPathRoot(song.Folder);
            if (disk!=null && new DriveInfo(disk).AvailableFreeSpace<256L*1024*1024)
                throw new IOException("磁盘可用空间少于 256 MB，请先腾出空间。");
            if (backing!=null) await Task.Run(song.EnsureLocalBacking);
            int origin=backing==null || SongPosition>=backing.Length/2 ? 0 : SongPosition;
            // Carry the current headphone level into a retake, never a finished mix's volume.
            if (master==null && backing!=null) Pref.BackingDb=Music.Value;
            SetTracks(frame:origin);
            if (closing) return;
            if (Pref.CountIn==0) StartCapture();
            else {
                phase=Phase.Countdown;
                countdown.Restart();
                CountText.Text=Pref.CountIn.ToString();
                Status("准备录音，按 Esc 可以取消。");
            }
        });
    }
    void StartCapture()
    {
        countdown.Reset(); phase=Phase.Idle;
        int start=position;
        try
        {
            var take=song!.CreateTake(Mic!,Channel!.Name,backing==null?null:Speakers?.Name,start,Music.Value);
            engine.Record(Mic!.Id,Channel.Index,Speakers?.Id,take.Raw,backing,start,Gain(Music.Value));
            pending=take;
            takePeak=0; phase=Phase.Recording;
            Wave.SetRecording(true);
            Status($"正在录第 {take.Number:00} 遍 · {take.SampleRate/1000d:0.##} kHz / 32 位浮点 · 按 R 或空格停止并保存。");
        }
        catch(Exception ex) {
            engine.Stop(); pending=null;
            Status("录音未启动 · "+ex.Message,true);
        }
        UpdateUI();
    }
    async Task Finish(string? warning=null)
    {
        if (busy || phase!=Phase.Recording || pending==null) return;
        var take=pending;
        pending=null;
        phase=Phase.Idle;
        engine.Stop();
        Wave.SetRecording(false);
        take.RawStartSeconds=engine.RawStartSeconds;
        take.Warning=engine.Error ?? warning;
        take.VocalPeak=Math.Max(takePeak,engine.Peak);
        take.BackingDb=Music.Value;
        SetTracks(frame:take.StartFrame48k);
        await Guard(async ()=>{
            try
            {
                using (var reader=new WaveFileReader(take.Raw))
                {
                    take.SampleRate=reader.WaveFormat.SampleRate;
                    take.LengthSeconds=reader.TotalTime.TotalSeconds;
                }
                take.Finished=take.LengthSeconds>0;
                take.Save();
                song!.Updated=DateTimeOffset.Now; song.Save();
                if (!take.Finished) throw new IOException("录音太短，没有采到声音。请检查麦克风后重录。");
                Status("原始人声已保存，正在准备回放…");
                var pcm=await Task.Run(()=>Media.Decode(take.Raw));
                take.VoiceDb=Math.Round(20*Math.Log10(Media.SuggestVoiceGain(pcm)));
                take.Save();
                ReloadRows(take.Raw);
                var row=(Item)Rows.SelectedItem;
                SetTracks(row,pcm,take.StartFrame48k);
                try { await ExportPreview(row.Take!,pcm); }
                catch(Exception ex) { Status("原始 WAV 已保存，试听生成失败 · "+ex.Message,true); return; }
                if (take.Warning!=null) Status("已保存收到的音频 · "+take.Warning,true);
                else if (take.VocalPeak>=.999) Status("录音已保存。输入接近削波，下遍请降低声卡增益。",true);
                else if (take.VocalPeak<.001) Status("录音已保存，但人声很弱。请确认输入声道并试麦。",true);
            }
            catch(Exception ex) {
                ReloadRows(active?.Path);
                Status($"请在「歌曲文件夹」检查第 {take.Number:00} 遍 · {ex.Message}",true);
            }
        });
    }

    async void Tick(object? sender,EventArgs e)
    {
        if (busy || phase==Phase.Idle) return;
        if (phase==Phase.Countdown)
        {
            int remain=Pref.CountIn-(int)countdown.Elapsed.TotalSeconds;
            if (remain<=0) StartCapture();
            else { CountText.Text=remain.ToString(); SyncPrompter(); }
            return;
        }
        var peak=engine.Peak;
        meterDb=Math.Max(meterDb-1.6,Math.Clamp(20*Math.Log10(Math.Max(peak,1e-6)),-60,0));
        MeterBar.Width=Meter.ActualWidth*(meterDb+60)/60;
        MeterBar.Background=meterDb>=-3 ? ColorOf("Coral") : meterDb>=-12 ? Brushes.Goldenrod : ColorOf("Mint");
        DbValue.Text=meterDb<=-60?"< −60 dBFS":$"{meterDb:0.0} dBFS";
        DbValue.Foreground=ColorOf(meterDb>=-3?"Coral":"Dim");
        if (phase!=Phase.Meter) {
            position=engine.PositionFrame;
            UpdateTime();
        }
        if (phase==Phase.Recording)
        {
            takePeak=Math.Max(takePeak,peak);
            Wave.PushPeak(position,peak);
            if (engine.Ended) await Finish();
            else if (position-pending!.StartFrame48k >= (30*60-3)*Rate) await Finish("已到单次 30 分钟录音上限。");
            else if (peak>=0.999) Status("输入峰值过高，请降低声卡增益。录音仍在继续。",true);
            else if (backing!=null && position>=backing.Length/2) Status("伴奏已结束，仍在录人声。按 R 或空格停止并保存。");
            return;
        }
        if (engine.Ended)
        {
            var error=engine.Error;
            StopSound(); if(error==null) position=0;
            UpdateUI();
            Status(error ?? "已播放完毕。",error!=null);
        }
    }
    async void Shortcut(object sender,KeyEventArgs e)
    {
        if (e.IsRepeat && e.Key is Key.R or Key.Space or Key.Escape) { e.Handled=true; return; }
        if (busy || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        if (Input.IsDropDownOpen||Channels.IsDropDownOpen||Output.IsDropDownOpen||PreRoll.IsDropDownOpen) return;
        if (LyricShortcut(e)) { e.Handled=true; return; }
        if (Keyboard.Modifiers==ModifierKeys.Control && e.Key==Key.O) { e.Handled=true; ImportSong(this,e); return; }
        if (Keyboard.Modifiers!=ModifierKeys.None) return;
        if (e.Key==Key.R || (Locked && e.Key is Key.Space or Key.Escape))
        {
            e.Handled=true;
            await ToggleRecording();
            return;
        }
        if (Locked) return;
        switch(e.Key)
        {
            case Key.Space: e.Handled=true; PlayClick(this,e); break;
            case Key.Home: e.Handled=true; Seek(0); break;
            case Key.Left: e.Handled=true; Seek(position-5*Rate); break;
            case Key.Right: e.Handled=true; Seek(position+5*Rate); break;
            case Key.Escape: e.Handled=true; StopSound(); UpdateUI(); Status("已停止。"); break;
        }
    }
    void BeforeClose(object? sender,CancelEventArgs e)
    {
        closing=true;
        updateRequest?.Cancel();
        if (busy || phase==Phase.Recording)
        {
            e.Cancel=true;
            if (!busy) Dispatcher.BeginInvoke(new Action(async ()=>await Finish()));
            return;
        }
        timer.Stop(); StopSound(); engine.Dispose();
        floatingWindow?.Close();
    }
}
