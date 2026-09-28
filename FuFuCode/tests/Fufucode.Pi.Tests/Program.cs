using Fufucode.Pi;

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
var fake = Path.Combine(root, "tests/Fufucode.FakePi/bin/Debug/net10.0/Fufucode.FakePi.dll");
var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet/dotnet.exe");
PiRpcOptions fakeOptions(int maxBytes = 8 * 1024 * 1024) => new(dotnet, [fake], root, MaxRecordBytes: maxBytes);
void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine($"PASS {name}"); }

await using (var client = await PiRpcClient.StartAsync(fakeOptions()))
{
    var first = client.RequestAsync("reverse");
    var second = client.RequestAsync("reverse");
    var results = await Task.WhenAll(first, second);
    Check(results[0].Data!.Value.GetProperty("order").GetInt32() == 1 && results[1].Data!.Value.GetProperty("order").GetInt32() == 2, "out of order IDs");
    Check(results[1].Data!.Value.GetProperty("text").GetString() == "中\u2028文\u2029字", "split UTF-8 and Unicode separators");
    await client.RequestAsync("emit");
    var ev = await client.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Check(ev.Type == "mystery" && ev.Record.GetProperty("text").GetString() == "中\u2028文\u2029字" && ev.Generation == client.Generation, "event routing and generation");
    await client.RequestAsync("stderr");
    Check(client.StderrTail.Length > 0 && client.StderrTail.Length <= 65536, "stderr drained with bounded diagnostics");
    try { await client.RequestAsync("hang", timeout: TimeSpan.FromMilliseconds(250)); throw new Exception("timeout missed"); }
    catch (PiRpcException error) { Check(error.Message.Contains("timed out"), "deadline ends request"); }
    Check((await client.RequestAsync("get_state")).Success, "connection survives request deadline");
}

await using (var client = await PiRpcClient.StartAsync(fakeOptions()))
{
    try { await client.RequestAsync("die"); throw new Exception("process exit missed"); }
    catch (PiRpcException error) { Check(error.InnerException is not null, "process exit ends pending request"); }
}

await using (var client = await PiRpcClient.StartAsync(fakeOptions()))
{
    try { await client.RequestAsync("malformed"); throw new Exception("malformed JSON missed"); }
    catch (PiRpcException error) { Check(error.InnerException is not null, "malformed JSON is fatal"); }
}

foreach (var command in new[] { "missing_fields", "wrong_command" })
{
    await using var client = await PiRpcClient.StartAsync(fakeOptions());
    try { await client.RequestAsync(command, timeout: TimeSpan.FromSeconds(2)); throw new Exception($"{command} missed"); }
    catch (PiRpcException error) { Check(error.InnerException is not TimeoutException, $"{command} ends pending request"); }
}

await using (var client = await PiRpcClient.StartAsync(fakeOptions(1024)))
{
    try { await client.RequestAsync("large"); throw new Exception("record limit missed"); }
    catch (PiRpcException error) { Check(error.InnerException is not null, "record size limit is explicit"); }
}

var node = Path.Combine(root, "runtime/node/node.exe");
var cli = Path.Combine(root, "runtime/pi/node_modules/@earendil-works/pi-coding-agent/dist/bundle/cli.js");
var work = Path.Combine(root, "tmp", "real-pi-smoke");
Directory.CreateDirectory(work);
await using (var client = await PiRpcClient.StartAsync(new PiRpcOptions(node, [cli, "--mode", "rpc", "--no-session"], work)))
{
    var models = await client.RequestAsync("get_available_models");
    Check(models.Success && models.Command == "get_available_models" && models.Data?.TryGetProperty("models", out _) == true, "real Pi models query");
    var state = await client.RequestAsync("get_state");
    Check(state.Success && state.Data?.TryGetProperty("isStreaming", out _) == true, "real Pi state query");
}
