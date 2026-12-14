using System.Windows;
using System.Security.Principal;

namespace HotspotHop;
public partial class App : Application
{
    private Mutex? mutex;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool preview = e.Args.Contains("--preview");
        // Keep the legacy production mutex to prevent two versions touching the same journal.
        // Read-only previews use a separate mutex and never load or modify that journal.
        mutex = new Mutex(true, preview ? $"Local\\HotSpotUnlocker-Preview-{Environment.ProcessId}" : @"Global\HotspotHop-TTL-v1", out bool first);
        if (!first) { MessageBox.Show("HotSpotUnlocker уже запущен. Закройте другой экземпляр.", "HotSpotUnlocker"); Shutdown(); return; }
        if (!preview && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        { MessageBox.Show("Запустите HotSpotUnlocker.exe с правами администратора.", "HotSpotUnlocker"); Shutdown(); return; }
        MainWindow = new MainWindow(preview, e.Args.Contains("--no-blur"));
        MainWindow.Show();
    }
    protected override void OnExit(ExitEventArgs e) { mutex?.Dispose(); base.OnExit(e); }
}
