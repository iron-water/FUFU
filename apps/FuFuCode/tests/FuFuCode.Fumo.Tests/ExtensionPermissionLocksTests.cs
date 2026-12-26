using global::Fumo.Extensions;
using global::Fumo.Kernel;
using global::Fumo.Security;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;

namespace FuFuCode.Fumo.Tests;

internal static class ExtensionPermissionLocksTests
{
    private const string Ram = "sample.machine.ramMiB";
    private const string Paths = "sample.writePrefixes";
    private const string Ports = "sample.ports";
    private const string Budget = "sample.budget";

    private static ExtensionManifest Manifest() => ExtensionManifest.Parse("""
        {
          "sdk":2,"id":"sample","version":"1","name":"Sample","fumo":"sample.dll",
          "permissionKeys":[
            {"key":"sample.machine.ramMiB","title":"RAM","schema":{"type":"integer","minimum":48,"maximum":8192},"defaultValue":512,
             "boundMode":"range","feature":"machine","valueScopes":["machine"]},
            {"key":"sample.writePrefixes","title":"Paths","schema":{"type":"array","uniqueItems":true,"maxItems":8,
             "items":{"type":"string","pattern":"^/[^/]+(?![\\s\\S])","x-maxUtf8Bytes":8}},"defaultValue":[],
             "boundMode":"itemEnum","feature":"events","valueScopes":["machine"]},
            {"key":"sample.ports","title":"Ports","schema":{"type":"array","uniqueItems":true,"items":{"type":"object",
             "required":["hostIp","hostPort"],"additionalProperties":false,"properties":{"hostIp":{"const":"127.0.0.1"},
             "hostPort":{"type":"integer","minimum":1024,"maximum":65535}}}},"defaultValue":[],
             "boundMode":"itemEnum","feature":"ports","valueScopes":["machine"]},
            {"key":"sample.budget","title":"Budget","schema":{"type":["integer","null"],"minimum":1,"maximum":9007199254740991},
             "defaultValue":null,"boundMode":"range","feature":"budget","valueScopes":["machine","task"]},
            {"key":"sample.mode","title":"Mode","schema":{"enum":["one","two"]},"defaultValue":"one",
             "boundMode":"valueEnum","feature":"machine","valueScopes":["machine"]}
          ]
        }
        """);

    private static JsonElement J(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static LockSpec Bound(string json) => new(PermissionLockState.Bounded, J(json));

    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("extension-permission-locks");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var store = new PermissionLockStore(data, project);
            var manifest = Manifest();
            checks.Check(store.Resolve(Ram).IsLocked, "extension key without metadata is fail-closed");
            checks.Throws<ArgumentException>(() => store.SetHumanLocked(Ram, true), "unregistered extension lock writes are rejected");
            store.ExtensionKeys.Register(manifest);
            store.ExtensionKeys.Register(Manifest());
            checks.Equal(Ram, store.RequireLockable("SAMPLE.MACHINE.RAMMIB").Key, "typed metadata keeps the canonical key spelling");
            checks.Check(store.Resolve(Ram).IsFree && !store.Resolve(Ram).Allows(J("8193")) && !store.Resolve(Ram).Allows(J("\"512\"")),
                "Free still validates type and hardware-independent schema");

            var declarations = manifest.PermissionKeys.ToArray();
            checks.Throws<ArgumentException>(() => store.ExtensionKeys.Register(manifest with { PermissionKeys =
                [declarations[0] with { Key = "other.machine.ramMiB" }] }), "an extension cannot claim another namespace");
            checks.Throws<ArgumentException>(() => store.ExtensionKeys.Register(manifest with { PermissionKeys =
                [declarations[0], declarations[0] with { Key = "sample.machine.rammib" }] }), "case-equivalent duplicate declarations fail");
            checks.Throws<ArgumentException>(() => store.ExtensionKeys.Register(manifest with { Id = "fumo", PermissionKeys =
                [declarations[0] with { Key = "fumo.newKey" }] }), "extension namespace cannot shadow host keys");
            checks.Throws<InvalidDataException>(() => store.ExtensionKeys.Register(manifest with { PermissionKeys =
                [declarations[0] with { Schema = J("""{"type":"integer","minimum":1,"maximum":8192}""") }] }),
                "issued metadata cannot be weakened by re-registration");
            checks.Throws<ArgumentException>(() => store.ExtensionKeys.Register(manifest with { PermissionKeys =
                [declarations[0] with { Key = "sample.external", Schema = J("""{"$ref":"file:///external"}""") }] }),
                "unresolved schema refs never become unenforced metadata");

            checks.Check(store.SetHuman(Ram, Bound("""{"minimum":256,"maximum":1024}""")).Success, "typed global range can be persisted");
            checks.Check(store.SetProject(Ram, Bound("""{"maximum":512}""")).Success, "typed project range can be persisted");
            checks.Check(store.SetHuman(Paths, Bound("""{"enum":["/Src","/src"]}""")).Success, "item enums preserve case-distinct guest paths");
            checks.Check(store.SetProject(Paths, Bound("""{"enum":["/Src"]}""")).Success, "item enums intersect per item");
            checks.Check(store.SetHuman(Ports, Bound("""{"enum":[{"hostIp":"127.0.0.1","hostPort":2048}]}""")).Success,
                "structured enum choices validate against the item schema");
            checks.Check(store.SetHumanLocked(CapabilityRegistry.SessionApproval, true).Success, "legacy locks coexist with extension keys");
            var dormant = new PermissionLockStore(data, project); // no runtime, manifest directory or loaded extension
            checks.Check(dormant.Resolve(Ram).Allows(J("512")) && !dormant.Resolve(Ram).Allows(J("513")), "typed global and project intersection survives reload");
            checks.Check(dormant.Resolve(Paths).Allows(J("[]")) && dormant.Resolve(Paths).Allows(J("""["/Src"]""")) &&
                !dormant.Resolve(Paths).Allows(J("""["/src"]""")) && !dormant.Resolve(Paths).Allows(J("""["/Src","/Src"]""")),
                "reload keeps exact ordinal item membership and rejects invalid input; empty input is not a wildcard");
            checks.Check(dormant.Resolve(Ports).Allows(J("""[{"hostPort":2048,"hostIp":"127.0.0.1"}]""")) &&
                !dormant.Resolve(Ports).Allows(J("""[{"hostPort":2048,"hostIp":"127.0.0.2"}]""")), "structured items compare exact fields, independent of JSON order");
            checks.Check(dormant.LoadError is null && dormant.IsLocked(CapabilityRegistry.SessionApproval), "dormant metadata preserves unrelated locks");
            checks.Throws<ArgumentException>(() => dormant.SetProject(Ports, Bound("""{"enum":[[{"hostIp":"127.0.0.1","hostPort":2048}]]}""")),
                "item bounds reject enums of entire arrays");
            checks.Throws<ArgumentException>(() => dormant.SetHuman(Ram, Bound("""{"enum":[512]}""")), "wrong bound mode cannot be written");
            dormant.SetProject(Paths, Bound("""{"enum":["/Other"]}"""));
            checks.Check(dormant.Resolve(Paths).IsLocked && !dormant.Resolve(Paths).Allows(J("[]")), "empty item intersection hard-locks, even for []");
            dormant.ClearProject(Paths);
            dormant.SetHuman(Budget, Bound("""{"maximum":9007199254740990}"""));
            checks.Check(!dormant.Resolve(Budget).Allows(J("null")) && dormant.Resolve(Budget).Allows(J("9007199254740990")) &&
                !dormant.Resolve(Budget).Allows(J("9007199254740991")), "nullable range cannot be bypassed with null or rounding");
            checks.Check(PermissionLockBound.TryParseHumanSpecForEntry("enum:/Src,/src", dormant.RequireLockable(Paths), out _, out var parsed, out _) &&
                parsed?.GetProperty("enum").GetArrayLength() == 2, "operator shorthand does not collapse case-distinct values");
            dormant.ClearHuman(Budget);

            await LiveCatalogAsync(checks, dormant, data, project);

            // A deliberately malformed persisted typed bound is not a widening and does not get overwritten.
            File.WriteAllText(dormant.ProjectFilePath!, """{"version":1,"locks":{"sample.machine.ramMiB":{"state":"bounded","bound":{"enum":[512]}}}}""");
            var corrupt = new PermissionLockStore(data, project);
            checks.Check(corrupt.Resolve(Ram).IsLocked && corrupt.LoadError is not null, "bad persisted typed rule fails closed");
            checks.Throws<InvalidDataException>(() => corrupt.ClearProject(Ram), "cannot overwrite the bad layer to obtain access");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task LiveCatalogAsync(Checks checks, PermissionLockStore store, string data, string project)
    {
        var log = new KernelEventLog();
        var tracker = new SessionLockTracker(log);
        var target = new ExtensionPermissionTarget("sample", "session", new(project, null, null, null, project), "owned-instance-a", "machine", J("{}"));
        var host = new KernelHost(project, project) { Agent = new AgentIdentity("root") };
        var settings = new AppSettingsStore(new AppDataLayout(data));
        var security = new SecurityPolicyStore(data);
        var provider = new FixtureHandler();
        var catalog = new PermissionCatalogService(settings, security, host, project, projectTrusted: () => true, locks: store,
            sessionLocks: tracker, extensionTarget: () => target, extensionDispatcher: provider);

        checks.Check(catalog.FindEntry(Ram) is { ValueStatus: "unknown", Value: null } &&
            await catalog.FindEntryAsync(Ram) is { ValueStatus: "observed", Value: JsonElement value } && value.GetInt32() == 384,
            "synchronous catalog never substitutes a default for an observed runtime value");
        checks.Check(await catalog.FindEntryAsync(Budget) is { ValueStatus: "observed", Value: JsonElement { ValueKind: JsonValueKind.Null } },
            "a real JSON null is distinct from an unobserved value");
        checks.Check(!catalog.SetValue(Ram, J("512"), human: true).Success, "no direct human-flag setter for extension values");
        checks.Check(!(await catalog.LockByModelAsync(Budget, J("""{"maximum":8}"""))).Success,
            "model cannot bound a nullable budget with no current finite value");
        checks.Check(!(await catalog.LockByModelAsync(Ram, J("""{"minimum":512}"""))).Success, "model tightening must preserve the observed value");
        checks.Check((await catalog.LockByModelAsync(Paths, J("""{"enum":["/Src"]}"""))).Success, "model can tighten an item set in its session");
        var replayed = new SessionLockTracker(log);
        replayed.UseExtensionKeys(store.ExtensionKeys);
        checks.Check(!store.Resolve(Paths, replayed.Get(Paths)).Allows(J("""["/src"]""")), "session lock replay uses the typed ordinal resolver");

        provider.PlanExtraPath = true;
        checks.Check(!(await catalog.SetValueAsync(Ram, J("512"))).Success && provider.Applications == 0,
            "complete effective plan includes and rejects implicit out-of-bound changes");
        provider.PlanExtraPath = false;
        provider.BeforeApply = () => store.SetHumanLocked(Ram, true);
        checks.Check(!(await catalog.SetValueAsync(Ram, J("512"))).Success && provider.Applications == 0,
            "receipt rejects a policy change between planning and SDK dispatch");
        provider.BeforeApply = null;

        var approval = await catalog.PrepareElevationAsync("e1", Ram, "grant", "512", null, "change one target", "session");
        checks.Check(approval.Supported && (await catalog.ApplyHumanElevationAsync(approval, ElevationDecisionScope.Session)).Applied &&
            store.IsLocked(Ram) && provider.Applications == 1, "human grant applies one exact value without clearing the persistent lock");
        checks.Check(!(await catalog.ApplyHumanElevationAsync(approval, ElevationDecisionScope.Session)).Applied,
            "one-shot approval cannot be replayed");
        var stale = await catalog.PrepareElevationAsync("e2", Ram, "grant", "512", null, "old target", "session");
        target = target with { TargetId = "owned-instance-b" };
        checks.Check(!(await catalog.ApplyHumanElevationAsync(stale, ElevationDecisionScope.Session)).Applied && provider.Applications == 1,
            "approval cannot follow a replacement target");
        var child = new PermissionCatalogService(settings, security, host with
        {
            Agent = new AgentIdentity("child", "team") { OperatorChain = ["parent"] },
        }, project, projectTrusted: () => true, locks: store, extensionTarget: () => target, extensionDispatcher: provider);
        checks.Check(!(await child.PrepareElevationAsync("e3", Ram, "grant", "512", null, "child", "session")).Supported,
            "an extension approval cannot bypass the parent ceiling");
        provider.Active = false;
        checks.Check(await catalog.FindEntryAsync(Ram) is { ValueStatus: "unavailable", Value: null } &&
            !(await catalog.SetValueAsync(Ram, J("512"))).Success, "unloaded extension reports unavailable and cannot be written even though its descriptor persists");
    }

    private sealed class FixtureHandler : IExtensionPermissionDispatcher, IExtensionPermissionHandler
    {
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal)
        {
            [Ram] = J("384"), [Paths] = J("[]"), [Ports] = J("[]"), [Budget] = J("null"),
        };
        public bool Active { get; set; } = true;
        public bool PlanExtraPath { get; set; }
        public Action? BeforeApply { get; set; }
        public int Applications { get; private set; }
        public string ExtensionId => "sample";
        private string Revision => "revision-" + Applications;
        public bool IsAvailable(string extensionId) => Active && extensionId == ExtensionId;
        public ValueTask<TResult> CallAsync<TResult>(string extensionId,
            Func<IExtensionPermissionHandler, CancellationToken, ValueTask<TResult>> invoke, CancellationToken ct) =>
            IsAvailable(extensionId) ? invoke(this, ct) : ValueTask.FromException<TResult>(new InvalidOperationException("unavailable"));
        public ValueTask<ExtensionPermissionSnapshot?> ReadAsync(ExtensionPermissionTarget target, CancellationToken ct) =>
            ValueTask.FromResult<ExtensionPermissionSnapshot?>(new(Revision, new Dictionary<string, JsonElement>(_values)));
        public ValueTask<IReadOnlyDictionary<string, JsonElement>> PlanAsync(ExtensionPermissionTarget target, string expectedRevision,
            IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct)
        {
            var plan = requested.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            if (PlanExtraPath) plan.Add(Paths, J("""["/src"]"""));
            return ValueTask.FromResult<IReadOnlyDictionary<string, JsonElement>>(plan);
        }
        public ValueTask<PolicyMutationResult> ApplyAsync(ExtensionPermissionTarget target, string expectedRevision,
            IReadOnlyDictionary<string, JsonElement> candidate, Action beforeDispatch, CancellationToken ct)
        {
            if (Revision != expectedRevision) return ValueTask.FromResult(new PolicyMutationResult(false, "stale target revision"));
            BeforeApply?.Invoke();
            beforeDispatch();
            foreach (var (key, value) in candidate) _values[key] = value;
            Applications++;
            return ValueTask.FromResult(new PolicyMutationResult(true, "applied"));
        }
    }
}
