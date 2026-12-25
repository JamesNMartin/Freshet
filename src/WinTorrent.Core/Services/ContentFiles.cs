using System.Runtime.InteropServices;

namespace WinTorrent.Core.Services;

/// <summary>What Windows offers for downloaded files beyond plain reading and writing.</summary>
static partial class ContentFiles
{
    /// <summary>Marks a file as coming from the internet, so that Windows checks it before running it.</summary>
    public static void MarkAsDownloaded(string path)
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.SetLastWriteTimeUtc(path, written); // the engine uses this to tell whether a file changed
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Drives formatted as FAT have nowhere to keep the mark.
        }
    }

    /// <summary>Moves a file to the Recycle Bin. A drive without one deletes it for good.</summary>
    public static void Recycle(string path)
    {
        const uint delete = 3;
        const ushort silent = 0x4, noConfirmation = 0x10, allowUndo = 0x40, noErrorWindow = 0x400;
        var from = Marshal.StringToHGlobalUni(Path.GetFullPath(path) + "\0"); // a list that ends in a second zero
        try
        {
            var operation = new Operation { Function = delete, From = from, Flags = silent | noConfirmation | allowUndo | noErrorWindow };
            var code = SHFileOperation(ref operation);
            if (code != 0 || operation.Aborted != 0)
                throw new IOException($"Windows could not move it to the Recycle Bin (error {code}).");
        }
        finally
        {
            Marshal.FreeHGlobal(from);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Operation
    {
        public nint Window;
        public uint Function;
        public nint From, To;
        public ushort Flags;
        public int Aborted;
        public nint Mappings, Title;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperation(ref Operation operation);
}
