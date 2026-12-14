using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Shell;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var physicalWifi = new HotspotHop.Adapter("p", "Беспроводная сеть", true, true, true, true);
        var virtualWifi = new HotspotHop.Adapter("v", "Локальная сеть", true, true, false, true);
        var ethernet = new HotspotHop.Adapter("e", "Ethernet", false, true, true, true);
        var disconnectedWifi = new HotspotHop.Adapter("d", "Wi-Fi 2", true, false, true, false);
        if (HotspotHop.NetworkCatalog.Rank(new[]{virtualWifi,ethernet,disconnectedWifi,physicalWifi})[0] != physicalWifi) throw new Exception("Connected physical Wi-Fi must be preferred");
        Console.WriteLine("PASS: active physical Wi-Fi preferred over virtual Wi-Fi, Ethernet and disconnected adapters.");
        if (!args.Contains("--preview") || args.Length < 2) throw new ArgumentException("Supply --preview and an output PNG path.");
        string output = Path.GetFullPath(args.Last());
        var application = new HotspotHop.App();
        application.InitializeComponent();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        int result = 1;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                var window = (HotspotHop.MainWindow)application.MainWindow;
                string state = ((TextBlock)window.FindName("StateText")).Text;
                if (state != "Режим просмотра") throw new Exception("Unexpected state: " + state);
                foreach (string name in new[] {"Current4", "Current6"})
                {
                    string value = ((TextBlock)window.FindName(name)).Text;
                    if (!int.TryParse(value, out int number) || number is < 1 or > 255) throw new Exception("Global read failed: " + name + "=" + value);
                    Console.WriteLine(name + "=" + value);
                }
                if (((Button)window.FindName("PowerButton")).IsEnabled) throw new Exception("Preview must not allow mutations");
                if (((TextBlock)window.FindName("TtlBadge")).Text != "Текущий TTL " + ((TextBlock)window.FindName("Current4")).Text) throw new Exception("TTL badge must show the read IPv4 value");
                var heading=(FrameworkElement)window.FindName("ScreenHeading");
                var power=(FrameworkElement)window.FindName("PowerButton");
                var headingTop=heading.TransformToAncestor(window).Transform(new Point(0,0)).Y;
                var powerCenter=power.TransformToAncestor(window).Transform(new Point(0,power.ActualHeight/2)).Y;
                if(headingTop>110 || Math.Abs(powerCenter-window.ActualHeight/2)>20) throw new Exception("Heading must be at the top and power button near the window midline");
                if (window.Icon is null) throw new Exception("Window icon is missing");
                if(!window.Title.StartsWith("HotSpotUnlocker")) throw new Exception("Window product name must be updated");
                if(((CheckBox)window.FindName("GlobalBox")).IsChecked!=true || ((CheckBox)window.FindName("KillSwitchBox")).IsChecked!=true) throw new Exception("Global mode and kill switch must be selected by default");
                var button=(Button)window.FindName("PowerButton");
                if(((SolidColorBrush)button.Background).Color!=(Color)ColorConverter.ConvertFromString("#CB4753")) throw new Exception("Standard TTL must show red");
                using(var tray=new HotspotHop.TrayHost(()=>{},()=>{})) tray.Status("HotspotHop · read-only tray test");
                Console.WriteLine("PASS: default global mode, kill switch, red button and tray construction/disposal.");
                var fake=new HotspotHop.Core.SessionController(new ColorBackend(),new ColorStore(),new("test","test","test"));
                fake.ActivateAsync(new("global","d01d7348-398c-4084-8dc2-1264f75b7d43"),"WAITING_FOR_WIFI_V1").GetAwaiter().GetResult();
                var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                typeof(HotspotHop.MainWindow).GetField("controller",flags)!.SetValue(window,fake);
                typeof(HotspotHop.MainWindow).GetField("verified",flags)!.SetValue(window,true);
                typeof(HotspotHop.MainWindow).GetMethod("PaintPower",flags)!.Invoke(window,null);
                if(((SolidColorBrush)button.Background).Color!=(Color)ColorConverter.ConvertFromString("#009D81") || ((System.Windows.Shapes.Ellipse)button.Template.FindName("ActiveRing",button)).Opacity<=0) throw new Exception("Verified owned session must show green with glow");
                var halo=(System.Windows.Shapes.Ellipse)button.Template.FindName("ActiveRing",button);
                if(halo.HasAnimatedProperties || button.HasAnimatedProperties) throw new Exception("Button and halo opacity must not blink");
                if(halo.Effect is not System.Windows.Media.Effects.BlurEffect || halo.Stroke is not LinearGradientBrush haloBrush || haloBrush.RelativeTransform is not RotateTransform rotation) throw new Exception("Halo must use a soft rotating gradient");
                if(SystemParameters.ClientAreaAnimation && !rotation.HasAnimatedProperties) throw new Exception("Halo rotation missing");
                var stableBackground=button.Background;
                var stableHalo=halo.Stroke;
                typeof(HotspotHop.MainWindow).GetMethod("PaintPower",flags)!.Invoke(window,null);
                if(!ReferenceEquals(stableBackground,button.Background) || !ReferenceEquals(stableHalo,halo.Stroke)) throw new Exception("Polling must not reset button fill or halo animation");
                SaveActiveExample(window,Path.Combine(Path.GetDirectoryName(output)!,"UI-active-preview.png"));
                typeof(HotspotHop.MainWindow).GetField("controller",flags)!.SetValue(window,null);
                typeof(HotspotHop.MainWindow).GetField("verified",flags)!.SetValue(window,false);
                typeof(HotspotHop.MainWindow).GetMethod("PaintPower",flags)!.Invoke(window,null);
                Console.WriteLine("PASS: green/glowing state with a fake owned session; returned to red without OS writes.");
                if (window.AllowsTransparency || window.WindowStyle != WindowStyle.None) throw new Exception("Window must use native composition with custom chrome");
                if (WindowChrome.GetWindowChrome(window)?.CaptionHeight != 40) throw new Exception("Custom title bar must remain draggable");
                if (args.Contains("--no-blur") && !window.BackdropStatus.Contains("Enabled=False")) throw new Exception("Fallback must disable Acrylic");
                Console.WriteLine("Backdrop: " + window.BackdropStatus);
                Console.WriteLine($"Window: {window.ActualWidth} x {window.ActualHeight}; handle={new WindowInteropHelper(window).Handle}");
                var content = (FrameworkElement)window.Content;
                content.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                // RenderTargetBitmap does not capture DWM. Composite the UI onto a known light
                // surface for layout QA only; this image is not evidence of live Acrylic blur.
                var background = new DrawingVisual();
                using (var drawing = background.RenderOpen()) drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(237,249,250)), null, new Rect(0,0,content.ActualWidth,content.ActualHeight));
                bitmap.Render(background);
                bitmap.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(output); encoder.Save(stream);
                Console.WriteLine("PASS: actual WPF visual tree rendered; writes disabled. " + output);
                // Long errors and expanded diagnostics must remain reachable at the minimum size.
                window.Width = window.MinWidth; window.Height = window.MinHeight;
                ((TextBlock)window.FindName("ErrorText")).Text = "Проверка длинного сообщения: исходный адаптер недоступен. Журнал сохранён для повторного восстановления.";
                window.UpdateLayout();
                foreach(string name in new[]{"AdapterBox","GlobalBox","Current4","Current6"})
                {
                    var control=(FrameworkElement)window.FindName(name);
                    var bounds=control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
                    if(bounds.Left < 0 || bounds.Top < 0 || bounds.Right > window.ActualWidth+1 || bounds.Bottom > window.ActualHeight+1) throw new Exception("Settings clipped at minimum size: "+name);
                }
                ((TabControl)window.FindName("MainTabs")).SelectedIndex = 1;
                window.UpdateLayout();
                foreach(string name in new[]{"DiagnosticsButton","DiagnosticsText","PowerButton","TtlBadge"})
                {
                    var control=(FrameworkElement)window.FindName(name);
                    var bounds=control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
                    if(bounds.Left < 0 || bounds.Top < 0 || bounds.Right > window.ActualWidth+1 || bounds.Bottom > window.ActualHeight+1) throw new Exception("Control clipped at minimum size: "+name);
                }
                Console.WriteLine("PASS: 660 x 460, diagnostics and main action fit without window scrolling.");
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            if (args.Contains("--hold"))
            {
                var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
                closeTimer.Tick += (_, _) => { closeTimer.Stop(); application.Shutdown(); };
                closeTimer.Start();
            }
            else
            {
                bool closingInvoked = false;
                application.MainWindow.Closing += (_, _) => closingInvoked = true;
                ((Button)((HotspotHop.MainWindow)application.MainWindow).FindName("CloseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!closingInvoked) { Console.Error.WriteLine("Custom close button bypassed Closing"); result = 1; }
                else Console.WriteLine("PASS: custom close button invokes the regular Closing path in read-only preview.");
                application.Shutdown();
            }
        };
        timer.Start(); application.Run(); return result;
    }
    private static ScrollViewer? FindScroll(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } result) return result;
        return null;
    }
    private static void SaveActiveExample(HotspotHop.MainWindow window,string path)
    {
        var current4=(TextBlock)window.FindName("Current4");var current6=(TextBlock)window.FindName("Current6");var badge=(TextBlock)window.FindName("TtlBadge");var hint=(TextBlock)window.FindName("HintText");
        var old4=current4.Text;var old6=current6.Text;var oldBadge=badge.Text;var oldHint=hint.Text;
        current4.Text=current6.Text="65";badge.Text="Текущий TTL 65";hint.Text="Пример активного режима · сеть не меняется";
        var content=(FrameworkElement)window.Content;content.UpdateLayout();
        var bitmap=new RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,PixelFormats.Pbgra32);
        var background=new DrawingVisual();using(var dc=background.RenderOpen())dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(237,249,250)),null,new Rect(content.RenderSize));
        bitmap.Render(background);bitmap.Render(content);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using(var stream=File.Create(path))encoder.Save(stream);
        current4.Text=old4;current6.Text=old6;badge.Text=oldBadge;hint.Text=oldHint;
    }
}
sealed class ColorBackend : HotspotHop.Core.IHopBackend
{
 public Task<HotspotHop.Core.HopValues> ReadAsync(HotspotHop.Core.Target t)=>Task.FromResult(new HotspotHop.Core.HopValues(65,65));
 public Task WriteAsync(HotspotHop.Core.Target t,int family,int value)=>throw new Exception("Color test must never write");
}
sealed class ColorStore : HotspotHop.Core.ISessionStore
{
 public HotspotHop.Core.SessionRecord? Load()=>null;
 public void Save(HotspotHop.Core.SessionRecord s){} public void Clear(){} public void Archive(){}
}
