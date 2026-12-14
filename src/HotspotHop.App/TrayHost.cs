using System.IO;
using System.Windows;
using Forms=System.Windows.Forms;

namespace HotspotHop;
internal sealed class TrayHost : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon drawingIcon;
    private readonly Forms.ContextMenuStrip menu;
    public TrayHost(Action show,Action exit)
    {
        using Stream stream=Application.GetResourceStream(new Uri("pack://application:,,,/HotSpotUnlocker;component/Assets/HotSpotUnlocker.ico"))!.Stream;
        drawingIcon=new System.Drawing.Icon(stream);
        menu=new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть",null,(_,_)=>show());
        menu.Items.Add("Выключить и выйти",null,(_,_)=>exit());
        icon=new Forms.NotifyIcon{Icon=drawingIcon,Text="HotSpotUnlocker · режим не включён",Visible=true,ContextMenuStrip=menu};
        icon.DoubleClick+=(_,_)=>show();
    }
    public void Status(string text)=>icon.Text=text.Length>63?text[..63]:text;
    public void Alert(string text)=>icon.ShowBalloonTip(7000,"HotSpotUnlocker",text,Forms.ToolTipIcon.Warning);
    public void Dispose(){icon.Visible=false;icon.Dispose();menu.Dispose();drawingIcon.Dispose();}
}
