using System.Runtime.InteropServices;

namespace PythonTarFile;

internal static class HardLinks
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateWindows(string link, string source, IntPtr reserved);

    [DllImport("System.Native", EntryPoint = "SystemNative_Link", ExactSpelling = true)]
    private static extern int CreateUnix([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string link);

    internal static bool TryCreate(string source, string link)
    {
        if (OperatingSystem.IsWindows())
            return CreateWindows(link, source, IntPtr.Zero);
        try { return CreateUnix(source, link) == 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
