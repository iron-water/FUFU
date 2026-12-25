using System.Net;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class MobileHostSettingsTests
{
    public static async Task RunAsync()
    {
        static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
        }
        // No listener is started for the configuration-only cases below.
        Check(HostBrowserRelayService.ResolveBind(null, null).Equals(IPAddress.Loopback), "default loopback");
        Check(HostBrowserRelayService.ResolveBind(null, "::1").Equals(IPAddress.IPv6Loopback), "IPv6 settings");
        Check(HostBrowserRelayService.ResolveBind("127.0.0.1", "::1").Equals(IPAddress.Loopback), "CLI overrides file");
        Check(HostBrowserRelayService.ResolveBind(null, "192.0.2.18").Equals(IPAddress.Parse("192.0.2.18")), "configured interface");
        foreach (var bad in new[] { "::", "0.0.0.0", "not an IP address" })
            Check(HostBrowserRelayService.ResolveBind(null, bad).Equals(IPAddress.Loopback), "invalid or wildcard settings");

        var root = Directory.CreateTempSubdirectory("mobile-host-");
        try
        {
            var layout = new AppDataLayout(root.FullName);
            var settings = Path.Combine(layout.Root, "browser-settings.json");
            File.WriteAllText(settings, JsonSerializer.Serialize(new { browserRelayBind = "127.0.0.1", mobileScopes = new[] { "read" } }));
            var options = new HostRuntimeOptions(layout)
            {
                ExtensionRoots = [], SchedulePollInterval = TimeSpan.Zero,
                BrowserRelayEnabled = true, BrowserRelayPort = 0
            };
            string hostId;
            string? token;
            await using (var first = await HostRuntime.StartAsync(options))
            {
                var relay = first.BrowserRelay!;
                hostId = relay.Server.HostId;
                var endpoint = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout).Single();
                Check(endpoint.HostId == hostId, "native registry stable id");
                var outcome = relay.Server.Devices.TryPairMobile(relay.GeneratePairingCode().Code, "isolated phone", null);
                Check(outcome.Scopes is ["read"], "settings restrict issued credential");
                token = outcome.Token;
                File.WriteAllText(settings, "{\"mobileScopes\":[\"control\"]}");
                var next = relay.Server.Devices.TryPairMobile(relay.GeneratePairingCode().Code, "second", null);
                Check(next.Scopes is ["read", "control"], "scope changes apply to new codes");
                Check(relay.Server.Devices.AuthorizeMobile(token, out var previous) && previous?.Scopes is ["read"], "no scope elevation for existing device");
            }
            await using var second = await HostRuntime.StartAsync(options);
            var server = second.BrowserRelay!.Server;
            Check(server.HostId == hostId, "port and process changes do not change host identity");
            Check(server.Devices.AuthorizeMobile(token, out var record) && record?.Scopes is ["read"], "device survives restart");
            Console.WriteLine("PASS mobile listener, identity and scoped pairing across isolated host restarts");
        }
        finally { root.Delete(recursive: true); }
    }
}
