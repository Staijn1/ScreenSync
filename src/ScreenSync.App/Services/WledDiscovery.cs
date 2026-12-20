using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Zeroconf;

namespace ScreenSync.App.Services;

internal sealed record WledTarget(string Address, string Name, string? MdnsName = null)
{
    public override string ToString() => Address == Name ? Address : $"{Name} · {Address}";

    internal bool Matches(string host) => Address.Equals(host, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(MdnsName, host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
}

internal static class WledDiscovery
{
    internal static async Task<WledTarget[]> FindAsync(CancellationToken token)
    {
        var responses = await ZeroconfResolver.ResolveAsync("_wled._tcp.local.", TimeSpan.FromSeconds(2),
            retries: 1, cancellationToken: token);
        var targets = responses.SelectMany(host => host.IPAddresses
                .Where(address => IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                .Select(address => new WledTarget(address, host.DisplayName, $"{host.DisplayName}.local")))
            .DistinctBy(target => target.Address);

        var devices = await Task.WhenAll(targets.Select(target => ReadNameAsync(target, token)));
        return devices.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(device => device.Address).ToArray();
    }

    private static async Task<WledTarget> ReadNameAsync(WledTarget target, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var device = await WledDevice.ConnectAsync(target.Address, timeout.Token, "WledDiscovery");
            string name = device.Name.Trim();
            return name.Length == 0 || name.Equals("WLED", StringComparison.OrdinalIgnoreCase)
                ? target
                : target with { Name = name };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // A device can advertise itself even when its HTTP API is slow to answer.
            return target;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return target;
        }
    }
}
