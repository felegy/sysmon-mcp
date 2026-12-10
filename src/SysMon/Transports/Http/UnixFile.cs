using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SysMon.Transports.Http;

/// <summary>
/// File type probe for the Unix socket path. .NET exposes no "is this a socket" test, so this calls statx(2)
/// (whose struct layout is the same on every architecture) without following symlinks.
/// </summary>
internal static partial class UnixFile
{
    internal enum Kind
    {
        Missing,
        Socket,
        Other,
    }

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxType = 0x1;
    private const int ModeOffset = 28; // stx_mode (u16)
    private const int Enoent = 2;
    private const int Enotdir = 20;

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int dirfd, string path, int flags, uint mask, ref byte buffer);

    public static Kind GetKind(string path)
    {
        try
        {
            Span<byte> buffer = stackalloc byte[256];
            buffer.Clear();
            if (Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxType, ref MemoryMarshal.GetReference(buffer)) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                return errno is Enoent or Enotdir ? Kind.Missing : Kind.Other;
            }

            var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[ModeOffset..]);
            return (mode & 0xF000) == 0xC000 ? Kind.Socket : Kind.Other;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // No statx: be conservative. Anything that exists is treated as "not a socket" and left alone.
            return File.Exists(path) || Directory.Exists(path) ? Kind.Other : Kind.Missing;
        }
    }
}
