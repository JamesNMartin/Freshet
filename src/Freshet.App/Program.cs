using System.IO.Pipes;
using System.Text.Json;
using Freshet.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Freshet.App;

/// <summary>
/// Command line: [--data folder] [--minimized] [--open] [torrent files, magnet links or web addresses...]
/// To install or remove the app: --setup [--silent] [--folder folder], --uninstall [--silent]
/// </summary>
public static class Program
{
    public static string DefaultDataDirectory { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Freshet");
    internal static string FormerDataDirectory { get; } = Path.Combine(Path.GetDirectoryName(DefaultDataDirectory)!, FormerName.Name);
    public static string DataDirectory { get; private set; } = DefaultDataDirectory;
    /// <summary>"--setup" or "--uninstall" when the app was started for that alone.</summary>
    public static string? SetupTask { get; private set; }
    public static bool Minimized { get; private set; }
    public static List<string> Sources { get; } = [];

    /// <summary>Raised on a worker thread when another copy was started and handed over what it was asked to open.</summary>
    public static event Action<List<string>>? Activated;

    [STAThread]
    static int Main(string[] args)
    {
        // Only as the first argument, where the content of a link or a file name can never be.
        if (args is ["--setup" or "--uninstall", ..])
        {
            var folder = Array.IndexOf(args, "--folder") is > 0 and var at && at + 1 < args.Length ? args[at + 1] : null;
            if (args.Contains("--silent"))
                return SetupWindow.RunSilently(args[0] == "--uninstall", folder);
            SetupTask = args[0];
            Run();
            return 0;
        }
        var plain = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (plain)
                Sources.Add(File.Exists(args[i]) ? Path.GetFullPath(args[i]) : args[i]);
            else if (args[i] == "--open")
                plain = true;
            else if (args[i] == "--data" && i + 1 < args.Length)
                DataDirectory = Path.GetFullPath(args[++i]);
            else if (args[i] == "--minimized")
                Minimized = true;
            else
                Sources.Add(File.Exists(args[i]) ? Path.GetFullPath(args[i]) : args[i]);
        }

        // Two copies on one data folder would fight over the same files and the same VPN device.
        var id = FormerName.InstanceId("Freshet", DataDirectory);
        using var single = new Mutex(true, @"Local\" + id, out var first);
        if (!first)
        {
            HandOver(id);
            return 0;
        }
        if (DataDirectory == DefaultDataDirectory)
        {
            try
            {
                if (FormerName.MoveData(FormerDataDirectory, DataDirectory))
                    FormerName.TakeOverRegistration(Environment.ProcessPath!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Starting without the old settings would look as if they were lost.
                Interop.Tell(ex.Message);
                return 1;
            }
        }
        _ = ListenAsync(id);
        Run();
        return 0;
    }

    static void Run()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(start =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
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
