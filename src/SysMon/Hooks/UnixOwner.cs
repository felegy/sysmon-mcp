using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SysMon.Hooks;

/// <summary>The effective uid and the owner of a path (statx without following symlinks), for the state directory check.</summary>
public static partial class UnixOwner
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AccessWrite = 2; // W_OK
    private const int AccessExecute = 1; // X_OK
    private const uint StatxBasicStats = 0x7ff;
    private const int UidOffset = 20; // stx_uid (u32)
    private const int ModeOffset = 28; // stx_mode (u16)

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int dirfd, string path, int flags, uint mask, ref byte buffer);

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);

    /// <summary>Whether this process can create files in the directory. Unlike the mode bits this sees a read-only mount.</summary>
    public static bool CanWriteInto(string dir)
    {
        try
        {
            return Access(dir, AccessWrite | AccessExecute) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>True if the path (symlinks followed) is a regular file; false if not or unreadable.</summary>
    public static bool IsRegularFile(string path) => StatFile(path) is not null;

    /// <summary>The owner uid and the mode of a regular file (symlinks followed); null if it is none or unreadable.</summary>
    public static (uint Uid, int Mode)? StatFile(string path)
    {
        try
        {
            Span<byte> buffer = stackalloc byte[256];
            buffer.Clear();
            if (Statx(AtFdCwd, path, 0, StatxBasicStats, ref MemoryMarshal.GetReference(buffer)) != 0) return null;
            var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[ModeOffset..]);
            return (mode & 0xF000) == 0x8000 ? (BinaryPrimitives.ReadUInt32LittleEndian(buffer[UidOffset..]), mode & 0xFFF) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static uint CurrentUid() => GetEuid();

    /// <summary>The owner uid and whether the path is a real directory (not a symlink); null if it cannot be read.</summary>
    public static (uint Uid, bool IsDirectory)? Stat(string path)
    {
        try
        {
            Span<byte> buffer = stackalloc byte[256];
            buffer.Clear();
            if (Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, ref MemoryMarshal.GetReference(buffer)) != 0) return null;
            var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[ModeOffset..]);
            return (BinaryPrimitives.ReadUInt32LittleEndian(buffer[UidOffset..]), (mode & 0xF000) == 0x4000);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
