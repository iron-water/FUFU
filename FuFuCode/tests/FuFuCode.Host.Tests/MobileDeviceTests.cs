using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;
using Kind = FuFuCode.Core.BrowserRelay.BrowserRelayDeviceStore.PairOutcomeKind;

namespace FuFuCode.Host.Tests;

internal static class MobileDeviceTests
{
    public static async Task RunAsync()
    {
        var tests = new Checks();
        var root = Directory.CreateTempSubdirectory("fufucode-mobile-ledger-");
        try
        {
            var layout = new AppDataLayout(root.FullName);
            var stores = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
                Task.Run(() => new BrowserRelayDeviceStore(layout))));
            var store = stores[0];
            tests.Check(Guid.TryParseExact(store.HostId, "N", out var id) && id != Guid.Empty &&
                stores.All(s => s.HostId == store.HostId), "concurrent first open agrees on one host identity");
            tests.Check(new BrowserRelayDeviceStore(layout).HostId == store.HostId,
                "reopened root keeps host identity");
            var other = new BrowserRelayDeviceStore(new AppDataLayout(Path.Combine(root.FullName, "other")));
            tests.Check(other.HostId != store.HostId, "independent roots have separate identities");
            CheckPairing(store, tests);
            CheckHostPairing(store, tests);
            await CheckConcurrency(stores, tests);
            CheckMigration(other, tests);
            CheckFailedWrite(store, tests);
            var identityPath = Path.Combine(root.FullName, "browser-relay", "host-id");
            File.WriteAllText(identityPath, "invalid");
            tests.Throws<InvalidDataException>(() => new BrowserRelayDeviceStore(layout), "invalid host identity is never silently replaced");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckPairing(BrowserRelayDeviceStore store, Checks tests)
    {
        store.ConfigureLegacyCredentials("1234", "legacy-test");
        tests.Check(store.TryPair("1234", null, null).Kind == Kind.Success &&
            store.AuthorizeToken("legacy-test", out var legacy) && legacy == "legacy-local", "loopback PIN compatibility");
        tests.Check(store.TryPair("1234", null, null, allowLegacy: false).Kind == Kind.InvalidCode &&
            !store.AuthorizeToken("legacy-test", out _, allowLegacy: false) &&
            store.TryPairMobile("1234", null, null).Kind == Kind.InvalidCode &&
            !store.AuthorizeMobile("legacy-test", out _), "PIN and static token require explicit legacy access");

        var code = store.GenerateMobilePairingCode([]);
        tests.Check(code.Length == 6 && code.All(char.IsAsciiDigit), "ASCII mobile code");
        foreach (var invalid in new[] { " " + code, code + "\n", code.Insert(2, "-"), "１２３４５６" })
            tests.Check(store.TryPairMobile(invalid, null, null).Kind == Kind.InvalidCode, "mobile rejects decorated or non-ASCII code");
        tests.Check(store.TryPair(code, null, null).Kind == Kind.LockedOut &&
            store.TryPairMobile(code, null, null).Kind == Kind.LockedOut, "fifth failure locks both routes");
        var expired = store.GeneratePairingCode(TimeSpan.FromSeconds(-1)).Code;
        tests.Check(store.TryPairMobile(expired, null, null).Kind == Kind.InvalidCode, "expired mobile code rejected");
        tests.Throws<ArgumentException>(() => store.GenerateMobilePairingCode(["admin"]), "unknown scope rejected");
        tests.Throws<ArgumentException>(() => store.GenerateMobilePairingCode(["Control"]), "scope names are case sensitive");

        string[] scopes = ["approve", "approve"];
        code = store.GenerateMobilePairingCode(scopes);
        scopes[0] = "export";
        tests.Check(store.TryPair(code, null, null).Kind == Kind.InvalidCode, "mobile-only code cannot be redeemed by a browser");
        var paired = store.TryPairMobile(code, "Phone", new string('x', 220));
        tests.Check(paired.Kind == Kind.Success && paired.Scopes is ["read", "approve"] &&
            store.TryPairMobile(code, null, null).Kind == Kind.InvalidCode, "scope snapshot, forced read and single use");
        tests.Check(store.AuthorizeMobile(paired.Token, out var mobile) && mobile is { DeviceType: "mobile", TokenSha256: "", UserAgent.Length: 200 } &&
            mobile.DeviceId == paired.DeviceId && mobile.Scopes is ["read", "approve"], "mobile authorization returns a redacted record");
        paired.Scopes![0] = "export";
        mobile!.Scopes![1] = "control";
        store.ListDevices().Single().Scopes![0] = "export";
        tests.Check(store.AuthorizeMobile(paired.Token, out var unchanged) && unchanged!.Scopes is ["read", "approve"],
            "callers do not own the stored scope array");
        store.ConfigureLegacyCredentials("1234", paired.Token);
        tests.Check(!store.AuthorizeToken(paired.Token, out var oldId) && oldId is null &&
            store.TryPair("1234", null, null).Kind == Kind.InvalidCode &&
            !store.AuthorizeMobile(paired.Token + " ", out _), "no static fallback for a mobile credential");
        var disk = File.ReadAllText(store.LedgerPath);
        using var json = JsonDocument.Parse(disk);
        tests.Check(json.RootElement.GetProperty("Devices").GetArrayLength() == 0 &&
            !disk.Contains(paired.Token!, StringComparison.Ordinal) &&
            !paired.ToString().Contains(paired.Token!, StringComparison.Ordinal) &&
            disk.Contains(BrowserRelayDeviceStore.HashToken(paired.Token!), StringComparison.Ordinal),
            "old ledger readers cannot see mobile devices and plaintext is never persisted or logged");

        var browserCode = store.GenerateBrowserPairingCode().Code;
        tests.Check(store.TryPairMobile(browserCode, null, null).Kind == Kind.InvalidCode, "browser-issued codes cannot create a phone");
        var browser = store.TryPair(browserCode, "Browser", null, allowLegacy: false);
        tests.Check(browser.Kind == Kind.Success && store.AuthorizeToken(browser.Token, out _, allowLegacy: false) &&
            !store.AuthorizeMobile(browser.Token, out var denied) && denied is null, "ordinary extension works outside legacy mode only on its route");
        var common = store.GeneratePairingCode().Code;
        var defaults = store.TryPairMobile(common, browser.Token, paired.Token);
        var visible = store.ListDevices().Single(d => d.DeviceId == defaults.DeviceId);
        tests.Check(visible.Label == "Mobile" && visible.UserAgent is null &&
            !File.ReadAllText(store.LedgerPath).Contains(browser.Token!, StringComparison.Ordinal),
            "metadata cannot reflect a device credential into the ledger");
        tests.Check(defaults.Scopes is ["read", "control", "approve", "teams"] &&
            store.TryPair(common, null, null).Kind == Kind.InvalidCode, "default mobile scopes exclude export, shared code cannot be replayed");
        tests.Check(store.TryPairMobile(store.GenerateMobilePairingCode(["export"]), null, null).Scopes is ["read", "export"],
            "explicit export has no implicit control, teams or approval");
        tests.Check(store.RevokeAll() == 4, "bulk revocation clears both device types");
    }

    private static void CheckHostPairing(BrowserRelayDeviceStore store, Checks tests)
    {
        string[] configured = ["teams", "teams"];
        var earliestExpiry = DateTimeOffset.UtcNow.AddMinutes(5);
        var (code, expires) = store.GenerateHostPairingCode(configured);
        tests.Check(code.Length == 6 && code.All(char.IsAsciiDigit) && expires >= earliestExpiry &&
            expires <= DateTimeOffset.UtcNow.AddMinutes(5), "host issues a six-digit ASCII code with a five-minute lifetime");
        configured[0] = "export";
        var mobile = store.TryPairMobile(code, "Phone", null);
        tests.Check(mobile.Scopes is ["read", "teams"] && store.AuthorizeMobile(mobile.Token, out var device) &&
            device?.Scopes is ["read", "teams"] && store.TryPair(code, null, null).Kind == Kind.InvalidCode,
            "host code snapshots the mobile scope ceiling and is spent after mobile redemption");

        var browserCode = store.GenerateHostPairingCode(["export"]).Code;
        var browser = store.TryPair(browserCode, "Browser", null, allowLegacy: false);
        tests.Check(browser.Kind == Kind.Success && browser.Scopes is null &&
            store.AuthorizeToken(browser.Token, out _, allowLegacy: false) && !store.AuthorizeMobile(browser.Token, out _) &&
            store.TryPairMobile(browserCode, null, null).Kind == Kind.InvalidCode,
            "a browser may redeem a host code once without inheriting mobile scopes");

        var superseded = store.GenerateHostPairingCode(["control", "approve", "export"]).Code;
        var restricted = store.GenerateHostPairingCode([]).Code;
        tests.Check(store.TryPairMobile(superseded, null, null).Kind == Kind.InvalidCode &&
            store.TryPairMobile(restricted, null, null).Scopes is ["read"],
            "reissuing a host code invalidates the prior grant and empty configuration gives read only");
        tests.Throws<ArgumentException>(() => store.GenerateHostPairingCode(["admin"]), "unknown host scopes are rejected");
        tests.Check(store.RevokeAll() == 3, "host pairing issued exactly three devices");
    }

    private static async Task CheckConcurrency(BrowserRelayDeviceStore[] stores, Checks tests)
    {
        var store = stores[0];
        var code = store.GeneratePairingCode().Code;
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => i % 2 == 0
            ? store.TryPair(code, null, null) : store.TryPairMobile(code, null, null))));
        tests.Check(results.Count(result => result.Kind == Kind.Success) == 1 && store.RevokeAll() == 1,
            "concurrent old and new redemptions issue exactly one credential");
        var grants = await Task.WhenAll(stores.Select(s => Task.Run(() =>
            s.TryPairMobile(s.GenerateMobilePairingCode([]), "Phone", null))));
        tests.Check(grants.All(g => g.Kind == Kind.Success && g.Scopes is ["read"]) &&
            store.ListDevices().Count == grants.Length && store.ListDevices().All(d => d.TokenSha256.Length == 0),
            "simultaneous ledger writes retain all read-only devices");

        var notices = new ConcurrentBag<string>();
        store.DeviceRevoked += _ => throw new InvalidOperationException("test observer");
        store.DeviceRevoked += revoked =>
        {
            if (!store.ListDevices().Any(d => d.DeviceId == revoked)) notices.Add(revoked);
        };
        var first = grants[0];
        var races = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => store.RevokeDevice(first.DeviceId!))));
        tests.Check(races.Count(removed => removed) == 1 && notices.Count == 1 &&
            !stores[1].AuthorizeMobile(first.Token, out _), "committed revocation fires once outside the lock and reaches other readers");
        tests.Check(store.RevokeAll() == grants.Length - 1 && store.RevokeAll() == 0 &&
            notices.Count == grants.Length && notices.Distinct().Count() == grants.Length &&
            grants.All(g => !stores[1].AuthorizeMobile(g.Token, out _)), "all revoked IDs delivered even after observer failure");
    }

    private static void CheckMigration(BrowserRelayDeviceStore store, Checks tests)
    {
        const string previous = "fixture-browser-token";
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        var row = new { DeviceId = "old-device", Label = "Existing", UserAgent = "Test", CreatedUtc = now, LastSeenUtc = now,
            TokenSha256 = BrowserRelayDeviceStore.HashToken(previous) };
        File.WriteAllText(store.LedgerPath, JsonSerializer.Serialize(new { Version = 1, Devices = new[] { row } }),
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        tests.Check(store.AuthorizeToken(previous, out var id) && id == row.DeviceId && !store.AuthorizeMobile(previous, out _),
            "v1 records without type or scopes remain browser-only after last-seen update");
        var phone = store.TryPairMobile(store.GenerateMobilePairingCode([]), null, null);
        var data = JsonNode.Parse(File.ReadAllText(store.LedgerPath))!;
        var saved = data["MobileDevices"]![0]!;
        foreach (var invalid in new string[][] { ["control"], ["read", "admin"], ["read", "read"], [] })
        {
            saved["Scopes"] = JsonSerializer.SerializeToNode(invalid);
            File.WriteAllText(store.LedgerPath, data.ToJsonString());
            tests.Check(!store.AuthorizeMobile(phone.Token, out _) && !store.AuthorizeToken(phone.Token, out _),
                "invalid persisted scopes never broaden or downgrade access");
        }
        saved["Scopes"] = JsonSerializer.SerializeToNode(new[] { "read" });
        saved["DeviceType"] = "browser";
        File.WriteAllText(store.LedgerPath, data.ToJsonString());
        tests.Check(!store.AuthorizeMobile(phone.Token, out _), "wrong persisted device type rejected");
        var broken = File.ReadAllText(store.LedgerPath);
        tests.Throws<InvalidDataException>(() => store.RevokeAll(), "damaged ledger refuses replacement");
        tests.Check(File.ReadAllText(store.LedgerPath) == broken, "damaged ledger retained");
    }

    private static void CheckFailedWrite(BrowserRelayDeviceStore store, Checks tests)
    {
        if (OperatingSystem.IsWindows())
        {
            var existing = store.TryPairMobile(store.GenerateMobilePairingCode([]), null, null);
            var notices = 0;
            store.DeviceRevoked += _ => notices++;
            var writeFailed = false;
            // Allow the read, then deny atomic replacement of the committed ledger.
            using (File.Open(store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { store.RevokeDevice(existing.DeviceId!); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { writeFailed = true; }
            }
            tests.Check(writeFailed && notices == 0 && store.AuthorizeMobile(existing.Token, out _),
                "failed atomic replacement keeps the committed device and emits no revocation");
            tests.Check(store.RevokeDevice(existing.DeviceId!) && notices == 1, "a later revoke can commit normally");
        }
        var code = store.GenerateMobilePairingCode([]);
        File.Delete(store.LedgerPath);
        Directory.CreateDirectory(store.LedgerPath);
        var failed = false;
        try { store.TryPairMobile(code, null, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        finally { Directory.Delete(store.LedgerPath); }
        tests.Check(failed && store.ListDevices().Count == 0 &&
            store.TryPairMobile(code, null, null).Kind == Kind.InvalidCode, "persistence failure issues no token and cannot replay a code");
    }
}
