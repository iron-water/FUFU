using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Fumo;

namespace FuFuCode.Host.Tests;

/// <summary>
/// 真实测试仓 + git checkout 对照，逐字节验证 starry 托管视图的可见结果。
/// 所有仓、对照 worktree、临时配置都在调用方传入的 fixture 根内，禁止向上发现外层 .git。
/// </summary>
internal static class StarryCheckoutTests
{
    private const string FixtureUser = "Starry Checkout Fixture";
    private const string FixtureEmail = "starry-checkout@example.invalid";
    private static readonly string NullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static string _fixtureRoot = "";
    private static string _caseName = "";
    private static int _skipped;

    internal static async Task RunAsync(string root, WorkspaceService ws)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(ws);
        _fixtureRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(WinPath(_fixtureRoot));
        var suite = Directory.CreateDirectory(WinPath(Path.Combine(_fixtureRoot, "starry-checkout-" + Guid.NewGuid().ToString("N")))).FullName;
        Console.WriteLine($"StarryCheckoutTests: volume={ws.Pool.Support.FileSystem ?? "unknown"} supported={ws.Pool.Support.Supported} pool={ws.Pool.Root}");
        try
        {
            await RunCaseAsync(suite, ws, "ordinary", OrdinaryAsync);
            await RunCaseAsync(suite, ws, "autocrlf-cache-key", AutoCrlfAsync);
            await RunCaseAsync(suite, ws, "info-attributes-cache-key", InfoAttributesAsync);
            await RunCaseAsync(suite, ws, "core-attributes-file-cache-key", CoreAttributesFileAsync);
            await RunCaseAsync(suite, ws, "info-exclude-add-all", InfoExcludeAsync);
            await RunCaseAsync(suite, ws, "lfs", LfsAsync);
            await RunCaseAsync(suite, ws, "shallow", ShallowAsync);
            await RunCaseAsync(suite, ws, "partial-missing-blob", PartialAsync);
            await RunCaseAsync(suite, ws, "sparse-checkout", SparseAsync);
            await RunCaseAsync(suite, ws, "sha256", Sha256Async);
            await RunCaseAsync(suite, ws, "long-paths", LongPathsAsync);
            await RunCaseAsync(suite, ws, "submodule", SubmoduleAsync);
            await RunCaseAsync(suite, ws, "private-identity-cache-key", PrivateIdentityAsync);
        }
        finally
        {
            _fixtureRoot = "";
            _caseName = "";
            TryDelete(suite);
        }
        Console.WriteLine($"StarryCheckoutTests summary: executed cases passed; skipped={_skipped}");
    }

    private static async Task RunCaseAsync(string suiteRoot, WorkspaceService ws, string name, Func<string, WorkspaceService, Task> body)
    {
        var caseRoot = Directory.CreateDirectory(WinPath(Path.Combine(suiteRoot, name))).FullName;
        _caseName = name;
        try
        {
            await body(caseRoot, ws);
            Console.WriteLine($"PASS starry-checkout/{name}: case complete");
        }
        catch (SkipCaseException skip)
        {
            _skipped++;
            Console.WriteLine($"SKIP starry-checkout/{name}: {skip.Message}");
        }
        finally
        {
            _caseName = "";
            TryDelete(caseRoot);
        }
    }

    private static async Task OrdinaryAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "ordinary git init");
        WriteText(repo, "README.txt", "ordinary\nsecond line\n");
        WriteBytes(repo, "data/random.bin", Enumerable.Range(0, 512).Select(i => (byte)((i * 37 + 11) % 256)).ToArray());
        WriteText(repo, "nested/sub/unicode.txt", "中文内容\r\nline\n");
        await CommitAllAsync(repo, "ordinary base");
        await using var pair = await OpenPairAsync(caseRoot, ws, repo, "ordinary");
        Check(pair.View.Record.Provider == "starry", "managed view uses built-in starry provider");
        await CompareVisibleAsync(pair, "ordinary");
    }

    private static async Task AutoCrlfAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "autocrlf git init");
        await GitConfigAsync(repo, "core.autocrlf", "true");
        await GitConfigAsync(repo, "core.eol", "native");
        WriteText(repo, "lf.txt", "one\ntwo\n");
        await CommitAllAsync(repo, "autocrlf base");

        var crlf = Encoding.UTF8.GetBytes("one\r\ntwo\r\n");
        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "autocrlf-true"))
        {
            await CompareVisibleAsync(pair, "autocrlf=true");
            Check(ReadBytes(pair.ViewRoot, "lf.txt").AsSpan().SequenceEqual(crlf), "autocrlf=true view checks out CRLF bytes");
            Check(ReadBytes(pair.Worktree, "lf.txt").AsSpan().SequenceEqual(crlf), "autocrlf=true git checkout baseline is CRLF");
        }

        // 同一 commit 只改 core.autocrlf：必须命中不同的缓存键/配置，不能复用上一份基线。
        await GitConfigAsync(repo, "core.autocrlf", "false");
        await GitConfigAsync(repo, "core.eol", "lf");
        var lf = Encoding.UTF8.GetBytes("one\ntwo\n");
        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "autocrlf-false"))
        {
            await CompareVisibleAsync(pair, "autocrlf=false after true");
            Check(ReadBytes(pair.ViewRoot, "lf.txt").AsSpan().SequenceEqual(lf), "autocrlf=false view checks out LF bytes");
            Check(ReadBytes(pair.Worktree, "lf.txt").AsSpan().SequenceEqual(lf), "autocrlf=false git checkout baseline is LF");
        }
    }

    private static async Task InfoAttributesAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "info/attributes git init");
        WriteText(repo, "sample.dat", "one\ntwo\n");
        WriteText(repo, "plain.txt", "plain\n");
        await CommitAllAsync(repo, "info/attributes base");
        var attributes = Path.Combine(repo, ".git", "info", "attributes");
        Directory.CreateDirectory(WinPath(Path.GetDirectoryName(attributes)!));
        File.WriteAllText(WinPath(attributes), "*.dat text eol=crlf\n");

        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "info-attributes-crlf"))
        {
            await CompareVisibleAsync(pair, "info/attributes eol=crlf");
            Check(ReadBytes(pair.ViewRoot, "sample.dat").AsSpan().SequenceEqual("one\r\ntwo\r\n"u8), "info/attributes eol=crlf applies in view");
            Check(ReadBytes(pair.Worktree, "sample.dat").AsSpan().SequenceEqual("one\r\ntwo\r\n"u8), "info/attributes eol=crlf baseline worktree");
        }

        // 同一 commit 只改私有 info/attributes：基线缓存键或每视图配置必须反映新规则。
        File.WriteAllText(WinPath(attributes), "*.dat -text\n");
        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "info-attributes-raw"))
        {
            await CompareVisibleAsync(pair, "info/attributes -text after eol=crlf");
            Check(ReadBytes(pair.ViewRoot, "sample.dat").AsSpan().SequenceEqual("one\ntwo\n"u8), "info/attributes -text keeps raw bytes in view");
            Check(ReadBytes(pair.Worktree, "sample.dat").AsSpan().SequenceEqual("one\ntwo\n"u8), "info/attributes -text baseline worktree");
        }
    }

    private static async Task CoreAttributesFileAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "core.attributesFile git init");
        WriteText(repo, "sample.dat", "one\ntwo\n");
        WriteText(repo, "plain.txt", "plain\n");
        await CommitAllAsync(repo, "core.attributesFile base");
        var attributesFile = Path.Combine(caseRoot, "attributes", "repo.attributes");
        Directory.CreateDirectory(WinPath(Path.GetDirectoryName(attributesFile)!));
        File.WriteAllText(WinPath(attributesFile), "*.dat text eol=crlf\n");
        await GitConfigAsync(repo, "core.attributesFile", attributesFile.Replace('\\', '/'));

        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "core-attributes-file-crlf"))
        {
            await CompareVisibleAsync(pair, "core.attributesFile eol=crlf");
            Check(ReadBytes(pair.ViewRoot, "sample.dat").AsSpan().SequenceEqual("one\r\ntwo\r\n"u8), "core.attributesFile eol=crlf applies in view");
            Check(ReadBytes(pair.Worktree, "sample.dat").AsSpan().SequenceEqual("one\r\ntwo\r\n"u8), "core.attributesFile eol=crlf baseline worktree");
        }

        // 同一 commit、同一路径只改 core.attributesFile 内容：缓存必须按内容失效。
        File.WriteAllText(WinPath(attributesFile), "*.dat -text\n");
        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "core-attributes-file-raw"))
        {
            await CompareVisibleAsync(pair, "core.attributesFile content change");
            Check(ReadBytes(pair.ViewRoot, "sample.dat").AsSpan().SequenceEqual("one\ntwo\n"u8), "core.attributesFile content change invalidates cached view");
            Check(ReadBytes(pair.Worktree, "sample.dat").AsSpan().SequenceEqual("one\ntwo\n"u8), "core.attributesFile content change baseline worktree");
        }
    }

    private static async Task InfoExcludeAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "info/exclude git init");
        var exclude = Path.Combine(repo, ".git", "info", "exclude");
        Directory.CreateDirectory(WinPath(Path.GetDirectoryName(exclude)!));
        File.WriteAllText(WinPath(exclude), "private-ignored.tmp\n");
        WriteText(repo, "tracked.txt", "tracked\n");
        await CommitAllAsync(repo, "info/exclude base");

        await using var pair = await OpenPairAsync(caseRoot, ws, repo, "info-exclude");
        await CompareVisibleAsync(pair, "info/exclude visible tree");
        WriteText(pair.ViewRoot, "private-ignored.tmp", "ignored view\n");
        WriteText(pair.Worktree, "private-ignored.tmp", "ignored view\n");
        var viewAdd = await RunGit(pair.ViewRoot, ["add", "-A"]);
        var worktreeAdd = await RunGit(pair.Worktree, ["add", "-A"]);
        Check(viewAdd.Code == 0 && worktreeAdd.Code == 0, "git add -A succeeds in view and worktree baseline");
        var viewStaged = (await GitText(pair.ViewRoot, "diff", "--cached", "--name-only")).Text;
        var worktreeStaged = (await GitText(pair.Worktree, "diff", "--cached", "--name-only")).Text;
        Check(string.Equals(viewStaged, worktreeStaged, StringComparison.Ordinal) &&
              !viewStaged.Contains("private-ignored.tmp", StringComparison.Ordinal),
            "git add -A ignores info/exclude pattern exactly like git checkout");
        var viewIgnore = await RunGit(pair.ViewRoot, ["check-ignore", "--", "private-ignored.tmp"]);
        var worktreeIgnore = await RunGit(pair.Worktree, ["check-ignore", "--", "private-ignored.tmp"]);
        Check(viewIgnore.Code == 0 && worktreeIgnore.Code == 0 &&
              string.Equals(viewIgnore.Text, worktreeIgnore.Text, StringComparison.Ordinal),
            "git check-ignore sees copied info/exclude in view");
        var viewCached = await RunGit(pair.ViewRoot, ["ls-files", "--cached", "--", "private-ignored.tmp"]);
        Check(viewCached.Code == 0 && string.IsNullOrEmpty(viewCached.Text), "info/exclude keeps ignored file out of the index");
    }

    private static async Task LfsAsync(string caseRoot, WorkspaceService ws)
    {
        var version = await RunGit(caseRoot, ["lfs", "version"]);
        if (version.Code != 0)
            throw new SkipCaseException("git-lfs is not installed/available: " + version.ErrorText);
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "lfs git init");
        RequireOk(await RunGit(repo, ["lfs", "install", "--local", "--skip-repo"]), "git lfs install --local --skip-repo");
        RequireOk(await RunGit(repo, ["lfs", "track", "*.bin"]), "git lfs track *.bin");
        var payload = new byte[4096];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 73 + 19) % 251);
        WriteBytes(repo, "payload.bin", payload);
        WriteText(repo, "readme.txt", "lfs fixture\n");
        await CommitAllAsync(repo, "lfs base");
        var pointer = await GitOk(repo, "show", ":payload.bin");
        var pointerText = Encoding.UTF8.GetString(pointer.Out);
        var oldOid = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        Check(pointerText.StartsWith("version https://git-lfs.github.com/spec/v1", StringComparison.Ordinal) &&
              pointerText.Contains("oid sha256:" + oldOid, StringComparison.Ordinal) &&
              pointerText.Contains("size " + payload.Length, StringComparison.Ordinal),
            "git-lfs clean filter produced a pointer blob for the fixture payload");
        var lfsFiles = await GitOk(repo, "lfs", "ls-files");
        Check(lfsFiles.Text.Contains("payload.bin", StringComparison.Ordinal), "git lfs ls-files lists the fixture payload");

        await using var pair = await OpenPairAsync(caseRoot, ws, repo, "lfs");
        var worktreeBytes = ReadBytes(pair.Worktree, "payload.bin");
        Check(worktreeBytes.AsSpan().SequenceEqual(payload), "git checkout baseline smudges the git-lfs payload byte-for-byte");
        await CompareVisibleAsync(pair, "lfs");
        Check(ReadBytes(pair.ViewRoot, "payload.bin").AsSpan().SequenceEqual(payload), "managed LFS view materializes the original payload bytes");

        // 修改 LFS 文件并在视图内 git add：必须由 clean filter 生成新 pointer，补丁显示 pointer 行。
        var updatedPayload = new byte[3072];
        for (var i = 0; i < updatedPayload.Length; i++) updatedPayload[i] = (byte)((i * 41 + 97) % 253);
        var newOid = Convert.ToHexString(SHA256.HashData(updatedPayload)).ToLowerInvariant();
        WriteBytes(pair.ViewRoot, "payload.bin", updatedPayload);
        WriteBytes(pair.Worktree, "payload.bin", updatedPayload);
        RequireOk(await RunGit(pair.ViewRoot, ["add", "--", "payload.bin"]), "git add modified LFS payload in view");
        RequireOk(await RunGit(pair.Worktree, ["add", "--", "payload.bin"]), "git add modified LFS payload in worktree baseline");
        var viewPointer = await GitOk(pair.ViewRoot, "show", ":payload.bin");
        var worktreePointer = await GitOk(pair.Worktree, "show", ":payload.bin");
        var viewPointerText = Encoding.UTF8.GetString(viewPointer.Out);
        Check(viewPointer.Out.AsSpan().SequenceEqual(worktreePointer.Out),
            "view stages the modified LFS payload as the same pointer blob as git checkout");
        Check(viewPointerText.StartsWith("version https://git-lfs.github.com/spec/v1", StringComparison.Ordinal) &&
              viewPointerText.Contains("oid sha256:" + newOid, StringComparison.Ordinal) &&
              viewPointerText.Contains("size " + updatedPayload.Length, StringComparison.Ordinal),
            "view git add produces an LFS pointer with the modified oid and size");
        var viewPatch = await GitText(pair.ViewRoot, "diff", "--cached", "--", "payload.bin");
        var worktreePatch = await GitText(pair.Worktree, "diff", "--cached", "--", "payload.bin");
        Check(string.Equals(viewPatch.Text, worktreePatch.Text, StringComparison.Ordinal),
            "view pointer patch matches git checkout for modified LFS payload");
        Check(viewPatch.Text.Contains("-oid sha256:" + oldOid, StringComparison.Ordinal) &&
              viewPatch.Text.Contains("+oid sha256:" + newOid, StringComparison.Ordinal) &&
              viewPatch.Text.Contains("-size " + payload.Length, StringComparison.Ordinal) &&
              viewPatch.Text.Contains("+size " + updatedPayload.Length, StringComparison.Ordinal),
            "modified LFS payload produces a pointer patch with old/new oid and size");
    }

    private static async Task ShallowAsync(string caseRoot, WorkspaceService ws)
    {
        var origin = Path.Combine(caseRoot, "origin");
        RequireInit(await InitRepoAsync(origin), "shallow origin git init");
        WriteText(origin, "a.txt", "one\n");
        await CommitAllAsync(origin, "shallow one");
        WriteText(origin, "a.txt", "two\n");
        await CommitAllAsync(origin, "shallow two");
        var repo = Path.Combine(caseRoot, "repo");
        var clone = await RunGit(caseRoot, ["clone", "-q", "--no-local", "--depth", "1", "--branch", "main", FileUrl(origin), repo]);
        if (clone.Code != 0)
            throw new SkipCaseException("shallow file:// clone failed: " + clone.ErrorText);
        await ConfigureRepositoryAsync(repo);
        var isShallow = await RunGit(repo, ["rev-parse", "--is-shallow-repository"]);
        if (isShallow.Code != 0 || isShallow.Text.Trim() != "true")
            throw new SkipCaseException("git clone --depth 1 did not produce a shallow repository");
        Check(File.Exists(WinPath(Path.Combine(repo, ".git", "shallow"))), "shallow fixture contains .git/shallow");

        await using var pair = await OpenPairOrSkipAsync(caseRoot, ws, repo, repo, "shallow");
        await CompareVisibleAsync(pair, "shallow");
        var worktreeShallow = (await GitText(pair.Worktree, "rev-parse", "--is-shallow-repository")).Text.Trim();
        if (worktreeShallow != "true")
            throw new SkipCaseException("git checkout did not preserve the shallow boundary on this Git");
        var viewShallow = (await GitText(pair.ViewRoot, "rev-parse", "--is-shallow-repository")).Text.Trim();
        Check(viewShallow == "true", "managed shallow view preserves the shallow boundary");
        var worktreeCount = await RunGit(pair.Worktree, ["rev-list", "--count", "HEAD"]);
        var viewCount = await RunGit(pair.ViewRoot, ["rev-list", "--count", "HEAD"]);
        Check(worktreeCount.Code == 0 && viewCount.Code == 0 &&
              string.Equals(worktreeCount.Text, viewCount.Text, StringComparison.Ordinal),
            $"shallow history walk matches git checkout (worktree={worktreeCount.Text}, view={viewCount.Text})");
    }

    private static async Task PartialAsync(string caseRoot, WorkspaceService ws)
    {
        var origin = Path.Combine(caseRoot, "origin");
        RequireInit(await InitRepoAsync(origin), "partial origin git init");
        await GitConfigAsync(origin, "uploadpack.allowFilter", "true");
        var payload = Enumerable.Range(0, 2048).Select(i => (byte)((i * 29 + 7) % 251)).ToArray();
        WriteBytes(origin, "big.bin", payload);
        WriteText(origin, "plain.txt", "partial clone\n");
        await CommitAllAsync(origin, "partial base");
        var url = FileUrl(origin);

        async Task<string> ClonePartialAsync(string name)
        {
            var dest = Path.Combine(caseRoot, name);
            var clone = await RunGit(caseRoot, ["clone", "-q", "--no-local", "--no-checkout", "--filter=blob:none", "--branch", "main", url, dest]);
            if (clone.Code != 0)
                throw new SkipCaseException("partial clone with local file:// filter failed: " + clone.ErrorText);
            await ConfigureRepositoryAsync(dest);
            var promisor = await RunGit(dest, ["config", "--local", "--get", "remote.origin.promisor"]);
            if (promisor.Code != 0 || promisor.Text.Trim() != "true")
                throw new SkipCaseException("git clone --filter=blob:none did not enable a promisor remote: " + promisor.ErrorText);
            var oid = (await GitText(origin, "rev-parse", "HEAD:big.bin")).Text.Trim();
            var missing = await RunGit(dest, ["cat-file", "-e", oid], env: new Dictionary<string, string?> { ["GIT_NO_LAZY_FETCH"] = "1" });
            if (missing.Code == 0)
                throw new SkipCaseException("partial clone unexpectedly already contains the filtered blob");
            return dest;
        }

        var managedRepo = await ClonePartialAsync("partial-managed");
        var compareRepo = await ClonePartialAsync("partial-compare");
        await using var pair = await OpenPairOrSkipAsync(caseRoot, ws, managedRepo, compareRepo, "partial");
        await CompareVisibleAsync(pair, "partial clone missing blob");
        var worktreeBytes = ReadBytes(pair.Worktree, "big.bin");
        if (!worktreeBytes.AsSpan().SequenceEqual(payload))
            throw new SkipCaseException("git checkout could not lazily fetch the missing blob on this Git/host");
        Check(ReadBytes(pair.ViewRoot, "big.bin").AsSpan().SequenceEqual(payload), "partial clone view lazily fetches and materializes the missing blob");
    }

    private static async Task SparseAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "sparse git init");
        WriteText(repo, "root.txt", "root\n");
        WriteText(repo, "keep/a.txt", "keep a\n");
        WriteText(repo, "keep/nested/c.txt", "keep c\n");
        WriteText(repo, "drop/b.txt", "drop b\n");
        await CommitAllAsync(repo, "sparse base");
        RequireOk(await RunGit(repo, ["sparse-checkout", "init", "--cone"]), "sparse-checkout init");
        RequireOk(await RunGit(repo, ["sparse-checkout", "set", "keep"]), "sparse-checkout set keep");
        Check(!File.Exists(WinPath(Path.Combine(repo, "drop", "b.txt"))) && File.Exists(WinPath(Path.Combine(repo, "keep", "a.txt"))),
            "sparse source fixture applied");

        await using (var pair = await OpenPairOrSkipAsync(caseRoot, ws, repo, repo, "sparse-keep"))
        {
            if (File.Exists(WinPath(Path.Combine(pair.Worktree, "drop", "b.txt"))))
                throw new SkipCaseException("git checkout did not inherit sparse-checkout patterns in this Git build");
            await CompareVisibleAsync(pair, "sparse keep");
            Check(!File.Exists(WinPath(Path.Combine(pair.ViewRoot, "drop", "b.txt"))) &&
                  File.Exists(WinPath(Path.Combine(pair.ViewRoot, "keep", "a.txt"))),
                "managed view applies sparse-checkout keep subset");
        }

        // 同一 commit 改稀疏规则：缓存键或每视图 sparse 配置不能沿用旧子集。
        RequireOk(await RunGit(repo, ["sparse-checkout", "set", "drop"]), "sparse-checkout set drop");
        await using (var pair = await OpenPairOrSkipAsync(caseRoot, ws, repo, repo, "sparse-drop"))
        {
            if (File.Exists(WinPath(Path.Combine(pair.Worktree, "keep", "a.txt"))))
                throw new SkipCaseException("git checkout did not apply updated sparse-checkout patterns in this Git build");
            await CompareVisibleAsync(pair, "sparse drop");
            Check(!File.Exists(WinPath(Path.Combine(pair.ViewRoot, "keep", "a.txt"))) &&
                  File.Exists(WinPath(Path.Combine(pair.ViewRoot, "drop", "b.txt"))),
                "managed view applies updated sparse-checkout subset");
        }
    }

    private static async Task Sha256Async(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        var init = await InitRepoAsync(repo, sha256: true);
        if (init.Code != 0)
            throw new SkipCaseException("git init --object-format=sha256 is unsupported: " + init.ErrorText);
        WriteText(repo, "sha.txt", "sha256 object format\n");
        WriteBytes(repo, "bin.dat", new byte[] { 0, 1, 2, 3, 254, 255 });
        var commit = await RunGit(repo, ["add", "-A"]);
        if (commit.Code != 0) throw new SkipCaseException("sha256 git add failed: " + commit.ErrorText);
        var commitResult = await RunGit(repo, ["commit", "-q", "-m", "sha256 base"]);
        if (commitResult.Code != 0) throw new SkipCaseException("sha256 git commit failed: " + commitResult.ErrorText);
        var head = (await GitText(repo, "rev-parse", "HEAD")).Text.Trim();
        if (head.Length != 64)
            throw new SkipCaseException("git did not produce a 64-hex sha256 commit: " + head);

        await using var pair = await OpenPairOrSkipAsync(caseRoot, ws, repo, repo, "sha256");
        await CompareVisibleAsync(pair, "sha256");
        var viewHead = (await GitText(pair.ViewRoot, "rev-parse", "HEAD")).Text.Trim();
        Check(string.Equals(viewHead, head, StringComparison.Ordinal), "sha256 view HEAD matches source commit");
        Check(ReadBytes(pair.ViewRoot, "sha.txt").AsSpan().SequenceEqual("sha256 object format\n"u8), "sha256 view materializes file bytes");
    }

    private static async Task LongPathsAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "long-paths git init");
        await GitConfigAsync(repo, "core.longpaths", "true");
        var segments = Enumerable.Range(0, 7)
            .Select(i => $"long-{i}-" + new string((char)('a' + (i % 26)), 36)).ToArray();
        var relative = string.Join("/", segments) + "/payload.txt";
        var full = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));
        Check(full.Length > 300, $"long-path fixture full path length {full.Length} exceeds 300");
        var payload = Encoding.UTF8.GetBytes("long path payload\n");
        try
        {
            WriteBytes(repo, relative, payload);
            await CommitAllAsync(repo, "long path base");
        }
        catch (Exception error)
        {
            throw new SkipCaseException("long-path fixture setup is unavailable on this host/Git: " + error.Message);
        }

        await using var pair = await OpenPairOrSkipAsync(caseRoot, ws, repo, repo, "long-paths");
        await CompareVisibleAsync(pair, "long-paths");
        Check(ReadBytes(pair.ViewRoot, relative).AsSpan().SequenceEqual(payload), "managed view checks out the long-path file byte-for-byte");
    }

    private static async Task SubmoduleAsync(string caseRoot, WorkspaceService ws)
    {
        var sub = Path.Combine(caseRoot, "sub-origin");
        RequireInit(await InitRepoAsync(sub), "submodule origin git init");
        WriteText(sub, "sub.txt", "submodule payload\n");
        await CommitAllAsync(sub, "submodule base");
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "submodule super git init");
        WriteText(repo, "root.txt", "super project\n");
        var add = await RunGit(repo, ["-c", "protocol.file.allow=always", "submodule", "add", "-q", FileUrl(sub), "sub"]);
        if (add.Code != 0)
            throw new SkipCaseException("git submodule add with local file:// failed: " + add.ErrorText);
        await CommitAllAsync(repo, "submodule base");
        Check(File.Exists(WinPath(Path.Combine(repo, ".gitmodules"))), "submodule fixture contains .gitmodules");

        await using var pair = await OpenPairOrSkipAsync(caseRoot, ws, repo, repo, "submodule");
        await CompareVisibleAsync(pair, "submodule");
        Check(File.Exists(WinPath(Path.Combine(pair.ViewRoot, ".gitmodules"))) &&
              File.Exists(WinPath(Path.Combine(pair.Worktree, ".gitmodules"))),
            "submodule .gitmodules visible in both view and worktree baseline");
        Check(Directory.Exists(WinPath(Path.Combine(pair.ViewRoot, "sub"))) ==
              Directory.Exists(WinPath(Path.Combine(pair.Worktree, "sub"))),
            "submodule directory presence matches git checkout");
    }

    private static async Task PrivateIdentityAsync(string caseRoot, WorkspaceService ws)
    {
        var repo = Path.Combine(caseRoot, "repo");
        RequireInit(await InitRepoAsync(repo), "identity git init");
        const string firstName = "Private Checkout One";
        const string firstEmail = "private-one@starry.invalid";
        await GitConfigAsync(repo, "user.name", firstName);
        await GitConfigAsync(repo, "user.email", firstEmail);
        WriteText(repo, "identity.txt", "private identity\n");
        await CommitAllAsync(repo, "private identity");
        Check((await GitText(repo, "log", "-1", "--format=%an")).Text.Trim() == firstName &&
              (await GitText(repo, "log", "-1", "--format=%ae")).Text.Trim() == firstEmail,
            "private repo-local user.name/email used for commit");

        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "identity-one"))
        {
            await CompareVisibleAsync(pair, "private identity one");
            await CheckConfigParityAsync(pair, "user.name", firstName, "view preserves private user.name like git checkout");
            await CheckConfigParityAsync(pair, "user.email", firstEmail, "view preserves private user.email like git checkout");
            Check((await GitText(repo, "config", "--local", "--get", "user.name")).Text.Trim() == firstName,
                "forking does not overwrite source private user.name");
        }

        // 同一 commit 只改私有 user.name/email：缓存复用的视图也必须刷新私有配置。
        const string secondName = "Private Checkout Two";
        const string secondEmail = "private-two@starry.invalid";
        await GitConfigAsync(repo, "user.name", secondName);
        await GitConfigAsync(repo, "user.email", secondEmail);
        await using (var pair = await OpenPairAsync(caseRoot, ws, repo, "identity-two"))
        {
            await CompareVisibleAsync(pair, "private identity two");
            await CheckConfigParityAsync(pair, "user.name", secondName, "cache-reused view refreshes private user.name");
            await CheckConfigParityAsync(pair, "user.email", secondEmail, "cache-reused view refreshes private user.email");
        }
    }

    private static async Task CheckConfigParityAsync(Pair pair, string key, string expected, string context)
    {
        var view = await RunGit(pair.ViewRoot, ["config", "--local", "--get", key]);
        var worktree = await RunGit(pair.Worktree, ["config", "--local", "--get", key]);
        Check(view.Code == 0 && worktree.Code == 0 &&
              string.Equals(view.Text.Trim(), expected, StringComparison.Ordinal) &&
              string.Equals(worktree.Text.Trim(), expected, StringComparison.Ordinal),
            $"{context} (view={view.Text.Trim()}, worktree={worktree.Text.Trim()})");
    }

    private sealed class Pair : IAsyncDisposable
    {
        public required WorkspaceView View { get; init; }
        public required string Worktree { get; init; }
        public string ViewRoot => View.Root;

        public async ValueTask DisposeAsync()
        {
            try { await View.DisposeAsync(); }
            finally { TryDelete(Worktree); }
        }
    }

    private static async Task<Pair> OpenPairAsync(string caseRoot, WorkspaceService ws, string repo, string label, string? compareRepo = null)
    {
        var view = await ws.ForkAsync(new WorkspaceRequest(repo, repo, Host: "chat", Trusted: () => true), "HEAD");
        var worktree = Path.Combine(caseRoot, "wt-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            // Preserve the fixture's private attributes, filters, shallow boundary and sparse rules.
            // The reference checkout must own its own refs and create a fresh index from HEAD.
            var git = Path.Combine(compareRepo ?? repo, ".git");
            var target = Directory.CreateDirectory(Path.Combine(worktree, ".git")).FullName;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            foreach (var entry in Directory.EnumerateFileSystemEntries(git, "*", options))
            {
                var relative = Path.GetRelativePath(git, entry);
                if (relative is "index" or "index.lock") continue;
                var destination = Path.Combine(target, relative);
                if (Directory.Exists(entry)) Directory.CreateDirectory(destination);
                else File.Copy(entry, destination);
            }
            var added = await RunGit(worktree, ["checkout", "--quiet", "--detach", "HEAD"]);
            if (added.Code != 0)
                throw new IOException($"git checkout failed for {label}: {added.ErrorText}");
            return new Pair { View = view, Worktree = worktree };
        }
        catch
        {
            try { await view.DisposeAsync(); } catch { }
            TryDelete(worktree);
            throw;
        }
    }

    private static async Task<Pair> OpenPairOrSkipAsync(string caseRoot, WorkspaceService ws, string repo, string compareRepo, string label)
    {
        try
        {
            return await OpenPairAsync(caseRoot, ws, repo, label, compareRepo);
        }
        catch (IOException error) when (error.Message.Contains("git checkout failed", StringComparison.Ordinal))
        {
            throw new SkipCaseException($"git checkout comparison baseline unavailable: {error.Message}");
        }
    }

    private static async Task CompareVisibleAsync(Pair pair, string label)
    {
        var view = CaptureVisible(pair.ViewRoot);
        var worktree = CaptureVisible(pair.Worktree);
        if (!SnapshotsEqual(view, worktree, out var mismatch))
            throw new Exception($"FAIL starry-checkout/{_caseName}: visible tree mismatch ({label}): {mismatch}");
        Check(true, $"visible tree matches git checkout ({label}; {view.Count} entries)");
    }

    private sealed record VisibleEntry(string RelativePath, bool IsDirectory, byte[]? Bytes, string? LinkTarget);

    private static List<VisibleEntry> CaptureVisible(string root)
    {
        var entries = new List<VisibleEntry>();
        WalkVisible(WinPath(root), "", entries);
        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
        return entries;
    }

    private static void WalkVisible(string physicalDirectory, string relativeDirectory, List<VisibleEntry> entries)
    {
        foreach (var item in Directory.EnumerateFileSystemEntries(physicalDirectory).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(item);
            if (name.Length == 0) name = item[(item.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
            if (name == ".git") continue;
            var relative = string.IsNullOrEmpty(relativeDirectory) ? name : relativeDirectory + "/" + name;
            var physical = WinPath(item);
            var attributes = File.GetAttributes(physical);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    entries.Add(new VisibleEntry(relative, true, null, new DirectoryInfo(physical).LinkTarget ?? ""));
                    continue;
                }
                entries.Add(new VisibleEntry(relative, true, null, null));
                WalkVisible(physical, relative, entries);
            }
            else
            {
                entries.Add(new VisibleEntry(relative, false, File.ReadAllBytes(physical), null));
            }
        }
    }

    private static bool SnapshotsEqual(List<VisibleEntry> left, List<VisibleEntry> right, out string mismatch)
    {
        if (left.Count != right.Count)
        {
            mismatch = $"entry count view={left.Count}, worktree={right.Count}";
            return false;
        }
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.Equals(a.RelativePath, b.RelativePath, StringComparison.Ordinal))
            {
                mismatch = $"path view='{a.RelativePath}', worktree='{b.RelativePath}'";
                return false;
            }
            if (a.IsDirectory != b.IsDirectory)
            {
                mismatch = $"kind differs for '{a.RelativePath}'";
                return false;
            }
            if (a.IsDirectory)
            {
                if (!string.Equals(a.LinkTarget, b.LinkTarget, StringComparison.Ordinal))
                {
                    mismatch = $"link target differs for '{a.RelativePath}'";
                    return false;
                }
                continue;
            }
            var leftBytes = a.Bytes ?? [];
            var rightBytes = b.Bytes ?? [];
            if (leftBytes.Length != rightBytes.Length || !leftBytes.AsSpan().SequenceEqual(rightBytes))
            {
                mismatch = $"bytes differ for '{a.RelativePath}' (view={leftBytes.Length} sha256={Convert.ToHexString(SHA256.HashData(leftBytes))}, " +
                    $"worktree={rightBytes.Length} sha256={Convert.ToHexString(SHA256.HashData(rightBytes))})";
                return false;
            }
        }
        mismatch = "";
        return true;
    }

    private static async Task<GitResult> InitRepoAsync(string repo, bool sha256 = false)
    {
        Directory.CreateDirectory(WinPath(repo));
        var args = new List<string> { "init", "-q", "-b", "main" };
        if (sha256) args.Add("--object-format=sha256");
        args.Add(".");
        var result = await RunGit(repo, args.ToArray());
        if (result.Code == 0) await ConfigureRepositoryAsync(repo);
        return result;
    }

    private static async Task ConfigureRepositoryAsync(string repo)
    {
        await GitConfigAsync(repo, "user.name", FixtureUser);
        await GitConfigAsync(repo, "user.email", FixtureEmail);
        await GitConfigAsync(repo, "core.autocrlf", "false");
        await GitConfigAsync(repo, "core.eol", "lf");
        await GitConfigAsync(repo, "core.longpaths", "true");
        await GitConfigAsync(repo, "core.hooksPath", NullDevice);
        await GitConfigAsync(repo, "commit.gpgsign", "false");
        await GitConfigAsync(repo, "gc.auto", "0");
        await GitConfigAsync(repo, "protocol.file.allow", "always");
    }

    private static async Task GitConfigAsync(string repo, string key, string value)
    {
        RequireOk(await RunGit(repo, ["config", "--local", key, value]), $"git config {key}");
    }

    private static async Task CommitAllAsync(string repo, string message)
    {
        RequireOk(await RunGit(repo, ["add", "-A"]), "git add -A fixture");
        RequireOk(await RunGit(repo, ["commit", "-q", "-m", message]), "git commit fixture");
    }

    private static void RequireInit(GitResult result, string context)
    {
        if (result.Code != 0) throw new Exception($"FAIL starry-checkout/{_caseName}: {context}: {result.ErrorText}");
    }

    private static void RequireOk(GitResult result, string context)
    {
        if (result.Code != 0) throw new Exception($"FAIL starry-checkout/{_caseName}: {context}: {result.ErrorText}");
    }

    private static void Check(bool condition, string context)
    {
        if (!condition) throw new Exception($"FAIL starry-checkout/{_caseName}: {context}");
        Console.WriteLine($"PASS starry-checkout/{_caseName}: {context}");
    }

    private static async Task<GitResult> GitOk(string cwd, params string[] args)
    {
        var result = await RunGit(cwd, args);
        if (result.Code != 0)
            throw new Exception($"FAIL starry-checkout/{_caseName}: git {string.Join(' ', args)} failed ({result.Code}): {result.ErrorText}");
        return result;
    }

    private static async Task<GitResult> GitText(string cwd, params string[] args) => await GitOk(cwd, args);

    private sealed record GitResult(int Code, byte[] Out, byte[] Err)
    {
        public string Text => Encoding.UTF8.GetString(Out).TrimEnd('\r', '\n');
        public string ErrorText => Encoding.UTF8.GetString(Err).Trim();
    }

    private static async Task<GitResult> RunGit(string cwd, string[] args, byte[]? stdin = null, IReadOnlyDictionary<string, string?>? env = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = NullDevice;
        start.Environment["GIT_CONFIG_SYSTEM"] = NullDevice;
        start.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_CEILING_DIRECTORIES"] = _fixtureRoot;
        if (_fixtureRoot.Length > 0)
            start.Environment["XDG_CONFIG_HOME"] = Path.Combine(_fixtureRoot, "xdg-config");
        if (env is not null)
            foreach (var option in env)
            {
                if (option.Value is null) start.Environment.Remove(option.Key);
                else start.Environment[option.Key] = option.Value;
            }
        foreach (var option in new[]
                 {
                     "-c", "safe.directory=*", "-c", "core.hooksPath=" + NullDevice, "-c", "core.longpaths=true",
                     "-c", "commit.gpgsign=false", "-c", "gc.auto=0", "-c", "protocol.file.allow=always",
                     "-c", "advice.detachedHead=false"
                 })
            start.ArgumentList.Add(option);
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Unable to start git.");
        using var stdout = new MemoryStream();
        try
        {
            var outputTask = process.StandardOutput.BaseStream.CopyToAsync(stdout);
            var errorTask = process.StandardError.ReadToEndAsync();
            async Task FeedAsync()
            {
                if (stdin is null) return;
                try { await process.StandardInput.BaseStream.WriteAsync(stdin); }
                finally { process.StandardInput.Close(); }
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            await Task.WhenAll(FeedAsync(), process.WaitForExitAsync(timeout.Token));
            await outputTask;
            var error = await errorTask;
            return new GitResult(process.ExitCode, stdout.ToArray(), Encoding.UTF8.GetBytes(error));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(); } catch { }
            throw new TimeoutException($"git {string.Join(' ', args)} timed out");
        }
    }

    private static string FileUrl(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    private static void WriteBytes(string root, string relative, byte[] bytes)
    {
        var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(WinPath(Path.GetDirectoryName(full)!));
        File.WriteAllBytes(WinPath(full), bytes);
    }

    private static void WriteText(string root, string relative, string text) =>
        WriteBytes(root, relative, Encoding.UTF8.GetBytes(text));

    private static byte[] ReadBytes(string root, string relative) =>
        File.ReadAllBytes(WinPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))));

    private static string WinPath(string path)
    {
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        var full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() && full.Length >= 240 ? @"\\?\" + full : full;
    }

    private static void TryDelete(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var physical = WinPath(path);
                if (Directory.Exists(physical)) Directory.Delete(physical, recursive: true);
                else if (File.Exists(physical)) File.Delete(physical);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }

    private sealed class SkipCaseException(string message) : Exception(message) { }
}
