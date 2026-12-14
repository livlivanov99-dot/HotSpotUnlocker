using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace HotspotHop;
internal static class WifiDisconnect
{
    public static bool Connected(string id) => NetworkInterface.GetAllNetworkInterfaces().Any(n =>
        Guid.TryParse(n.Id,out var actual) && Guid.TryParse(id,out var expected) && actual==expected && n.OperationalStatus==OperationalStatus.Up);
    public static void Disconnect(string id)
    {
        var guid=Guid.Parse(id);
        // Never disconnect another network interface or disable adapter hardware.
        var nic=NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(n=>Guid.TryParse(n.Id,out var value)&&value==guid);
        if(nic is null || nic.NetworkInterfaceType!=NetworkInterfaceType.Wireless80211) throw new InvalidOperationException("Kill switch требует выбранного Wi-Fi адаптера.");
        uint error=WlanOpenHandle(2,IntPtr.Zero,out _,out var client);
        if(error!=0) throw new Win32Exception((int)error);
        try { error=WlanDisconnect(client,ref guid,IntPtr.Zero); if(error!=0) throw new Win32Exception((int)error); }
        finally { WlanCloseHandle(client,IntPtr.Zero); }
    }
    public static async Task ConfirmDisconnectedAsync(string id)
    {
        if(!Connected(id)) return;
        Disconnect(id);
        for(int i=0;i<20;i++) { await Task.Delay(100); if(!Connected(id)) return; }
        throw new IOException("Windows пока не подтвердила разрыв Wi-Fi. Исходные TTL не восстанавливались; повторная попытка будет автоматически.");
    }
    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version,IntPtr reserved,out uint negotiated,out IntPtr client);
    [DllImport("wlanapi.dll")] private static extern uint WlanDisconnect(IntPtr client,ref Guid guid,IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr client,IntPtr reserved);
}
