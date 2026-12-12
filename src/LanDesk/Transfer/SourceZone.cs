using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LanDesk.Transfer;

internal static class SourceZone
{
    private const uint NamedStreams = 0x00040000;

    internal static bool SupportsMark(SafeFileHandle source)
    {
        if (!GetVolumeInformationByHandleW(source, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero,
            out var flags, IntPtr.Zero, 0))
            throw new IOException("无法核验源卷的 Windows 来源标记支持。", new Win32Exception(Marshal.GetLastWin32Error()));
        return (flags & NamedStreams) != 0;
    }

    internal static async Task<byte> ReadAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var buffer = new char[1024];
        var line = new char[96];
        var length = 0;
        var inZoneSection = false;
        byte zone = 0;
        var scanned = 0;
        while (true)
        {
            var count = await reader.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) break;
            scanned += count;
            if (scanned > 1024 * 1024) return 4;
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] == '\n')
                {
                    if (!ReadLine()) return 4;
                    length = 0;
                }
                else if (length < line.Length) line[length++] = buffer[i];
            }
        }
        if (!ReadLine()) return 4;
        return zone == 0 ? (byte)4 : zone;

        bool ReadLine()
        {
            var text = line.AsSpan(0, length).Trim();
            if (!text.IsEmpty && text[0] == '[')
                inZoneSection = length < line.Length && text.Equals("[ZoneTransfer]", StringComparison.OrdinalIgnoreCase);
            if (!inZoneSection) return true;
            var equals = text.IndexOf('=');
            if (equals < 0 || !text[..equals].Trim().Equals("ZoneId", StringComparison.OrdinalIgnoreCase)) return true;
            var value = text[(equals + 1)..].Trim();
            if (zone != 0 || length == line.Length || value.Length != 1 || value[0] is < '0' or > '4') return false;
            zone = value[0] == '4' ? (byte)4 : (byte)3;
            return true;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file,
        IntPtr volume, uint volumeLength, IntPtr serial, IntPtr maxName, out uint flags, IntPtr format, uint formatLength);
}
