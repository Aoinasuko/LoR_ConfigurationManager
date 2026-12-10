global using System.IO;
using System.Threading;
using System.Windows;

namespace RuinaProfiles;

public partial class App : Application
{
    private Mutex? instanceLock;
    private bool ownsLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instanceLock = new Mutex(false, @"Local\RuinaProfiles.Manager.v1");
        try { ownsLock = instanceLock.WaitOne(0); }
        catch (AbandonedMutexException) { ownsLock = true; }
        if (!ownsLock)
        {
            MessageBox.Show("インスタンス管理は既に開いています。", "Library of Ruina");
            Shutdown();
            return;
        }
        try { new MainWindow().Show(); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "起動できませんでした", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsLock) instanceLock!.ReleaseMutex();
        instanceLock?.Dispose();
        base.OnExit(e);
    }
}
