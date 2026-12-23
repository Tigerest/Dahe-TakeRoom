using System.Windows;
using System.Windows.Controls;

namespace TakeRoom;

public partial class MainWindow
{
    void RemoveItem(object sender,RoutedEventArgs e)
    {
        e.Handled=true;
        if(Locked || song==null || ((Button)sender).Tag is not Item row || !allRows.Contains(row)) return;
        string action=row.IsLink ? "移除此成品引用？" : $"删除{row.Type}？";
        string description=row.IsLink ? "仅移除列表引用，外部文件保留。"
            : row.IsTake ? "整遍录音会移到本曲回收站，包括原始人声、快速试听和录音设置。"
            : $"这份{row.Type}文件会移到本曲回收站。";
        var confirmation=MessageBox.Show((Window?)floatingWindow??this,
            $"{action}\n\n{song.Name}  ·  {row.Name}\n{row.Key}\n\n{description}\n可在「回收站」恢复。",
            "大河录歌房  ·  "+row.RemoveLabel+row.Type,MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No);
        if(confirmation!=MessageBoxResult.Yes || Locked || !allRows.Contains(row)) return;
        try
        {
            song.Remove(row);
            if(string.Equals(active?.Path,row.Path,StringComparison.OrdinalIgnoreCase))
            {
                StopSound();
                SetTracks(frame:backing==null?0:SongPosition);
            }
            ReloadRows(null);
            Status($"已{row.RemoveLabel}「{row.Name}」，可点击「回收站」恢复。");
        }
        catch(Exception ex) { Status("操作失败 · "+ex.Message,true); }
        finally { UpdateUI(); }
    }

    void ShowTrash(object sender,RoutedEventArgs e)
    {
        if(song==null || Locked || song.Deleted.Count==0) return;
        var list=new StackPanel();
        var content=new DockPanel { Margin=new Thickness(24) };
        var title=new TextBlock { Text=$"回收站  ·  {song.Name}",FontSize=18,FontWeight=FontWeights.Bold,
            Margin=new Thickness(0,0,0,14) };
        var close=new Button { Content="关闭",IsCancel=true,Width=78 };
        var open=new Button { Content="打开回收站文件夹",Visibility=ShowIf(Directory.Exists(song.Trash)),
            Style=(Style)FindResource("Clear") };
        var footer=new DockPanel { Margin=new Thickness(0,12,0,0),LastChildFill=false };
        DockPanel.SetDock(close,Dock.Right);
        footer.Children.Add(close);footer.Children.Add(open);
        DockPanel.SetDock(title,Dock.Top);
        DockPanel.SetDock(footer,Dock.Bottom);
        content.Children.Add(title);
        content.Children.Add(footer);
        content.Children.Add(new ScrollViewer { Content=list,MaxHeight=330,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled });
        var window=new Window { Owner=this, Title="本曲回收站", Width=564, SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,WindowStyle=WindowStyle.None,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=Background,Foreground=Foreground,FontFamily=FontFamily,ShowInTaskbar=false,
            Content=new Border { Child=content,BorderBrush=ColorOf("Line"),BorderThickness=new Thickness(2) } };
        open.Click+=(_,_)=>OpenFolder(song.Trash);
        foreach(var entry in song.Deleted)
        {
            var row=new DockPanel { ToolTip=entry.Key,Margin=new Thickness(0,6,8,6) };
            var restore=new Button { Content="恢复",VerticalAlignment=VerticalAlignment.Center,Foreground=ColorOf("Mint") };
            DockPanel.SetDock(restore,Dock.Right);
            row.Children.Add(restore);
            row.Children.Add(new StackPanel { Margin=new Thickness(0,0,8,0), Children={
                new TextBlock { Text=entry.Name,FontSize=14,FontWeight=FontWeights.Bold },
                new TextBlock { Text=$"{entry.Type}   ·   {entry.When.LocalDateTime:yyyy/MM/dd HH:mm:ss}   ·   {entry.Key}",
                    Margin=new Thickness(0,4,0,0),FontSize=12,Foreground=ColorOf("Dim") }
            }});
            list.Children.Add(row);
            restore.Click+=(_,_)=>{
                if(song==null || Locked) return;
                try {
                    song.Restore(entry);
                    group=entry.Group;
                    ReloadRows(null);
                    UpdateUI();
                    Status($"已恢复「{entry.Name}」。");
                    window.DialogResult=true;
                }
                catch(Exception ex) { MessageBox.Show(window,ex.Message,"无法恢复",MessageBoxButton.OK,MessageBoxImage.Warning); }
            };
        }
        window.ShowDialog();
    }
}
