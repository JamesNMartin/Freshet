using System.Runtime.InteropServices;

namespace Peerwave.Core.Services;

/// <summary>Stores words in a shortcut that Windows can find it by, apart from its name.</summary>
static partial class ShortcutKeywords
{
    /// <summary>System.Keywords, which Explorer calls Tags.</summary>
    static readonly PropertyKey Keywords = new() { Format = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), Id = 5 };

    public static void Set(string shortcut, params string[] words)
    {
        const int readWrite = 2;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreFromParsingName(shortcut, 0, readWrite, typeof(IPropertyStore).GUID, out var pointer));
        try
        {
            var store = (IPropertyStore)Marshal.GetObjectForIUnknown(pointer);
            try
            {
                Marshal.ThrowExceptionForHR(InitPropVariantFromStringVector(words, (uint)words.Length, out var value));
                try
                {
                    store.SetValue(Keywords, value);
                    store.Commit();
                }
                finally
                {
                    _ = PropVariantClear(ref value);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(store); // or the file stays open
            }
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public nint Value1, Value2;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropVariant value);
        void SetValue(in PropertyKey key, in PropVariant value);
        void Commit();
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHGetPropertyStoreFromParsingName(string path, nint context, int flags, in Guid type, out nint store);

    [LibraryImport("propsys.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int InitPropVariantFromStringVector(string[] words, uint count, out PropVariant value);

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(ref PropVariant value);
}
