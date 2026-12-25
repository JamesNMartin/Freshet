using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using WinTorrent.Network;
using WinTorrent.Network.OpenVpn;
using Xunit;

namespace WinTorrent.Tests.Interop;

/// <summary>A real OpenVPN server running in WSL. Tests that need it are skipped where it is missing.</summary>
sealed class OpenVpnPeer : IDisposable
{
    public const string User = "tester", Password = "correct horse";
    readonly Process process;

    OpenVpnPeer(Process process, string file) => (this.process, File) = (process, file);

    public string File { get; }

    public static async Task<OpenVpnPeer> StartAsync(object options)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Interop", "ovpn_peer.py");
        var info = new ProcessStartInfo("wsl.exe") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])["-d", Environment.GetEnvironmentVariable("WINTORRENT_TEST_DISTRO") ?? "Ubuntu-24.04", "--exec", "python3",
            "/mnt/" + char.ToLowerInvariant(script[0]) + script[2..].Replace('\\', '/'), JsonSerializer.Serialize(options)])
            info.ArgumentList.Add(argument);
        Process? process = null;
        string? line = null, error = null;
        try
        {
            process = Process.Start(info)!;
            line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (line is null)
                error = await process.StandardError.ReadToEndAsync();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
        {
            error = ex.Message;
        }
        if (line?.StartsWith("READY ") == true)
            return new OpenVpnPeer(process!, Encoding.UTF8.GetString(Convert.FromBase64String(line[6..])));
        process?.Kill();
        if (error?.Contains("Options error") == true)
            Assert.Fail(error);
        Assert.Skip($"OpenVPN is not available through WSL: {error ?? line}");
        throw new UnreachableException();
    }

    public async Task<TunnelNetwork> ConnectAsync(string user = User, string password = Password, int seconds = 30)
    {
        var profile = OpenVpnProfile.Parse(File);
        var remote = profile.Remotes[0];
        var network = new TunnelNetwork();
        try
        {
            await network.ConnectAsync(new OpenVpnLink(profile, new IPEndPoint(IPAddress.Parse(remote.Host), remote.Port), remote.Tcp, user, password), TimeSpan.FromSeconds(seconds), default);
        }
        catch
        {
            network.Dispose();
            throw;
        }
        return network;
    }

    public async Task<string> LogAsync()
    {
        await process.StandardInput.WriteLineAsync("log");
        return Encoding.UTF8.GetString(Convert.FromBase64String((await process.StandardOutput.ReadLineAsync())!));
    }

    public void Dispose()
    {
        try
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(5000))
                process.Kill();
        }
        catch (InvalidOperationException)
        {
        }
        process.Dispose();
    }
}
