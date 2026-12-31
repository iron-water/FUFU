using global::Fumo;
using global::Fumo.Kernel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FuFuCode.Core.Runtimes;

namespace FuFuCode.Fumo.Tests;

internal static class WindowsSandboxTests
{
    public static Task RunAsync(Checks checks)
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("SKIP 仅 Windows 可实测受限主令牌。"); return Task.CompletedTask; }
        return Windows(checks);
    }
    [SupportedOSPlatform("windows")]
    private static async Task Windows(Checks check)
    {
        var root = TestTemp.Create("restricted-token");
        var work = Directory.CreateDirectory(Path.Combine(root, "work"));
        var extra = Directory.CreateDirectory(Path.Combine(root, "allow"));
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside"));
        var privateData = Directory.CreateDirectory(Path.Combine(root, "mock-fumo-data"));
        Directory.CreateDirectory(Path.Combine(work.FullName, ".git"));
        var folders = new[] { work, extra, outside, privateData };
        static string Acl(DirectoryInfo d) => d.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var before = folders.Select(Acl).ToArray();
        try
        {
            var sandbox = new WindowsWriteSandbox(work.FullName, privateData.FullName, [extra.FullName]);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { WorkingDirectory = work.FullName,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            start.Arguments = "/d /c echo yes>inside.txt & echo yes>.git\\mark & echo yes>..\\allow\\allowed.txt & echo no>..\\outside\\forbidden.txt & echo no>..\\mock-fumo-data\\forbidden.txt";
            using (var child = await sandbox.StartAsync(start, default))
            {
                var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
                await child.WaitForExitAsync(default).WaitAsync(TimeSpan.FromSeconds(20)); await Task.WhenAll(stdout, stderr);
                check.Check(File.Exists(Path.Combine(work.FullName, "inside.txt")) && File.Exists(Path.Combine(work.FullName, ".git", "mark")) &&
                    File.Exists(Path.Combine(extra.FullName, "allowed.txt")), $"受限令牌可写工作区、.git 和明确白名单；exit={child.ExitCode}，stderr={await stderr}");
                check.Check(!File.Exists(Path.Combine(outside.FullName, "forbidden.txt")) && !File.Exists(Path.Combine(privateData.FullName, "forbidden.txt")),
                    "真实 Windows 访问检查拒绝工作区外和模拟 FUMO 数据根写入");
            }
            check.Check(folders.Select(Acl).SequenceEqual(before), "所有临时 ACL 撤回，保留原有 DACL");
            try { await CheckHttps(sandbox, work.FullName, check); }
            finally { check.Check(folders.Select(Acl).SequenceEqual(before), "HTTPS 探测后同样撤回临时 ACL"); }
        }
        finally { TestTemp.Delete(root); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task CheckHttps(WindowsWriteSandbox sandbox, string work, Checks check)
    {
        var go = ToolchainCatalog.FindOnPath(["go.exe"]);
        var candidates = go is null ? CurlCandidates().Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : new[] { await BuildHttpsClientAsync(work, go) };
        foreach (var executable in candidates)
        {
            if (await TryHttpsAsync(sandbox, work, check, executable, useCurl: go is null)) return;
        }
        throw new CheckFailed("没有受限 HTTPS 客户端能建立本地连接，已尝试 " + string.Join(", ", candidates));
    }

    [SupportedOSPlatform("windows")]
    private static async Task<bool> TryHttpsAsync(WindowsWriteSandbox sandbox, string work, Checks check, string executable, bool useCurl)
    {
        using var clock = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        // Schannel needs a named key. Dispose removes the temporary user key, without importing into a trust store.
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var start = new ProcessStartInfo(executable) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        if (useCurl)
        {
            var ca = Path.Combine(work, "fixture.pem");
            await File.WriteAllTextAsync(ca, cert.ExportCertificatePem(), clock.Token);
            var pin = Convert.ToBase64String(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
            foreach (var arg in new[] { "--disable", "--noproxy", "*", "--no-location", "--proto", "=https", "--http1.1",
                "--fail", "--silent", "--show-error", "--max-time", "10", "--cacert", ca, "--pinnedpubkey", "sha256//" + pin,
                $"https://127.0.0.1:{port}/" }) start.ArgumentList.Add(arg);
        }
        else
        {
            start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add(Convert.ToBase64String(cert.RawData));
        }
        using var client = await sandbox.StartAsync(start, clock.Token);
        bool connected = false;
        try
        {
            await Task.WhenAll(ServeAsync(), VerifyResponseAsync());
            return true;
        }
        catch (OperationCanceledException) when (clock.IsCancellationRequested && !connected && useCurl)
        {
            if (!client.HasExited) client.Kill();
            Console.Error.WriteLine($"{executable} 在 TCP 连接前超时。");
            return false;
        }
        catch (CheckFailed error) when (!connected && useCurl && client.ExitCode == unchecked((int)0xC0000142))
        {
            Console.Error.WriteLine($"{executable} 在 TCP 连接前 DLL 初始化失败。{error.Message}");
            return false;
        }

        async Task VerifyResponseAsync()
        {
            try
            {
                var body = client.StandardOutput.ReadToEndAsync(clock.Token);
                var errors = client.StandardError.ReadToEndAsync(clock.Token);
                await client.WaitForExitAsync(clock.Token);
                await Task.WhenAll(body, errors);
                check.Equal(0, client.ExitCode, $"受限 HTTPS 客户端 {executable} 正常退出，stderr={await errors}");
                check.Equal("ok", await body, "受限令牌真实完成本地 HTTPS 请求并读取响应");
            }
            catch
            {
                await clock.CancelAsync(); // Stop AcceptTcpClientAsync if the process failed before connecting.
                throw;
            }
        }

        async Task ServeAsync()
        {
            using var socket = await listener.AcceptTcpClientAsync(clock.Token);
            connected = true;
            using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, clock.Token);
            using var text = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            if (await text.ReadLineAsync(clock.Token) != "GET / HTTP/1.1") throw new InvalidDataException("Expected HTTPS GET /");
            while (await text.ReadLineAsync(clock.Token) is { Length: > 0 }) { }
            await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), clock.Token);
        }
    }

    private static IEnumerable<string> CurlCandidates()
    {
        if (ToolchainCatalog.FindOnPath(["git.exe"]) is { } git && Directory.GetParent(git)?.Parent is { } root)
        {
            foreach (var arch in new[] { "ucrt64", "mingw64", "clangarm64", "mingw32" })
            {
                var candidate = Path.Combine(root.FullName, arch, "bin", "curl.exe");
                if (File.Exists(candidate)) yield return candidate;
            }
        }
        var system = Path.Combine(Environment.SystemDirectory, "curl.exe");
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var path = Path.Combine(directory, "curl.exe");
            if (!path.Equals(system, StringComparison.OrdinalIgnoreCase) && File.Exists(path)) yield return path;
        }
        yield return system;
    }

    // CoreCLR and system curl can fail during DLL initialization on the private desktop.
    // Compile a standalone, standard-library-only client offline before entering the sandbox.
    private static async Task<string> BuildHttpsClientAsync(string work, string go)
    {
        const string source = """
            package main
            import (
                "crypto/tls"
                "crypto/x509"
                "encoding/base64"
                "fmt"
                "io"
                "net/http"
                "os"
                "strconv"
                "time"
            )
            func main() {
                port, err := strconv.ParseUint(os.Args[1], 10, 16)
                if err != nil || port == 0 { panic("invalid fixture port") }
                der, err := base64.StdEncoding.DecodeString(os.Args[2])
                if err != nil { panic(err) }
                cert, err := x509.ParseCertificate(der)
                if err != nil { panic(err) }
                roots := x509.NewCertPool()
                roots.AddCert(cert)
                client := http.Client{
                    Transport: &http.Transport{Proxy: nil, TLSClientConfig: &tls.Config{RootCAs: roots}},
                    CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
                    Timeout: 10*time.Second,
                }
                resp, err := client.Get(fmt.Sprintf("https://127.0.0.1:%d/", port))
                if err != nil { panic(err) }
                defer resp.Body.Close()
                if resp.StatusCode != 200 || !resp.TLS.PeerCertificates[0].Equal(cert) { panic("unexpected HTTPS response") }
                if _, err := io.Copy(os.Stdout, resp.Body); err != nil { panic(err) }
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(work, "probe.go"), source);
        var start = new ProcessStartInfo(go, "build -o probe.exe probe.go") { WorkingDirectory = work, UseShellExecute = false };
        start.Environment["TEST_TELEMETRY_DIR"] = Path.Combine(work, "go-telemetry");
        start.Environment["GOENV"] = "off";
        start.Environment.Remove("GOFLAGS");
        start.Environment["GOPROXY"] = "off";
        start.Environment["GOTOOLCHAIN"] = "local";
        start.Environment["GO111MODULE"] = "off";
        start.Environment["CGO_ENABLED"] = "0";
        using var compiler = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Go compiler.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await compiler.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            compiler.Kill(entireProcessTree: true);
            await compiler.WaitForExitAsync();
            throw new TimeoutException("Offline HTTPS client build timed out.");
        }
        if (compiler.ExitCode != 0) throw new InvalidOperationException($"HTTPS client build failed ({compiler.ExitCode}).");
        return Path.Combine(work, "probe.exe");
    }
}
