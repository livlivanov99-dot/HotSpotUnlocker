using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using HotspotHop.Core;
using Microsoft.Win32;

namespace HotspotHop;

internal static class PowerShell
{
    public static async Task<string> RunAsync(string script)
    {
        string wrapped = "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); try { " + script + " } catch { [Console]::Error.Write($_.Exception.Message); exit 1 }";
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped)) }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить Windows PowerShell.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // Wait for termination before allowing rollback: no late child write after restore.
            process.Kill(true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw new TimeoutException("Windows PowerShell не ответил за 20 секунд; требуется проверка/откат.");
        }
        string result = await output.ConfigureAwait(false);
        string errors = await error.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new IOException($"Windows PowerShell ({process.ExitCode}): {errors.Trim()}");
        return result.Trim();
    }
}
internal sealed class WindowsBackend : IHopBackend
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpStatisticsEx([Out] uint[] stats, uint family);
    public static int ReadGlobal(int family)
    {
        var stats = new uint[23]; // MIB_IPSTATS: 23 DWORD fields; dwDefaultTTL is field 1.
        uint error = GetIpStatisticsEx(stats, family == 4 ? 2u : 23u);
        if (error != 0) throw new Win32Exception((int)error);
        if (stats[1] is < 1 or > 255) throw new IOException("Windows вернула недопустимый общий Hop Limit.");
        return checked((int)stats[1]);
    }
    private static string Resolve(Target target)
    {
        if (!Guid.TryParse(target.AdapterId, out var guid)) throw new IOException("Неверный идентификатор адаптера.");
        return "$a=@(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq [guid]'" + guid + "' }); if($a.Count -ne 1){throw 'Исходный адаптер недоступен. Журнал сохранён.'}; $i=$a[0].ifIndex; ";
    }
    public async Task<HopValues> ReadAsync(Target target)
    {
        if (target.Mode == "global") return new(ReadGlobal(4), ReadGlobal(6));
        string json = await PowerShell.RunAsync(Resolve(target) + " $v4=Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4 -PolicyStore ActiveStore; $v6=Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv6 -PolicyStore ActiveStore; if($null -eq $v4.CurrentHopLimit -or $null -eq $v6.CurrentHopLimit){throw 'CurrentHopLimit недоступен для одного из протоколов'}; @{IPv4=[int]$v4.CurrentHopLimit; IPv6=[int]$v6.CurrentHopLimit} | ConvertTo-Json -Compress").ConfigureAwait(false);
        return JsonSerializer.Deserialize<HopValues>(json) ?? throw new IOException("Не удалось прочитать TTL.");
    }
    public async Task WriteAsync(Target target, int family, int value)
    {
        if (family is not (4 or 6) || value is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(value));
        if (target.Mode == "global")
        {
            if (value == 0) throw new ArgumentOutOfRangeException(nameof(value));
            // Absolute system executable, fixed arguments, explicit temporary store.
            await PowerShell.RunAsync($@"& ""$env:SystemRoot\System32\netsh.exe"" interface ipv{family} set global defaultcurhoplimit={value} store=active; if($LASTEXITCODE -ne 0){{throw ""netsh: код $LASTEXITCODE""}}").ConfigureAwait(false);
        }
        else await PowerShell.RunAsync(Resolve(target) + $"Set-NetIPInterface -InterfaceIndex $i -AddressFamily IPv{family} -CurrentHopLimit {value} -PolicyStore ActiveStore -Confirm:$false").ConfigureAwait(false);
    }
    public async Task<int> ReadFamilyAsync(Target target, int family)
    {
        if (target.Mode == "global") return ReadGlobal(family);
        string value = await PowerShell.RunAsync(Resolve(target) + $"$v=Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv{family} -PolicyStore ActiveStore; if($null -eq $v.CurrentHopLimit){{throw 'CurrentHopLimit недоступен'}}; [Console]::Write([int]$v.CurrentHopLimit)").ConfigureAwait(false);
        if (!int.TryParse(value, out int parsed) || parsed is < 0 or > 255) throw new IOException("Не удалось прочитать CurrentHopLimit.");
        return parsed;
    }
}
internal record Adapter(string Id, string Name, bool Wifi, bool Up = false, bool Physical = false, bool HasGateway = false)
{
    public override string ToString() => Name + (Wifi ? " · Wi-Fi" : " · сетевой адаптер");
}
internal static class NetworkCatalog
{
    public static Adapter[] Adapters() => Rank(NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
        .Select(n => new Adapter(n.Id, n.Name, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
            n.OperationalStatus == OperationalStatus.Up, false, n.GetIPProperties().GatewayAddresses.Count > 0)));
    internal static Adapter[] Rank(IEnumerable<Adapter> adapters) => adapters
        .OrderByDescending(a => a.Up && a.Wifi && a.Physical && a.HasGateway)
        .ThenByDescending(a => a.Up && a.Wifi && a.HasGateway)
        .ThenByDescending(a => a.Up && a.Wifi && a.Physical)
        .ThenByDescending(a => a.Up && a.HasGateway).ThenByDescending(a => a.Up).ThenByDescending(a => a.Wifi).ToArray();
    public static async Task<Adapter[]> AdaptersAsync()
    {
        var adapters = Adapters();
        try
        {
            string json = await PowerShell.RunAsync("ConvertTo-Json -Compress -InputObject @(Get-NetAdapter -Physical | Select-Object InterfaceGuid)").ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var physical = document.RootElement.EnumerateArray().Select(e => Guid.Parse(e.GetProperty("InterfaceGuid").GetString()!)).ToHashSet();
            return Rank(adapters.Select(a => a with { Physical = Guid.TryParse(a.Id, out var guid) && physical.Contains(guid) }));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or FormatException)
        { return adapters; } // Read-only .NET discovery remains available if NetAdapter metadata is unavailable.
    }
    public static async Task<string> FingerprintAsync(Adapter adapter)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(n => n.Id == adapter.Id && n.OperationalStatus == OperationalStatus.Up)
            ?? throw new IOException("Адаптер отключён.");
        var ip = nic.GetIPProperties();
        string gateways = string.Join(",", ip.GatewayAddresses.Select(x => x.Address.ToString()).Order());
        if (gateways.Length == 0) throw new IOException("У адаптера нет шлюза. Подключитесь к точке доступа.");
        if (!Guid.TryParse(adapter.Id, out var guid)) throw new IOException("Не удалось определить адаптер.");
        string profiles = await PowerShell.RunAsync("$a=@(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq [guid]'" + guid + "' }); if($a.Count -ne 1){throw 'Адаптер недоступен'}; $p=@(Get-NetConnectionProfile -InterfaceIndex $a[0].ifIndex); if($p.Count -ne 1){throw 'Не удалось однозначно определить сетевой профиль'}; [ordered]@{ProfileName=[string]$p[0].Name; AdapterId=[string]$a[0].InterfaceGuid} | ConvertTo-Json -Depth 5 -Compress").ConfigureAwait(false);
        return adapter.Id + "|" + gateways + "|" + profiles;
    }
}
internal static class LocalState
{
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HotspotHop");
    public static void SecureDirectory()
    {
        var dir = Directory.CreateDirectory(DirectoryPath);
        // Do not follow a user-controlled junction when writing elevated state.
        for (DirectoryInfo? p = dir; p is not null; p = p.Parent)
            if ((p.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Путь журнала содержит перенаправление. Запуск заблокирован.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
        foreach (var file in dir.GetFiles())
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Журнал содержит перенаправление. Запуск заблокирован.");
    }
    public static async Task<SessionContext> ContextAsync()
    {
        string boot = await PowerShell.RunAsync("(Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('O', [Globalization.CultureInfo]::InvariantCulture)").ConfigureAwait(false);
        if (!DateTimeOffset.TryParse(boot, out _)) throw new IOException("Не удалось проверить загрузочную сессию Windows.");
        string machine = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null)?.ToString() ?? throw new IOException("Не удалось определить компьютер.");
        return new(machine, WindowsIdentity.GetCurrent().User!.Value, boot);
    }
}
