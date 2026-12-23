using System.Windows;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TakeRoom;

public partial class App : Application
{
    private Mutex? mutex;
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window,int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        mutex = new Mutex(true, @"Local\TakeRoom.Native.202612", out bool created);
        if (!created)
        {
            var p = Process.GetCurrentProcess();
            foreach (var other in Process.GetProcessesByName(p.ProcessName))
            {
                if (other.Id == p.Id || other.MainWindowHandle == IntPtr.Zero) continue;
                if (IsIconic(other.MainWindowHandle)) ShowWindow(other.MainWindowHandle,9);
                SetForegroundWindow(other.MainWindowHandle);
                break;
            }
            Shutdown();
            return;
        }
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "录音库");
            MainWindow = new MainWindow(new Library(path));
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.GetBaseException().Message, "大河录歌房启动失败");
            Shutdown();
        }
    }
}
