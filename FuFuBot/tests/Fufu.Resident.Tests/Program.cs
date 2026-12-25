using System.Text.Json;
using FuFuCode.Fufu.Bot;

var root = Path.Combine(Path.GetTempPath(), "fufu-resident-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    Console.WriteLine("PASS: " + description);
    checks++;
}

try
{
    var first = new ResidentCore(root);
    var second = new ResidentCore(Path.Combine(root, "."));
    first.WriteMemory(ResidentMemoryScope.User, "# Preserved\n");
    var third = new ResidentCore(root);
    Check(third.ReadMemory(ResidentMemoryScope.User) == "# Preserved\n", "initialization preserves existing memory");

    var originalIdentity = first.UpdateIdentity(i => i with { Name = "test identity" });
    Check(second.Identity == originalIdentity, "identity is shared by instances");
    Check(new ResidentCore(root).Identity == originalIdentity, "initialization preserves identity");

    const int entries = 200;
    await Task.WhenAll(Enumerable.Range(0, entries).Select(i => Task.Run(() =>
        (i % 2 == 0 ? first : second).AppendMemory(ResidentMemoryScope.User, $"unique-entry-{i:D3}"))));
    var memory = third.ReadMemory(ResidentMemoryScope.User);
    Check(Enumerable.Range(0, entries).All(i => memory.Contains($"unique-entry-{i:D3}", StringComparison.Ordinal)),
        "concurrent appends from two normalized-root instances retain every entry");
    Check(memory.Split('\n').Count(line => line.Contains("unique-entry-", StringComparison.Ordinal)) == entries,
        "concurrent appends have exactly one line per entry");
    Check(second.ForgetMemory(ResidentMemoryScope.User, "unique-entry-033"), "forget reports a matching line");
    Check(!first.ReadMemory(ResidentMemoryScope.User).Contains("unique-entry-033", StringComparison.Ordinal),
        "forget is visible across instances");
    Check(!first.ForgetMemory(ResidentMemoryScope.User, "unique-entry-033"), "forget reports no match on repeat");
    Check(first.ReadMemory(ResidentMemoryScope.User).Contains("unique-entry-034", StringComparison.Ordinal),
        "forget retains unrelated entries");

    first.WriteMemory(ResidentMemoryScope.Project, "written value\n");
    Check(new ResidentCore(root).ReadMemory(ResidentMemoryScope.Project) == "written value\n", "written memory survives reconstruction");
    Check(!Directory.EnumerateFiles(first.MemoryRoot, "*.tmp-*").Any(), "successful atomic writes leave no temporary files");

    for (var i = 0; i < 12; i++) first.Observe("test", "sample", "", $"observation-{i}");
    var last = second.ReadObservations(3);
    Check(last.Select(x => x.Summary).SequenceEqual(["observation-9", "observation-10", "observation-11"]),
        "observation tail is limited and chronological");
    Check(first.ReadObservations(0).Count == 0, "zero observation count returns none");
    File.AppendAllText(first.ObservationPath, "not-json" + Environment.NewLine);
    var mixed = second.ReadObservations(2);
    Check(mixed.Count == 1 && mixed[0].Summary == "observation-11", "malformed tail lines are skipped without changing line limit");
    Check(JsonDocument.Parse(File.ReadAllText(Path.Combine(first.Root, "identity.json"))).RootElement.ValueKind == JsonValueKind.Object,
        "identity remains valid JSON");

    Console.WriteLine($"{checks} checks passed");
}
finally
{
    // This is the unique directory created by this test, not a user data root.
    if (Directory.Exists(root) && Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        Directory.Delete(root, recursive: true);
}
