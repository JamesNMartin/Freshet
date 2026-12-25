using System.Diagnostics;
using System.Net;
using WinTorrent.Network;
using WinTorrent.Network.WireGuard;
using Xunit;

namespace WinTorrent.Tests.Interop;

/// <summary>A Linux kernel WireGuard peer running in WSL. Tests that need it are skipped where WSL is missing.</summary>
sealed class KernelPeer : IDisposable
{
    readonly Process process;

    KernelPeer(Process process, WireGuardConfig config)
    {
        this.process = process;
        Config = config;
    }

    public WireGuardConfig Config { get; }

    public static async Task<KernelPeer> StartAsync(double loss = 0, double delay = 0, byte[]? clientPublicKey = null)
    {
        var server = WireGuardCrypto.GeneratePrivateKey();
        var client = WireGuardCrypto.GeneratePrivateKey();
        // Without a preshared key WireGuard uses zeros, which is what Mullvad does.
        var psk = clientPublicKey is null ? System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) : new byte[32];
        var script = Path.Combine(AppContext.BaseDirectory, "Interop", "wg_peer.py");
        var info = new ProcessStartInfo("wsl.exe") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])["-d", Environment.GetEnvironmentVariable("WINTORRENT_TEST_DISTRO") ?? "Ubuntu-24.04", "--", "python3",
            "/mnt/" + char.ToLowerInvariant(script[0]) + script[2..].Replace('\\', '/'),
            Convert.ToBase64String(server), Convert.ToBase64String(clientPublicKey ?? WireGuardCrypto.PublicKey(client)), Convert.ToBase64String(psk),
            loss.ToString(System.Globalization.CultureInfo.InvariantCulture), delay.ToString(System.Globalization.CultureInfo.InvariantCulture)])
            info.ArgumentList.Add(argument);

        Process? process = null;
        string? line = null, error = null;
        try
        {
            process = Process.Start(info)!;
            line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (line is null)
                error = await process.StandardError.ReadToEndAsync();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
        {
            error = ex.Message;
        }
        if (line is null || !line.StartsWith("READY"))
        {
            process?.Kill();
            Assert.Skip($"Kernel WireGuard is not available through WSL: {error ?? line}");
        }
        var parts = line.Split(' ');
        var endpoint = new IPEndPoint(IPAddress.Parse(parts[1]), int.Parse(parts[2]));
        return new KernelPeer(process!, new WireGuardConfig(client, WireGuardCrypto.PublicKey(server), endpoint, psk));
    }

    public async Task<TunnelNetwork> ConnectAsync()
    {
        var network = new TunnelNetwork(IPAddress.Parse("10.64.0.2"), IPAddress.Parse("fd00::2"), [IPAddress.Parse("10.64.0.1")]);
        await network.ConnectAsync(Config, TimeSpan.FromSeconds(15), default);
        return network;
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
