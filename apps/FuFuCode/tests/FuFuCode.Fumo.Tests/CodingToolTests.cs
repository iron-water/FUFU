using global::Fumo;
using global::Fumo.Coding;
using global::Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class CodingToolTests
{
    private static PureToolCall Call(string name, object args) => new("coding", name, JsonSerializer.Serialize(args));

    public static async Task RunAsync(Checks checks)
    {
        var scratch = TestTemp.Create("coding");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(scratch, "project")).FullName;
            var outside = Path.Combine(scratch, "other.txt");
            await File.WriteAllTextAsync(outside, "outside-sentinel");
            checks.Throws<ArgumentException>(() => new CodingToolDispatcher("."), "手机工作区不能使用当前目录兜底");
            checks.Throws<ArgumentException>(() => new CodingToolDispatcher(Path.Combine(root, "missing")), "手机工作区必须预先创建");
            var mobile = new CodingToolDispatcher(root);
            var desktop = new ProductionToolDispatcher(root);
            string[] names = ["read_file", "write_file", "edit_file", "list_dir", "glob_files", "grep_search", "run_command"];
            var definitions = CodingToolDispatcher.GetBuiltinToolDefinitions();
            checks.Check(definitions.Count == names.Length && names.ToHashSet().SetEquals(definitions.Select(d => d.Name)),
                "共享工程恰好提供七项编码工具");
            var desktopDefinitions = ProductionToolDispatcher.GetBuiltinToolDefinitions().ToDictionary(d => d.Name);
            foreach (var definition in definitions)
            {
                checks.Equal(desktopDefinitions[definition.Name], definition, $"{definition.Name} 共用说明和 JSON Schema");
                checks.Equal(ProductionToolDispatcher.Describe(definition.Name).Effects, mobile.DescribeTool(definition.Name)!.Effects,
                    $"{definition.Name} 两端效果分类一致");
            }
            checks.Check(mobile.DescribeTool("update_plan") is null && desktop.DescribeTool("update_plan") is not null &&
                         !(await mobile.DispatchAsync(Call("ask_user", new { }))).Success, "桌面专有工具不向手机开放");
            var file = Path.Combine(root, "src", "a.txt");
            checks.Equal(PermissionMode.Default, mobile.Mode, "手机工具默认使用 Default，授权由宿主完成");
            var created = await mobile.DispatchAsync(Call("write_file", new { path = "/workspace/src/a.txt", content = "one\ntwo\n" }));
            checks.Check(created.Success && created.Suspension is null, "虚拟路径直接创建目录和文件，无二次审批挂起");
            checks.Check((await mobile.DispatchAsync(Call("edit_file", new { file_path = "src/a.txt", old_string = "two", new_string = "three" }))).Success,
                "相对路径与虚拟路径指向同一文件");
            checks.Equal("one\nthree\n", await File.ReadAllTextAsync(file), "共享编辑保留原有换行");
            foreach (var call in new[]
            {
                Call("read_file", new { path = "src/a.txt:2" }),
                Call("read_file", new { files = new[] { "src/a.txt:1", "src/a.txt:2" } }),
                Call("list_dir", new { paths = new[] { ".", "src" } }),
                Call("glob_files", new { pattern = "**/*.txt" }),
                Call("grep_search", new { pattern = "three", path = "src" }),
            })
            {
                var result = await mobile.DispatchAsync(call);
                checks.Check(result.Success && !result.Content.Contains(root, StringComparison.OrdinalIgnoreCase), $"{call.Name} 结果仅含工作区坐标");
                checks.Equal((await desktop.DispatchAsync(call)).Content, result.Content, $"{call.Name} 两端格式一致");
            }
            var selection = await mobile.DispatchAsync(Call("read_file", new { filePath = "/workspace/src/a.txt:2" }));
            checks.Check(selection.Success && selection.Content.Contains("three") && !selection.Content.Contains("one"), "虚拟路径支持行选区");
            foreach (var path in new[] { "../other.txt", "/workspace/../other.txt", "/workspace-other/other.txt", "/workspace//etc/passwd",
                         "/etc/passwd", outside, @"C:\Windows\win.ini", @"..\other.txt", "file:///etc/passwd", "~/other.txt", "src/a.txt:stream" })
            {
                var result = await mobile.DispatchAsync(Call("read_file", new { path }));
                checks.Check(!result.Success && !result.Content.Contains("outside-sentinel"), $"拒绝越界或宿主路径 {path}");
            }
            var invalidBatch = Call("write_file", new { files = new[] { new { path = "src/a.txt", content = "bad" }, new { path = "../other.txt", content = "bad" } } });
            checks.Check(!(await mobile.DispatchAsync(invalidBatch)).Success && await File.ReadAllTextAsync(file) == "one\nthree\n",
                "批量写入有越界项时整批拒绝");
            checks.Check(!(await mobile.DispatchAsync(Call("edit_file", new { path = "../other.txt", old_string = "outside", new_string = "bad" }))).Success &&
                         !(await mobile.DispatchAsync(Call("list_dir", new { paths = new[] { ".." } }))).Success &&
                         !(await mobile.DispatchAsync(Call("glob_files", new { path = ".." }))).Success &&
                         !(await mobile.DispatchAsync(Call("grep_search", new { pattern = "outside", path = ".." }))).Success,
                "编辑、批量列目录、通配和检索均检查起点");
            var mixed = await mobile.DispatchAsync(Call("read_file", new { files = new[] { "src/a.txt", "../other.txt" } }));
            checks.Check(mixed.Content.Contains("three") && !mixed.Content.Contains("outside-sentinel"), "批量读取逐项约束");
            checks.Equal("outside-sentinel", (await desktop.DispatchAsync(Call("read_file", new { path = outside }))).Content,
                "普通桌面保留显式外部路径读取能力");
            Directory.CreateDirectory(Path.Combine(scratch, ".git"));
            await File.WriteAllTextAsync(Path.Combine(scratch, ".gitignore"), "*.txt\n");
            var local = await mobile.DispatchAsync(Call("glob_files", new { pattern = "**/*.txt" }));
            checks.Check(local.Success && local.Content.Contains("src/a.txt"), "手机检索不加载工作区上层仓库规则");
            await CheckRegularFilesAsync(checks, root, file);
            await CheckLinksAsync(checks, root, outside, mobile);
            checks.Equal("outside-sentinel", await File.ReadAllTextAsync(outside), "越界目标内容未变化");
            await CheckCommandsAsync(checks, root, mobile);
        }
        finally { TestTemp.Delete(scratch); }
    }

    private static async Task CheckRegularFilesAsync(Checks checks, string root, string file)
    {
        var guarded = new CodingToolDispatcher(root) { AllowRegularFile = path => path != file };
        checks.Check(!(await guarded.DispatchAsync(Call("read_file", new { path = "/workspace/src/a.txt" }))).Success,
            "宿主拒绝普通文件后无法直读");
        checks.Check(!(await guarded.DispatchAsync(Call("write_file", new { path = "src/a.txt", content = "refused" }))).Success &&
                     !(await guarded.DispatchAsync(Call("edit_file", new { path = "src/a.txt", old_string = "three", new_string = "bad" }))).Success &&
                     await File.ReadAllTextAsync(file) == "one\nthree\n", "拒绝写入与编辑，原文件未变化");
        var omitted = await guarded.DispatchAsync(Call("grep_search", new { pattern = "three", include_ignored = true }));
        var hidden = await guarded.DispatchAsync(Call("glob_files", new { pattern = "**/*.txt", include_ignored = true }));
        checks.Check(omitted.Success && !omitted.Content.Contains("three") && hidden.Success && !hidden.Content.Contains("a.txt"),
            "include_ignored 不会覆盖宿主对搜索候选的拒绝");

        // Exercise both the starting directory and traversal-time ignore loader, including a warm cache.
        foreach (var directory in new[] { root, Path.Combine(root, "src") })
        {
            var ignore = Path.Combine(directory, ".gitignore");
            await File.WriteAllTextAsync(ignore, "*.txt\n");
            try
            {
                var allowRules = true;
                var policy = new CodingToolDispatcher(root) { AllowRegularFile = path => path != ignore || allowRules };
                var globCall = Call("glob_files", new { pattern = "**/*.txt" });
                var grepCall = Call("grep_search", new { pattern = "three" });
                var filtered = await policy.DispatchAsync(globCall);
                checks.Check(filtered.Success && !filtered.Content.Contains("src/a.txt"), $"允许时读取规则 {ignore}");
                allowRules = false;
                var glob = await policy.DispatchAsync(globCall);
                var grep = await policy.DispatchAsync(grepCall);
                checks.Check(glob.Success && glob.Content.Contains("src/a.txt") && grep.Success && grep.Content.Contains("three"),
                    $"拒绝后 glob 和 grep 均不再使用缓存规则 {ignore}");
            }
            finally { File.Delete(ignore); }
        }
    }

    private static async Task CheckLinksAsync(Checks checks, string root, string outside, CodingToolDispatcher mobile)
    {
        var link = Path.Combine(root, "linked");
        var other = Path.GetDirectoryName(outside)!;
        try
        {
            Directory.CreateSymbolicLink(link, other);
            File.CreateSymbolicLink(Path.Combine(root, "leaf.txt"), outside);
            File.CreateSymbolicLink(Path.Combine(root, "dangling"), outside + ".new");
            File.CreateSymbolicLink(Path.Combine(root, ".gitignore"), Path.Combine(other, ".gitignore"));
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is UnauthorizedAccessException or IOException)
        {
            Console.WriteLine($"SKIP coding symlinks: {error.Message}");
            return;
        }
        checks.Throws<ArgumentException>(() => new CodingToolDispatcher(link), "拒绝将链接设为工作区根");
        foreach (var path in new[] { "linked/other.txt", "/workspace/leaf.txt", "dangling" })
        {
            checks.Check(!(await mobile.DispatchAsync(Call("read_file", new { path }))).Success &&
                         !(await mobile.DispatchAsync(Call("write_file", new { path, content = "blocked", append = true }))).Success,
                $"拒绝经链接读取和追加 {path}");
        }
        checks.Check(!File.Exists(outside + ".new"), "悬空链接未在工作区外新建文件");
        var glob = await mobile.DispatchAsync(Call("glob_files", new { pattern = "**/*.txt" }));
        var grep = await mobile.DispatchAsync(Call("grep_search", new { pattern = "outside-sentinel", include_ignored = true }));
        checks.Check(glob.Success && grep.Success && glob.Content.Contains("src/a.txt") && !glob.Content.Contains("leaf.txt") &&
                     !glob.Content.Contains("other.txt") && !grep.Content.Contains("outside-sentinel"), "检索跳过链接文件、链接目录和链接规则");
        var ran = false;
        var commands = new CodingToolDispatcher(root, (request, _) => { ran = true; return Task.FromResult(new PureToolResult(request.Id, true, "")); });
        checks.Check(!(await commands.DispatchAsync(Call("run_command", new { command = "test", cwd = "linked" }))).Success && !ran,
            "链接 cwd 在执行前被拒绝");
    }

    private static async Task CheckCommandsAsync(Checks checks, string root, CodingToolDispatcher unbound)
    {
        var call = Call("run_command", new { command = "sandbox-only", cwd = "src", shell = "sh", timeout_seconds = 12 });
        var unavailable = await unbound.DispatchAsync(call);
        checks.Check(!unavailable.Success && unavailable.ExitCode is null && unavailable.Content.Contains("未绑定"),
            "没有沙箱时明确报告未绑定，未启动宿主命令");
        var calls = new List<CodingCommand>();
        var tools = new CodingToolDispatcher(root, (request, _) =>
        {
            calls.Add(request);
            return Task.FromResult(new PureToolResult(request.Id, true, "sandbox") { ExitCode = 7 });
        });
        foreach (var invalid in new[]
        {
            Call("run_command", new { command = "test", cwd = ".." }),
            Call("run_command", new { command = "test", cwd = root }),
            Call("run_command", new { command = "test", cwd = "/workspace/missing" }),
            Call("run_command", new { command = "test", cwd = "/workspace/src/a.txt" }),
            Call("run_command", new { command = "test", timeout_seconds = 0 }),
            Call("run_command", new { command = "test", escalate = true }),
        }) checks.Check(!(await tools.DispatchAsync(invalid)).Success, "无效目录、超时与提权请求拒绝执行");
        tools.Mode = PermissionMode.Plan;
        checks.Check(!(await tools.DispatchAsync(call)).Success &&
                     !(await tools.DispatchAsync(Call("write_file", new { path = "blocked", content = "x" }))).Success &&
                     (await tools.DispatchAsync(Call("read_file", new { path = "src/a.txt" }))).Success && calls.Count == 0,
            "Plan 只允许只读工具，越界和提权均未触发沙箱");
        tools.Mode = PermissionMode.Default;
        var output = await tools.DispatchAsync(call);
        checks.Check(output.Success && output.Suspension is null && output.ExitCode == 7 && output.Content == "sandbox" && output.Id == call.Id,
            "Default 直接传递沙箱结果和进程退出码，无二次审批挂起");
        checks.Equal(new CodingCommand("coding", "sandbox-only", "/workspace/src", 12, "sh"), calls.Single(), "回调只接收已验证的虚拟路径");
        await tools.DispatchAsync(Call("run_command", new { command = "default" }));
        checks.Equal(new CodingCommand("coding", "default", "/workspace", 300, null), calls.Last(), "命令默认根与超时");
        using var cancellation = new CancellationTokenSource();
        var cancellable = new CodingToolDispatcher(root, async (request, token) =>
        {
            cancellation.Cancel();
            checks.Check(token.IsCancellationRequested, "沙箱回调收到调用方取消信号");
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            return new PureToolResult(request.Id, true, "unexpected");
        });
        await checks.ThrowsAsync<OperationCanceledException>(() => cancellable.DispatchAsync(call, cancellation.Token), "取消传递到沙箱并向上传播");
        await checks.ThrowsAsync<OperationCanceledException>(() => tools.DispatchAsync(call, cancellation.Token), "预取消不启动命令");
        checks.Equal(2, calls.Count, "命令未重试或回退");
    }
}
