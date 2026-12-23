using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace TakeRoom;

public partial class MainWindow
{
    CancellationTokenSource? updateRequest;
    bool installedUpdate;
    void InstallSkill(object sender,RoutedEventArgs e)
    {
        if(Locked) return;
        try {
            string home=SkillPackage.Home, target=SkillPackage.Target(home);
            bool exists=Directory.Exists(target);
            string text="安装后，可在 Codex 里请它配逐字歌词、听评多遍录音、选段或混音。\n\n"+
                "安装位置\n"+target+"\n\n录音库位置\n"+library.Root+
                "\n\n仅在本机写入 Skill 和录音库路径，不上传录音。"+
                (exists?"\n同名 Skill 会先备份到 Codex 目录下的 skill-backups。":"");
            if(MessageBox.Show(this,text,"大河录歌房  ·  Codex Skill 安装",MessageBoxButton.OKCancel,
                MessageBoxImage.Information,MessageBoxResult.Cancel)!=MessageBoxResult.OK) return;
            var backup=SkillPackage.Install(home,library.Root);
            Status("已安装大河录歌房 Skill。请在 Codex 新对话中使用 $dahe-takeroom。");
            MessageBox.Show(this,"打开 Codex 新对话，输入 $dahe-takeroom 试试。\n\n"+
                "“我导入了伴奏和原唱，帮我配逐字歌词。”\n“对比刚录的几遍，挑出需要补录的句子。”\n“用第 2 遍做主体，修音、混音，留一版成品。”\n\n"+
                "若未显示，请重启 Codex。脚本可选用 Python 和 FFmpeg。"+
                (backup!=null?"\n\n原版已备份到\n"+backup:""),"安装完成",MessageBoxButton.OK,MessageBoxImage.Information);
        } catch(Exception ex) {
            MessageBox.Show(this,ex.Message,"安装未完成",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }
    void OpenWeb(string url)
    {
        try { Process.Start(new ProcessStartInfo(url){UseShellExecute=true}); }
        catch(Exception) { MessageBox.Show(this,url,"请在浏览器中打开"); }
    }
    bool SelectUpdate(ReleaseUpdate release)
    {
        bool newer=release.Version>ReleaseUpdate.Current;
        var panel=new StackPanel {Margin=new Thickness(26)};
        var dialog=new Window { Title="大河录歌房  ·  GitHub 更新",Owner=this,Content=panel,
            Background=Background,Foreground=Foreground,FontFamily=FontFamily,FontSize=14,
            Width=475,SizeToContent=SizeToContent.Height,ShowInTaskbar=false,
            ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.CenterOwner };
        panel.Children.Add(new TextBlock {
            Text=newer?$"发现新版本  v{release.Version}":"当前已是最新版本",
            FontSize=21,FontWeight=FontWeights.Bold,Foreground=ColorOf("Mint")});
        panel.Children.Add(new TextBlock { Text=$"本机 v{ReleaseUpdate.Current}     ·     {ReleaseUpdate.Repo}",
            Foreground=ColorOf("Dim"),Margin=new Thickness(0,7,0,18) });
        panel.Children.Add(new TextBlock { TextWrapping=TextWrapping.Wrap,LineHeight=23,Text=newer?
            $"下载约 {release.Size/1048576d:0} MB。核对 SHA-256 后替换程序并保留旧版备份。录音库不变，重新启动后生效。":
            "录音库保存在本机。需要查看版本说明或下载对应源码，可以使用下方链接。"});
        var row=new DockPanel {LastChildFill=false,Margin=new Thickness(0,24,0,0)};
        panel.Children.Add(row);
        var notes=new Button {Content="更新日志",Style=(Style)FindResource("Clear")};
        var source=new Button {Content="拉取源码",Style=(Style)FindResource("Clear")};
        notes.Click+=(_,_)=>OpenWeb($"{ReleaseUpdate.Site}/releases/tag/v{release.Version}");
        source.Click+=(_,_)=>OpenWeb(release.SourceUrl);
        row.Children.Add(notes);row.Children.Add(source);
        var action=new Button { Content=newer?"下载并更新":"完成",Background=ColorOf("Mint"),
            Foreground=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(14,41,35)) };
        action.Click+=(_,_)=>dialog.DialogResult=newer;
        DockPanel.SetDock(action,Dock.Right);
        row.Children.Add(action);
        return dialog.ShowDialog()==true;
    }
    async void CheckUpdate(object sender,RoutedEventArgs e)
    {
        if(updateRequest!=null) { updateRequest.Cancel();return; }
        if(Locked) return;
        if(installedUpdate) { Status("新版已安装，退出后重新打开即可。");return; }
        StopSound();
        await Guard(async ()=>{
            using var cancel=new CancellationTokenSource(TimeSpan.FromMinutes(12));
            updateRequest=cancel;
            var label=UpdateBtn.Content;
            UpdateBtn.Content="取消检查";
            UpdateBtn.IsEnabled=true;
            Status("正在连接 GitHub，检查正式版本…");
            try {
                var release=await ReleaseUpdate.Check(cancel.Token);
                if(closing || cancel.IsCancellationRequested) return;
                if(!SelectUpdate(release)) { Status($"当前 v{ReleaseUpdate.Current}   ·   GitHub v{release.Version}");return; }
                UpdateBtn.Content="取消下载";
                var progress=new Progress<int>(p=>{ if(updateRequest!=null && !installedUpdate) Status($"正在下载 v{release.Version}   ·   {p}%"); });
                string backup=await release.Install(progress,cancel.Token);
                installedUpdate=true;
                Status($"已更新至 v{release.Version}，退出后重新打开生效。");
                if(!closing) MessageBox.Show(this,"请退出后重新打开大河录歌房。如需更新 Skill，重开后再点一次安装。\n\n旧版备份\n"+backup,
                    "更新完成",MessageBoxButton.OK,MessageBoxImage.Information);
            } catch(OperationCanceledException) { Status("更新已取消或网络超时。"); }
            catch(Exception ex) {
                Status("更新未完成，稍后可重试。",true);
                if(!closing && MessageBox.Show(this,ex.Message+"\n\n是否打开 GitHub 发布页？","无法更新",
                    MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
                    OpenWeb(ReleaseUpdate.Site+"/releases/latest");
            } finally { updateRequest=null;UpdateBtn.Content=label; }
        });
    }
}
