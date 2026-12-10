using System.Globalization;
using System.Runtime.InteropServices;

namespace SysMon.Metrics;

/// <summary>statvfs(3) through a source-generated P/Invoke (no reflection, Native AOT safe).</summary>
public sealed partial class LinuxFsStats : IFsStats
{
    /// <summary>glibc/musl 64-bit Linux struct statvfs (x86_64 and aarch64): 11 unsigned longs and int[6], 112 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct StatVfs
    {
        public ulong BlockSize;
        public ulong FragmentSize;
        public ulong Blocks;
        public ulong BlocksFree;
        public ulong BlocksAvail;
        public ulong Files;
        public ulong FilesFree;
        public ulong FilesAvail;
        public ulong FsId;
        public ulong Flags;
        public ulong NameMax;
        public int Spare0;
        public int Spare1;
        public int Spare2;
        public int Spare3;
        public int Spare4;
        public int Spare5;
    }

    [LibraryImport("libc", EntryPoint = "statvfs", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int StatVfsNative(string path, out StatVfs buf);

    public FsStat? Stat(string path)
    {
        try
        {
            if (StatVfsNative(path, out var s) != 0) return FsStat.Failed(ErrnoName(Marshal.GetLastPInvokeError()));
            var frsize = s.FragmentSize != 0 ? s.FragmentSize : s.BlockSize;
            return new FsStat(frsize, s.Blocks, s.BlocksAvail, s.Files, s.FilesAvail);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return FsStat.Failed("ENOSYS");
        }
    }

    internal static string ErrnoName(int errno) => errno switch
    {
        1 => "EPERM",
        2 => "ENOENT",
        4 => "EINTR",
        5 => "EIO",
        12 => "ENOMEM",
        13 => "EACCES",
        19 => "ENODEV",
        20 => "ENOTDIR",
        36 => "ENAMETOOLONG",
        38 => "ENOSYS",
        40 => "ELOOP",
        75 => "EOVERFLOW",
        107 => "ENOTCONN",
        116 => "ESTALE",
        _ => errno.ToString(CultureInfo.InvariantCulture),
    };
}
