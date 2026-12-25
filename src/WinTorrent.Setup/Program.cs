using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

// Unpacks the app into a temporary folder, lets it install itself from there, and cleans up.
var folder = Directory.CreateTempSubdirectory("WinTorrent-Setup-").FullName;
try
{
    using (var payload = typeof(Program).Assembly.GetManifestResourceStream("program.zip") ?? throw new InvalidDataException("This setup program was built without its content. Use package.ps1."))
    using (var archive = new ZipArchive(payload))
        archive.ExtractToDirectory(folder);
    var start = new ProcessStartInfo(Path.Combine(folder, "WinTorrent.exe")) { WorkingDirectory = Environment.CurrentDirectory };
    start.ArgumentList.Add("--setup");
    foreach (var argument in args)
        start.ArgumentList.Add(argument);
    using var setup = Process.Start(start)!;
    setup.WaitForExit();
    return setup.ExitCode;
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
{
    // Nothing of WinUI is available before the app is unpacked.
    if (!args.Contains("--silent"))
        _ = MessageBox(0, ex.Message, "WinTorrent Setup", 0x10);
    return 1;
}
finally
{
    // Files stay in use for a moment after the app ends.
    for (var i = 0; i < 10 && Directory.Exists(folder); i++)
    {
        try
        {
            Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Thread.Sleep(300);
        }
    }
}

partial class Program
{
    [LibraryImport("user32", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string title, uint type);
}
