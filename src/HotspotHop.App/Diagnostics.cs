using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HotspotHop;

internal record DiagnosticResult(string Name, string Detail);
internal interface IDiagnosticCheck
{
    string Name { get; }
    Task<string> CheckAsync(CancellationToken token);
}
internal sealed class DelegateCheck(string name, Func<CancellationToken, Task<string>> check) : IDiagnosticCheck
{
    public string Name => name;
    public Task<string> CheckAsync(CancellationToken token) => check(token);
}
internal static class Diagnostics
{
    // Checks use the OS route. They are NOT proof of a carrier policy or of the selected adapter's path.
    public static async Task<IReadOnlyList<DiagnosticResult>> RunAsync(Adapter? adapter)
    {
        IDiagnosticCheck[] checks =
        [
            new DelegateCheck("Сетевой профиль", async _ => adapter is null ? "Адаптер не выбран" : await NetworkCatalog.FingerprintAsync(adapter)),
            new DelegateCheck("DNS", async t =>
            {
                var addresses = await Dns.GetHostAddressesAsync("www.microsoft.com", t);
                return $"Ответ получен: A={addresses.Count(x => x.AddressFamily == AddressFamily.InterNetwork)}, AAAA={addresses.Count(x => x.AddressFamily == AddressFamily.InterNetworkV6)}";
            }),
            new DelegateCheck("TCP / IPv4", t => TcpAsync(IPAddress.Parse("1.1.1.1"), t)),
            new DelegateCheck("TCP / IPv6", t => TcpAsync(IPAddress.Parse("2606:4700:4700::1111"), t)),
            new DelegateCheck("Интернет / HTTPS", async t =>
            {
                using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
                using var client = new HttpClient(handler);
                using var response = await client.GetAsync("https://www.msftconnecttest.com/connecttest.txt", HttpCompletionOption.ResponseHeadersRead, t);
                if (!response.IsSuccessStatusCode) return $"HTTP {(int)response.StatusCode}: доступ к контрольному узлу не подтверждён";
                // Bounded content, no cookies, credentials, telemetry or uploaded diagnostics.
                using var stream = await response.Content.ReadAsStreamAsync(t);
                byte[] buffer = new byte[129]; int length = 0;
                while (length < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(length), t);
                    if (read == 0) break;
                    length += read;
                }
                return System.Text.Encoding.UTF8.GetString(buffer, 0, length).Trim() == "Microsoft Connect Test"
                    ? "Контрольный ответ получен" : "Ответ отличается: возможен портал входа или подмена";
            })
        ];
        return await Task.WhenAll(checks.Select(async check =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            try { return new DiagnosticResult(check.Name, await check.CheckAsync(timeout.Token)); }
            catch (Exception ex) { return new DiagnosticResult(check.Name, "Не подтверждено: " + (ex is OperationCanceledException ? "тайм-аут" : ex.Message)); }
        }));
    }
    private static async Task<string> TcpAsync(IPAddress address, CancellationToken token)
    {
        using var client = new TcpClient(address.AddressFamily);
        await client.ConnectAsync(address, 443, token);
        return "TCP :443 установлен через текущий маршрут Windows";
    }
}
