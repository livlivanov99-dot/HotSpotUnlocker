using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using HotspotHop.Core;

namespace HotspotHop;
public partial class MainWindow : Window
{
    private readonly bool preview;
    private readonly WindowsBackend backend = new();
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private const string WaitingNetwork = "WAITING_FOR_WIFI_V1";
    private TrayHost? tray;
    private bool exitRequested, guardLatched, verified;
    private bool ringRunning;
    private DateTime nextIdentityCheck;
    private SessionController? controller;
    private Adapter? activeAdapter;
    private bool ready, closing, allowClose, busy;
    private readonly AcrylicBackdrop backdrop;
    public string BackdropStatus => $"Enabled={backdrop.Result.Enabled}; HRESULT=0x{backdrop.Result.HResult:X8}; ReadBack={backdrop.Result.ReadBack}; {backdrop.Result.Reason}";
    public MainWindow(bool preview, bool noBlur = false)
    {
        this.preview = preview;
        InitializeComponent();
        backdrop = new AcrylicBackdrop(this, noBlur);
        SourceInitialized += (_, _) => backdrop.Initialize();
        Closed += (_, _) => { timer.Stop(); tray?.Dispose(); backdrop.Dispose(); };
        StateChanged += (_, _) => { Frame.CornerRadius = new CornerRadius(WindowState == WindowState.Maximized ? 0 : 8); if(!preview && WindowState==WindowState.Minimized) Hide(); };
        PowerButton.Content = "Включить";
        Loaded += async (_, _) => { backdrop.Refresh(); await InitializeAsync(); };
        Closing += OnClosing;
        timer.Tick += async (_, _) => await MonitorAsync();
        Application.Current.SessionEnding += (_, e) =>
        {
            if (controller?.HasSession == true || busy)
            {
                // Ask Windows to postpone logout, then follow the regular async close path.
                e.Cancel = true; exitRequested=true; Close();
            }
        };
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) { if(preview) SystemCommands.MinimizeWindow(this); else Hide(); }
    private void ShowFromTray() { Show(); WindowState=WindowState.Normal; Activate(); }
    private void ExitFromTray() { exitRequested=true; Show(); Close(); }
    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    // Same Closing handler as Alt+F4 and the system menu: restoration is never bypassed.
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private Adapter? Selected => AdapterBox.SelectedItem as Adapter;
    private Target SelectedTarget => new(GlobalBox.IsChecked == true ? "global" : "interface", Selected?.Id ?? "");
    private async Task InitializeAsync()
    {
        await operations.WaitAsync(); SetBusy(true);
        try
        {
            var adapters=await NetworkCatalog.AdaptersAsync();
            AdapterBox.ItemsSource=adapters;
            AdapterBox.SelectedItem=adapters.FirstOrDefault(a=>a.Wifi&&a.Physical&&a.Up&&a.HasGateway)
                ?? adapters.FirstOrDefault(a=>a.Wifi&&a.Physical) ?? adapters.FirstOrDefault(a=>a.Wifi) ?? adapters.FirstOrDefault();
            if (preview)
            {
                GlobalBox.IsChecked = true;
                StateText.Text = "Режим просмотра"; HintText.Text = "Сеть не меняется · кнопка отключена";
                await RefreshValuesAsync(); return;
            }
            LocalState.SecureDirectory();
            tray = new TrayHost(()=>Dispatcher.Invoke(ShowFromTray),()=>Dispatcher.Invoke(ExitFromTray));
            controller = new SessionController(backend, new FileSessionStore(LocalState.DirectoryPath), await LocalState.ContextAsync());
            StateText.Text = await controller.RecoverAsync();
            ready = true;
            await RefreshValuesAsync();
            HintText.Text = "Глобальный режим можно включить до подключения к Hotspot";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); operations.Release(); timer.Start(); }
    }
    private void SetBusy(bool value)
    {
        busy = value;
        bool pending = controller?.HasSession == true;
        PowerButton.IsEnabled = !value && !preview && (pending || ready && Selected is not null);
        PowerButton.Content = guardLatched ? "Сбросить" : pending ? "Выключить" : "Включить";
        KillSwitchBox.IsEnabled = !value && !pending && !guardLatched;
        AdapterBox.IsEnabled = !value && !pending && !guardLatched;
        GlobalBox.IsEnabled = !value && !pending && !preview && !guardLatched;
        DiagnosticsButton.IsEnabled = !value;
        System.Windows.Automation.AutomationProperties.SetName(PowerButton, pending ? "Восстановить исходные значения" : "Включить временные значения 65");
    }
    private void ShowError(Exception ex)
    {
        verified=false; PaintPower();
        TtlBadge.Text = "Текущий TTL —";
        ErrorText.Text = ex is AggregateException aggregate ? string.Join("\n", aggregate.Flatten().InnerExceptions.Select(e => e.Message)) : ex.Message;
        StateText.Text = controller?.HasSession == true ? "Требуется восстановление" : "Настройки не включены";
        HintText.Text = controller?.HasSession == true ? "Журнал сохранён. Нажмите «Восстановить»." : "Устраните ошибку и повторите запуск/включение";
    }
    private async void ToggleClick(object sender, RoutedEventArgs e)
    {
        if (preview || !await operations.WaitAsync(0)) return;
        SetBusy(true); ErrorText.Text = "";
        try
        {
            if (controller is null) throw new IOException("Инициализация не завершена. Повторите запуск.");
            if(guardLatched)
            {
                if(activeAdapter is not null) await WifiDisconnect.ConfirmDisconnectedAsync(activeAdapter.Id);
                if(controller.HasSession) await controller.RestoreAsync();
                guardLatched=false; StateText.Text="Защита сброшена";
                HintText.Text="Сначала включите режим, затем подключитесь к Hotspot вручную";
                await RefreshValuesAsync(); return;
            }
            if (controller.HasSession)
            {
                await controller.RestoreAsync();
                StateText.Text = "Исходные значения возвращены";
                HintText.Text = "Временные изменения отключены";
            }
            else
            {
                var adapter = Selected ?? throw new IOException("Выберите адаптер точки доступа.");
                if(KillSwitchBox.IsChecked==true && !adapter.Wifi) throw new IOException("Для kill switch выберите Wi-Fi адаптер.");
                if (GlobalBox.IsChecked == true && MessageBox.Show(this,
                    "Глобальные значения затронут все подключения Windows до восстановления. Индивидуальные значения адаптеров и настройки приложений могут иметь приоритет. Включить глобальный режим?",
                    "Область изменения", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
                string key = GlobalBox.IsChecked==true && (!WifiDisconnect.Connected(adapter.Id) || !NetworkCatalog.Adapters().Any(a=>a.Id==adapter.Id&&a.HasGateway))
                    ? WaitingNetwork : await NetworkCatalog.FingerprintAsync(adapter);
                activeAdapter = adapter;
                StateText.Text = "Применение…";
                await controller.ActivateAsync(SelectedTarget, key);
                // Recheck after writes, closing the most common network-switch race.
                if (key!=WaitingNetwork && await NetworkCatalog.FingerprintAsync(adapter) != key)
                    throw new IOException("Сеть изменилась во время включения.");
                StateText.Text = "Временные значения включены";
                HintText.Text = key==WaitingNetwork ? "TTL 65/65 подтверждены. Можно подключаться к Hotspot." : "TTL 65/65 подтверждены · контроль включён";
            }
            await RefreshValuesAsync();
        }
        catch (Exception ex)
        {
            if(!guardLatched && controller?.HasSession==true && KillSwitchBox.IsChecked==true && activeAdapter is not null)
                ex=await TripProtectionAsync(ex);
            // Fingerprint failure AFTER successful writes must also roll back immediately.
            if (!guardLatched && controller?.HasSession == true && activeAdapter is not null)
            {
                try { await controller.RestoreAsync(); }
                catch (Exception rollback) { ex = new AggregateException(ex, rollback); }
            }
            ShowError(ex);
            if(guardLatched) { StateText.Text="Kill switch сработал"; HintText.Text="Проверьте Wi-Fi. Сброс защиты — кнопкой."; }
            try { await RefreshValuesAsync(); } catch { Current4.Text = Current6.Text = "?"; }
        }
        finally { SetBusy(false); operations.Release(); }
    }
    private async Task RefreshValuesAsync()
    {
        Target target = controller?.Session?.Target ?? SelectedTarget;
        if (Selected is null && target.Mode != "global") return;
        var values = await backend.ReadAsync(target);
        verified = values==new HopValues(65,65) && !guardLatched;
        PaintPower();
        Current4.Text = FormatCurrent(values.IPv4, 4); Current6.Text = FormatCurrent(values.IPv6, 6);
        TtlBadge.Text = "Текущий TTL " + (values.IPv4 == 0 ? WindowsBackend.ReadGlobal(4) : values.IPv4);
        TtlBadge.ToolTip = target.Mode == "global" ? "Текущий общий IPv4 TTL Windows" : "Текущий IPv4 TTL выбранного адаптера (с учётом наследования)";
        var snapshot = controller?.Session ?? controller?.LastSnapshot;
        var originals = snapshot?.Target == target ? snapshot.Original : null;
        Original4.Text = originals is null ? "—" : Format(originals.IPv4);
        Original6.Text = originals is null ? "—" : Format(originals.IPv6);
    }
    private static string Format(int value) => value == 0 ? "0 (общий)" : value.ToString();
    private void PaintPower()
    {
        var color=(Color)ColorConverter.ConvertFromString(verified?"#009D81":"#CB4753");
        if(PowerButton.Background is not SolidColorBrush existing || existing.Color!=color)
            PowerButton.Background=new SolidColorBrush(color);
        if(PowerButton.Template.FindName("ActiveRing",PowerButton) is Ellipse ring)
        {
            bool running=verified && controller?.HasSession==true;
            if(running!=ringRunning)
            {
                // Constant intensity; only the soft halo's light pattern rotates.
                ring.BeginAnimation(OpacityProperty,null); ring.Opacity=running?0.8:0;
                if(ring.Stroke is LinearGradientBrush brush)
                {
                    var liveBrush=brush.Clone();
                    var rotation=new RotateTransform(0,0.5,0.5);
                    liveBrush.RelativeTransform=rotation;
                    ring.Stroke=liveBrush;
                    if(running && SystemParameters.ClientAreaAnimation)
                        rotation.BeginAnimation(RotateTransform.AngleProperty,new DoubleAnimation(0,360,TimeSpan.FromSeconds(8)){RepeatBehavior=RepeatBehavior.Forever});
                }
                ringRunning=running;
            }
        }
        tray?.Status(guardLatched?"HotSpotUnlocker · kill switch сработал":verified && controller?.HasSession==true?"HotSpotUnlocker · TTL 65/65, контроль включён":"HotSpotUnlocker · режим не включён");
    }
    private static string FormatCurrent(int value, int family) => value == 0 ? $"0 → {WindowsBackend.ReadGlobal(family)}" : value.ToString();
    private async Task<Exception> TripProtectionAsync(Exception reason)
    {
        guardLatched=true; verified=false; PaintPower();
        try
        {
            await SafetyStop.ExecuteAsync(()=>WifiDisconnect.ConfirmDisconnectedAsync(activeAdapter!.Id),
                async()=>{if(controller?.HasSession==true) await controller.RestoreAsync();});
        }
        catch(Exception stopError) { reason=new AggregateException(reason,stopError); }
        ShowFromTray();
        tray?.Alert("Kill switch: запрошен разрыв Wi-Fi. Проверьте соединение и сбросьте защиту вручную.");
        return reason;
    }
    private async Task MonitorAsync()
    {
        if (closing || preview || !await operations.WaitAsync(0)) return;
        try
        {
            if(guardLatched)
            {
                if(activeAdapter is not null) await SafetyStop.ExecuteAsync(
                    ()=>WifiDisconnect.ConfirmDisconnectedAsync(activeAdapter.Id),
                    async()=>{if(controller?.HasSession==true) await controller.RestoreAsync();});
                return;
            }
            if (controller?.Session is not { } s)
            {
                if (ready && Selected is not null)
                {
                    try { await RefreshValuesAsync(); }
                    catch { Current4.Text = Current6.Text = "?"; TtlBadge.Text = "Текущий TTL —"; verified=false; PaintPower(); }
                }
                return;
            }
            var adapter = activeAdapter ?? NetworkCatalog.Adapters().SingleOrDefault(a => a.Id == s.Target.AdapterId)
                ?? throw new IOException("Исходный адаптер недоступен.");
            var actual = await backend.ReadAsync(s.Target);
            if(actual!=new HopValues(65,65)) throw new IOException("Контролируемый TTL / Hop Limit изменился.");
            if(s.NetworkKey==WaitingNetwork)
            {
                if(!WifiDisconnect.Connected(adapter.Id) || !NetworkCatalog.Adapters().Any(a=>a.Id==adapter.Id&&a.HasGateway)) { await RefreshValuesAsync(); return; }
                controller!.BindNetwork(await NetworkCatalog.FingerprintAsync(adapter));
                HintText.Text="Hotspot подключён · контроль TTL включён";
            }
            else if(DateTime.UtcNow>=nextIdentityCheck)
            {
                nextIdentityCheck=DateTime.UtcNow.AddSeconds(5);
                string key=await NetworkCatalog.FingerprintAsync(adapter);
                if(key!=s.NetworkKey)
                throw new IOException("Исходная сеть или значения TTL изменились. Выполнена попытка восстановления без повторного включения.");
            }
            await RefreshValuesAsync();
        }
        catch (Exception ex)
        {
            if(!guardLatched && controller?.HasSession==true && KillSwitchBox.IsChecked==true && activeAdapter is not null)
                ex=await TripProtectionAsync(ex);
            try { if (!guardLatched && controller?.HasSession == true) await controller.RestoreAsync(); }
            catch (Exception rollback) { ex = new AggregateException(ex, rollback); }
            ShowError(ex);
            if(guardLatched) { StateText.Text="Kill switch сработал"; HintText.Text="Запрошен разрыв Wi-Fi. Сброс защиты — кнопкой."; }
            try { await RefreshValuesAsync(); } catch { Current4.Text = Current6.Text = "?"; }
        }
        finally { SetBusy(false); operations.Release(); }
    }
    private async void SelectionChanged(object sender, SelectionChangedEventArgs e) => await SelectionRefreshAsync();
    private async void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (ScopeText is null) return;
        ScopeText.Text = GlobalBox.IsChecked == true ? "Внимание: общие значения для всех подключений Windows." : "Только выбранный адаптер. Подключитесь к Hotspot на вашем телефоне.";
        await SelectionRefreshAsync();
    }
    private async Task SelectionRefreshAsync()
    {
        if (!ready || !await operations.WaitAsync(0)) return;
        SetBusy(true); Current4.Text = Current6.Text = Original4.Text = Original6.Text = "—"; TtlBadge.Text = "Текущий TTL —";
        try { await RefreshValuesAsync(); ErrorText.Text = ""; }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); operations.Release(); }
    }
    private async void DiagnosticsClick(object sender, RoutedEventArgs e)
    {
        // Does not hold the mutation lock: diagnostics must not postpone network-change rollback.
        DiagnosticsButton.IsEnabled = false; DiagnosticsText.Text = "Проверяем…";
        try
        {
            var results = await Diagnostics.RunAsync(Selected);
            DiagnosticsText.Text = string.Join("\n\n", results.Select(r => r.Name + "\n" + r.Detail));
        }
        catch (Exception ex) { DiagnosticsText.Text = ex.Message; }
        finally { if (!closing) DiagnosticsButton.IsEnabled = !busy; }
    }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose || preview) return;
        if(!exitRequested) { e.Cancel=true; Hide(); return; }
        e.Cancel = true;
        if (closing) return;
        closing = true; timer.Stop();
        // Even an uncontended semaphore completes synchronously. Unwind Closing before Close().
        await Task.Yield();
        await operations.WaitAsync(); SetBusy(true);
        try
        {
            if (controller?.HasSession == true)
            {
                StateText.Text = "Восстановление перед выходом…";
                if(guardLatched && activeAdapter is not null) await WifiDisconnect.ConfirmDisconnectedAsync(activeAdapter.Id);
                await controller.RestoreAsync();
            }
            allowClose = true; Close();
        }
        catch (Exception ex)
        {
            ShowError(ex);
            if (MessageBox.Show(this, "Восстановление не завершено. Журнал сохранён для следующего запуска. Закрыть утилиту с невосстановленными настройками?\n\n" + ex.Message,
                "Ошибка восстановления", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            { allowClose = true; Close(); }
            else { closing = false; timer.Start(); }
        }
        finally { SetBusy(false); operations.Release(); }
    }
}
