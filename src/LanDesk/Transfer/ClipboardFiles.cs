using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using LanDesk.Transfer;

namespace LanDesk;

internal static class ClipboardFiles
{
    private const uint FileDrop = 15;
    private const uint UnicodeText = 13;
    private const uint DibFormat = 8;
    private const uint DibV5Format = 17;
    private const string ReceivedFormat = "LanDesk.ReceivedFiles";
    private const uint MaxSourcePath = 32767;
    private const int ShellMaxPath = 260;
    private const int CopyEffect = 1;
    private const int LinkEffect = 4;
    private const long MaxDecodedBitmapBytes = 64L * 1024 * 1024;
    private static ReceivedClipboard? lastPublished;

    internal static Snapshot? ReadForSync(ClipboardChannels channels, int maxImageMiB = 24)
    {
        // A delayed-rendering owner can advertise a format before it can supply it.
        // Release the clipboard before backing off. Never retry across a newer copy,
        // and never repeatedly ask a slow owner to render a blocking format.
        var started = Environment.TickCount64;
        Stamp? expected = null;
        for (var attempt = 0; ; attempt++)
        {
            var result = ReadOnce(channels, maxImageMiB, expected, out var retry);
            if (!retry || result is null || attempt >= 2 || Environment.TickCount64 - started >= 200)
                return result;
            expected = result.Stamp;
            Thread.Sleep(20 << attempt);
        }
    }

    private sealed class UnavailableFormatException : IOException
    {
        internal UnavailableFormatException() : base("剪贴板内容尚未就绪，请重新复制。") { }
    }

    private static Snapshot? ReadOnce(ClipboardChannels channels, int maxImageMiB, Stamp? expected, out bool retry)
    {
        retry = false;
        if (!TryOpen(IntPtr.Zero)) return null;
        string[]? files = null;
        string? text = null;
        byte[]? imagePng = null;
        byte[]? dib = null;
        string? problem = null;
        long textOverflowBytes = 0;
        Stamp stamp;
        try
        {
            if (expected is { } prior && prior.Sequence != Current.Sequence) return null;
            if (!IsClipboardFormatAvailable(Format(ReceivedFormat)))
            {
                var hasFiles = IsClipboardFormatAvailable(FileDrop);
                if (!CanShare())
                {
                    if (hasFiles) problem = "剪贴板隐私设置阻止了这次文件同步。";
                }
                else if (hasFiles && (channels & ClipboardChannels.Files) != 0)
                {
                    var effect = Format("Preferred DropEffect");
                    if (!IsClipboardFormatAvailable(effect) || AllowsFileCopy(ReadDword(effect)))
                        files = ReadPaths();
                    else
                        problem = "请用复制发送文件（Ctrl+C）。";
                }
                else if (!hasFiles && (channels & ClipboardChannels.Images) != 0 && HasImageFormat())
                {
                    imagePng = ReadImagePng(Math.Clamp(maxImageMiB, 1, 24) * 1024L * 1024, out dib);
                    if (imagePng is null && dib is null) throw new UnavailableFormatException();
                }
                else if (!hasFiles && (channels & ClipboardChannels.Text) != 0 && IsClipboardFormatAvailable(UnicodeText))
                {
                    text = ReadText(out textOverflowBytes);
                }
            }
        }
        catch (UnavailableFormatException error) { retry = true; problem = error.Message; }
        catch (IOException error) { problem = error.Message; }
        finally { stamp = Current; CloseClipboard(); }

        // No image decoding, PNG compression or UTF-8 conversion while another application needs the clipboard.
        if (dib is not null)
        {
            try { imagePng = ConvertDibToPng(dib, Math.Clamp(maxImageMiB, 1, 24) * 1024L * 1024); }
            catch (Exception ex) when (ex is IOException or ArgumentException or ExternalException or OverflowException or OutOfMemoryException)
            { problem = "无法同步这张位图，请检查图片尺寸和格式。"; }
        }
        if (text is not null && Encoding.UTF8.GetByteCount(text) is var size && size > ClipboardBlobOffer.MaxTextBytes)
        {
            textOverflowBytes = size;
            text = null;
        }
        return new Snapshot(stamp, files, text, imagePng, problem, textOverflowBytes);
    }

    private static bool HasImageFormat()
    {
        var png = RegisterClipboardFormatW("PNG");
        return (png != 0 && IsClipboardFormatAvailable(png)) ||
            IsClipboardFormatAvailable(DibV5Format) || IsClipboardFormatAvailable(DibFormat);
    }

    private static bool CanShare() =>
        !IsClipboardFormatAvailable(Format("ExcludeClipboardContentFromMonitorProcessing")) &&
        Allows("CanIncludeInClipboardHistory") && Allows("CanUploadToCloudClipboard");

    private static string[] ReadPaths()
    {
        var drop = GetClipboardData(FileDrop);
        if (drop == IntPtr.Zero) throw new UnavailableFormatException();
        var count = DragQueryFileW(drop, uint.MaxValue, null, 0);
        if (count == 0) throw new IOException("剪贴板中没有有效文件或文件夹。");
        if (count > 2048) throw new IOException("单次剪贴板复制条目过多，请通过「传输中心」拖放发送。");
        var paths = new string[count];
        for (uint index = 0; index < count; index++)
        {
            var length = DragQueryFileW(drop, index, null, 0);
            if (length >= MaxSourcePath || length == 0) throw new IOException("剪贴板文件路径无效。");
            var name = new StringBuilder((int)length + 1);
            if (DragQueryFileW(drop, index, name, (uint)name.Capacity) != length)
                throw new IOException("无法完整读取剪贴板文件路径。");
            paths[index] = name.ToString();
            if (!Path.IsPathFullyQualified(paths[index])) throw new IOException("剪贴板包含无效文件路径。");
        }
        return paths;
    }

    private static uint Format(string name)
    {
        var id = RegisterClipboardFormatW(name);
        return id != 0 ? id : throw new IOException("无法注册所需的剪贴板格式。");
    }

    private static bool Allows(string name)
    {
        var format = Format(name);
        return !IsClipboardFormatAvailable(format) || ReadDword(format) is { } value && AllowsValue(value);
    }

    private static int? ReadDword(uint format)
    {
        var memory = GetClipboardData(format);
        if (memory == IntPtr.Zero) throw new UnavailableFormatException();
        if (GlobalSize(memory) < sizeof(uint)) return null;
        var address = GlobalLock(memory);
        if (address == IntPtr.Zero) throw new UnavailableFormatException();
        try { return Marshal.ReadInt32(address); }
        finally { GlobalUnlock(memory); }
    }

    private static string? ReadText(out long overflowBytes)
    {
        overflowBytes = 0;
        const long bytesLimit = ClipboardBlobOffer.MaxTextBytes;
        var memory = GetClipboardData(UnicodeText);
        if (memory == IntPtr.Zero) throw new UnavailableFormatException();
        var totalChars = GlobalSize(memory) / sizeof(char);
        if (totalChars == 0) return null;
        if (totalChars > (nuint)(bytesLimit + 1))
        {
            overflowBytes = (long)Math.Min(totalChars * 2UL, (ulong)long.MaxValue);
            return null;
        }
        var capacity = (int)totalChars;
        var address = GlobalLock(memory);
        if (address == IntPtr.Zero) throw new UnavailableFormatException();
        try
        {
            var text = Marshal.PtrToStringUni(address, capacity);
            var end = text.IndexOf('\0');
            if (end < 0) end = text.Length;
            if (end == 0) return null;
            return text[..end];
        }
        finally { GlobalUnlock(memory); }
    }

    private static byte[]? ReadImagePng(long maxPngBytes, out byte[]? dib)
    {
        dib = null;
        var pngFormat = RegisterClipboardFormatW("PNG");
        if (pngFormat != 0 && IsClipboardFormatAvailable(pngFormat))
        {
            var raw = ReadRawBytes(pngFormat, maxPngBytes);
            if (raw is { Length: > 8 })
            {
                ValidatePngDimensions(raw);
                return raw;
            }
        }
        var dibBytes = IsClipboardFormatAvailable(DibV5Format)
            ? ReadRawBytes(DibV5Format, MaxDecodedBitmapBytes + 1024)
            : IsClipboardFormatAvailable(DibFormat)
                ? ReadRawBytes(DibFormat, MaxDecodedBitmapBytes + 1024)
                : null;
        if (dibBytes is null || dibBytes.Length < 40) return null;
        dib = dibBytes;
        return null;
    }

    private static byte[]? ReadRawBytes(uint format, long maxBytes)
    {
        var memory = GetClipboardData(format);
        if (memory == IntPtr.Zero) return null;
        var size = GlobalSize(memory);
        if (size == 0) return null;
        if (size > (nuint)maxBytes)
            throw new IOException($"剪贴板图片超过同步上限（{FileReceipt.FormatSize(maxBytes)}）。");
        var address = GlobalLock(memory);
        if (address == IntPtr.Zero) return null;
        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(address, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(memory); }
    }

    private static byte[] ConvertDibToPng(byte[] dib, long maxPngBytes)
    {
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4));
        var height = Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4)));
        var bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14, 2));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16, 4));
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32, 4));
        if (headerSize < 40 || headerSize > dib.Length || width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            (long)width * height * 4 > MaxDecodedBitmapBytes)
            throw new IOException("剪贴板位图尺寸无效或超出内存安全上限。");

        var paletteBytes = 0L;
        if (bpp <= 8)
            paletteBytes = (colorsUsed > 0 ? colorsUsed : 1u << bpp) * 4L;
        else if (headerSize == 40 && compression == 3)
            paletteBytes = 12;

        var pixelOffset = 14L + headerSize + paletteBytes;
        if (pixelOffset < 54 || pixelOffset >= 14L + dib.Length)
            throw new IOException("剪贴板位图格式不受支持。");

        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), (int)pixelOffset);
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);

        using var input = new MemoryStream(bmp, writable: false);
        using var bitmap = new Bitmap(input);
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        if (output.Length > maxPngBytes)
            throw new IOException($"剪贴板图片编码后超过上限（{FileReceipt.FormatSize(maxPngBytes)}）。");
        return output.ToArray();
    }

    internal static void ValidatePngDimensions(byte[] pngBytes)
    {
        if (pngBytes.Length < 24 ||
            pngBytes[0] != 0x89 || pngBytes[1] != 0x50 || pngBytes[2] != 0x4E || pngBytes[3] != 0x47 ||
            pngBytes[12] != (byte)'I' || pngBytes[13] != (byte)'H' || pngBytes[14] != (byte)'D' || pngBytes[15] != (byte)'R')
            throw new IOException("剪贴板图片数据不是有效的 PNG。");
        var width = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(20, 4));
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 ||
            (long)width * height * 4 > MaxDecodedBitmapBytes)
            throw new IOException("剪贴板图片分辨率超出安全上限。");
    }

    private static byte[] ConvertPngToDib(byte[] pngBytes)
    {
        ValidatePngDimensions(pngBytes);
        using var input = new MemoryStream(pngBytes, writable: false);
        using var source = new Bitmap(input);
        var width = source.Width;
        var height = source.Height;
        if (width <= 0 || height <= 0 || (long)width * height * 4 > MaxDecodedBitmapBytes)
            throw new IOException("剪贴板图片尺寸超出安全上限。");
        using var argb = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(argb))
        {
            g.Clear(Color.White);
            g.DrawImageUnscaled(source, 0, 0);
        }
        var stride = width * 4;
        var dib = new byte[40 + stride * height];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), height);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20), stride * height);
        var locked = argb.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var srcRow = locked.Scan0 + y * locked.Stride;
                var dstOffset = 40 + (height - 1 - y) * stride;
                Marshal.Copy(srcRow, dib, dstOffset, stride);
            }
        }
        finally { argb.UnlockBits(locked); }
        return dib;
    }

    internal sealed record Snapshot(Stamp Stamp, string[]? Files, string? Text, byte[]? ImagePng, string? Message,
        long TextOverflowBytes = 0);
    internal readonly record struct Stamp(uint Sequence);

    internal static bool AllowsValue(int value) => value == 1;
    internal static bool AllowsFileCopy(int? value) =>
        value is { } effect && (effect & CopyEffect) != 0 && (effect & ~(CopyEffect | LinkEffect)) == 0;

    internal static Stamp Current => new(GetClipboardSequenceNumber());

    internal static byte[]? EncodeFileList(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || paths.Any(path => path.Length >= ShellMaxPath ||
            path.Contains('\0') || !Path.IsPathFullyQualified(path))) return null;
        var utf16 = Encoding.Unicode.GetBytes(string.Join('\0', paths) + "\0\0");
        var drop = new byte[20 + utf16.Length];
        BinaryPrimitives.WriteInt32LittleEndian(drop, 20);
        BinaryPrimitives.WriteInt32LittleEndian(drop.AsSpan(16), 1);
        utf16.CopyTo(drop, 20);
        return drop;
    }

    internal static bool TryPublish(IReadOnlyList<string> paths, Stamp expected)
    {
        if (EncodeFileList(paths) is not { } drop) return false;
        return Publish(expected,
        [
            (Format(ReceivedFormat), Guid.NewGuid().ToByteArray(), IntPtr.Zero),
            (Format("Preferred DropEffect"), [1, 0, 0, 0], IntPtr.Zero),
            (FileDrop, drop, IntPtr.Zero)
        ]);
    }

    internal static bool TryPublishText(string text, Stamp expected) =>
        text.Length != 0 && Publish(expected,
        [
            (Format(ReceivedFormat), Guid.NewGuid().ToByteArray(), IntPtr.Zero),
            (UnicodeText, Encoding.Unicode.GetBytes(text + "\0"), IntPtr.Zero)
        ]);

    internal static bool TryPublishImage(byte[] pngBytes, Stamp expected)
    {
        if (Current.Sequence != expected.Sequence) return false;
        var dib = ConvertPngToDib(pngBytes);
        return Publish(expected,
        [
            (Format(ReceivedFormat), Guid.NewGuid().ToByteArray(), IntPtr.Zero),
            (Format("PNG"), pngBytes, IntPtr.Zero),
            (DibFormat, dib, IntPtr.Zero)
        ]);
    }

    private static bool Publish(Stamp expected, (uint Format, byte[] Data, IntPtr Handle)[] contents)
    {
        if (Current.Sequence != expected.Sequence) return false;
        var window = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) return false;
        try
        {
            for (var index = 0; index < contents.Length; index++)
            {
                ref var item = ref contents[index];
                item.Handle = GlobalAlloc(2, (nuint)item.Data.Length);
                if (item.Handle == IntPtr.Zero) return false;
                var address = GlobalLock(item.Handle);
                if (address == IntPtr.Zero) return false;
                try { Marshal.Copy(item.Data, 0, address, item.Data.Length); }
                finally { GlobalUnlock(item.Handle); }
            }
            if (!TryOpen(window)) return false;
            try
            {
                if (Current.Sequence != expected.Sequence || !EmptyClipboard()) return false;
                for (var index = 0; index < contents.Length; index++)
                {
                    ref var item = ref contents[index];
                    if (SetClipboardData(item.Format, item.Handle) == IntPtr.Zero) return false;
                    item.Handle = IntPtr.Zero;
                }
                Volatile.Write(ref lastPublished, new ReceivedClipboard(new Guid(contents[0].Data), System.Diagnostics.Stopwatch.GetTimestamp()));
                return true;
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            foreach (var item in contents)
                if (item.Handle != IntPtr.Zero) GlobalFree(item.Handle);
            DestroyWindow(window);
        }
    }

    internal static bool ExpiryDue(int minutes) =>
        minutes > 0 && Volatile.Read(ref lastPublished) is { } item &&
        System.Diagnostics.Stopwatch.GetElapsedTime(item.Published) >= TimeSpan.FromMinutes(minutes);

    internal static void Expire(int minutes)
    {
        var item = Volatile.Read(ref lastPublished);
        if (item is null || minutes <= 0 || System.Diagnostics.Stopwatch.GetElapsedTime(item.Published) < TimeSpan.FromMinutes(minutes) ||
            !TryOpen(IntPtr.Zero)) return;
        try
        {
            if (!ReferenceEquals(item, Volatile.Read(ref lastPublished))) return;
            var format = Format(ReceivedFormat);
            if (!IsClipboardFormatAvailable(format) || !ContainsMarker(format, item.Id) || EmptyClipboard())
                Interlocked.CompareExchange(ref lastPublished, null, item);
        }
        finally { CloseClipboard(); }
    }

    private static bool ContainsMarker(uint format, Guid expected)
    {
        var memory = GetClipboardData(format);
        if (memory == IntPtr.Zero || GlobalSize(memory) < 16) return false;
        var address = GlobalLock(memory);
        if (address == IntPtr.Zero) return false;
        try
        {
            var bytes = new byte[16];
            Marshal.Copy(address, bytes, 0, bytes.Length);
            return new Guid(bytes) == expected;
        }
        finally { GlobalUnlock(memory); }
    }

    private sealed record ReceivedClipboard(Guid Id, long Published);

    private static bool TryOpen(IntPtr owner)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(owner)) return true;
            if (attempt < 4) Thread.Sleep(owner == IntPtr.Zero ? 8 : 15 << attempt);
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string? name, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr module, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? data, uint length);
}
