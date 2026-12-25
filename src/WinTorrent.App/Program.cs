using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace WinTorrent.App;

/// <summary>Command line: [--data folder] [--minimized] [torrent files, magnet links or web addresses...]</summary>
public static class Program
{
    public static string DataDirectory { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinTorrent");
    public static bool Minimized { get; private set; }
    public static List<string> Sources { get; } = [];

    /// <summary>Raised on a worker thread when another copy was started and handed over what it was asked to open.</summary>
    public static event Action<List<string>>? Activated;

    [STAThread]
    static int Main(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--data" && i + 1 < args.Length)
                DataDirectory = Path.GetFullPath(args[++i]);
            else if (args[i] == "--minimized")
                Minimized = true;
            else
                Sources.Add(File.Exists(args[i]) ? Path.GetFullPath(args[i]) : args[i]);
        }

        // Two copies on one data folder would fight over the same files and the same VPN device.
        var id = "WinTorrent-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DataDirectory.ToUpperInvariant())))[..16];
        using var single = new Mutex(true, @"Local\" + id, out var first);
        if (!first)
        {
            HandOver(id);
            return 0;
        }
        _ = ListenAsync(id);
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(start =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        return 0;
    }

    static void HandOver(string id)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            pipe.Write(JsonSerializer.SerializeToUtf8Bytes(Sources));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // The first copy is closing. There is nobody to tell.
        }
    }

    static async Task ListenAsync(string id)
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(id, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                Activated?.Invoke(await JsonSerializer.DeserializeAsync<List<string>>(pipe).ConfigureAwait(false) ?? []);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }
}
