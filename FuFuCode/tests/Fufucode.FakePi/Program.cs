using System.Text;
using System.Text.Json;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var reader = new StreamReader(input, new UTF8Encoding(false));
var reverse = new List<(string Id, string Command)>();

async Task Write(string value, bool split = false)
{
    var bytes = Encoding.UTF8.GetBytes(value + "\r\n");
    if (split)
    {
        foreach (var b in bytes)
        {
            await output.WriteAsync(new[] { b });
            await output.FlushAsync();
        }
    }
    else { await output.WriteAsync(bytes); await output.FlushAsync(); }
}

while (await reader.ReadLineAsync() is { } line)
{
    using var request = JsonDocument.Parse(line);
    var root = request.RootElement;
    var id = root.GetProperty("id").GetString()!;
    var type = root.GetProperty("type").GetString()!;
    if (type == "die") return;
    if (type == "hang") continue;
    if (type == "malformed") { await Write("not-json"); continue; }
    if (type == "missing_fields") { await Write(JsonSerializer.Serialize(new { type = "response", id, command = type })); continue; }
    if (type == "wrong_command") { await Write(JsonSerializer.Serialize(new { type = "response", id, command = "other", success = true })); continue; }
    if (type == "large") { await Write(JsonSerializer.Serialize(new { type = "mystery", text = new string('a', 10000) })); continue; }
    if (type == "reverse")
    {
        reverse.Add((id, type));
        if (reverse.Count == 2)
        {
            await Write(JsonSerializer.Serialize(new { type = "response", id = reverse[1].Id, command = type, success = true, data = new { order = 2, text = "中\u2028文\u2029字" } }), true);
            await Write(JsonSerializer.Serialize(new { type = "response", id = reverse[0].Id, command = type, success = true, data = new { order = 1 } }));
            reverse.Clear();
        }
        continue;
    }
    if (type == "stderr") await Console.Error.WriteAsync(new string('x', 200000));
    if (type == "emit") await Write(JsonSerializer.Serialize(new { type = "mystery", text = "中\u2028文\u2029字" }), true);
    await Write(JsonSerializer.Serialize(new { type = "response", id, command = type, success = true, data = new { ok = true } }));
}
