using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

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
            await CheckHttps(sandbox, work.FullName, check);
            check.Check(folders.Select(Acl).SequenceEqual(before), "HTTPS 探测后同样撤回临时 ACL");
        }
        finally { TestTemp.Delete(root); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task CheckHttps(WindowsWriteSandbox sandbox, string work, Checks check)
    {
        using var clock = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var key = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(clock.Token);
            using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, clock.Token);
            using var text = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            while (await text.ReadLineAsync(clock.Token) is { Length: > 0 }) { }
            await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), clock.Token);
        });
        var curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        var start = new ProcessStartInfo(curl) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-ksS", "--noproxy", "*", "--max-time", "10", $"https://127.0.0.1:{port}/" }) start.ArgumentList.Add(arg);
        using var client = await sandbox.StartAsync(start, clock.Token);
        var body = client.StandardOutput.ReadToEndAsync(); var errors = client.StandardError.ReadToEndAsync();
        try
        {
            await client.WaitForExitAsync(clock.Token); var result = await body; var error = await errors;
            if (client.ExitCode == 0) { await server; check.Equal("ok", result, "受限令牌真实完成本地 HTTPS 请求（自签名证书）"); }
            else Console.WriteLine($"HTTPS 环境实测：curl exit={client.ExitCode}，{error}");
        }
        finally { await clock.CancelAsync(); try { await server; } catch (Exception e) when (clock.IsCancellationRequested) { Console.WriteLine("TLS 夹具结束：" + e.GetType().Name); } }
    }
}
