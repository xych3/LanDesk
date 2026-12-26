using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LanDesk.Transfer;
using Microsoft.Win32.SafeHandles;

namespace LanDesk;

internal sealed class WindowsInbox : IDisposable
{
    private const uint DirectoryAccess = 0x001000A3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint ReparsePoint = 0x400;
    private const int CandidateLimit = 256;
    private const string StagePrefix = ".landesk-p-";
    private const string IntentPrefix = ".landesk-i-";
    private const string PartExtension = ".part";
    private const string IntentExtension = ".bin";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly object StagingGate = new();
    private readonly SafeFileHandle directory;
    internal string Path { get; }

    internal WindowsInbox(string path)
    {
        Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        if (Path.Length < 3 || !char.IsAsciiLetter(Path[0]) || Path[1] != ':' || Path[2] != '\\')
            throw new IOException("接收目录须位于本地 NTFS 卷。");
        directory = CreateFileW(LongPath(Path), DirectoryAccess, 3, IntPtr.Zero, 3, 0x02000000 | OpenReparsePoint, IntPtr.Zero);
        try
        {
            if (directory.IsInvalid) throw Win32Failure("无法打开接收目录");
            var actual = new StringBuilder(32768);
            var characters = GetFinalPathNameByHandleW(directory, actual, (uint)actual.Capacity, 0);
            if (characters == 0 || characters >= actual.Capacity ||
                !string.Equals(actual.ToString(), @"\\?\" + Path, StringComparison.OrdinalIgnoreCase) ||
                !GetFileInformationByHandle(directory, out var info) || (info.Attributes & (ReparsePoint | 0x10)) != 0x10)
                throw new IOException("接收目录解析结果与本地配置不符。");
            var format = new StringBuilder(32);
            if (!GetVolumeInformationByHandleW(directory, null, 0, out _, out _, out _, format, (uint)format.Capacity) ||
                !string.Equals(format.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("当前文件接收模块要求 NTFS 目标卷。");
        }
        catch { directory.Dispose(); throw; }
    }

    internal FileStream OpenPartial(FileOffer offer, byte[] peer)
    {
        offer.Validate();
        var key = TransferKey(offer, peer);
        var name = StagePrefix + key + PartExtension;
        lock (StagingGate)
        {
            var count = Prune(StagePrefix, PartExtension, name);
            var part = OpenChild(name, 0x00110083, 0, 1, permitMissing: true);
            try
            {
                var used = part is null ? 0 : FileLength(RequireOrdinaryFile(part));
                if (new DriveInfo(System.IO.Path.GetPathRoot(Path)!).AvailableFreeSpace < Math.Max(0, offer.Length - used))
                    throw new IOException("目标卷剩余空间不足。");
                if (part is null)
                {
                    if (count >= 256)
                        throw new IOException("接收目录的续传暂存已满，请释放空间或使用另一个接收目录。");
                    part = OpenChild(name, 0x00110083, 0, 2)!;
                    RequireOrdinaryFile(part);
                }
                using var existingMark = offer.ZoneId == 0
                    ? OpenChild(name + ":Zone.Identifier", 0x00100081, 7, 1, permitMissing: true) : null;
                if (existingMark is not null) throw new IOException("暂存文件包含意外的 Windows 来源标记。");
                return new FileStream(part, FileAccess.ReadWrite, 0, isAsync: false);
            }
            catch { part?.Dispose(); throw; }
        }
    }

    private static string TransferKey(FileOffer offer, byte[] peer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (peer.Length != SHA256.HashSizeInBytes) throw new ArgumentException("Invalid device fingerprint.", nameof(peer));
        hash.AppendData(peer);
        hash.AppendData(offer.Digest);
        hash.AppendData([offer.ZoneId]);
        hash.AppendData(Encoding.UTF8.GetBytes(offer.Name));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal async Task<string?> AcknowledgeIfPresentAsync(Stream connection, FileOffer offer, byte[] peer, CancellationToken token)
    {
        offer.Validate();
        if (offer.Name.Contains('/')) return null;
        var intent = ReadIntent(TransferKey(offer, peer));
        if (intent is { } previous)
        {
            var candidate = CandidateName(offer.Name, previous.Candidate);
            if (await VerifyAsync(candidate, previous).ConfigureAwait(false)) return candidate;
        }
        return await VerifyAsync(offer.Name, null).ConfigureAwait(false) ? offer.Name : null;

        async Task<bool> VerifyAsync(string name, CommitIntent? expected)
        {
            SafeFileHandle? handle;
            try { handle = OpenChild(name, 0x00100081, 1, 1, permitMissing: true); }
            catch (IOException error) when (OperatingError(error) is 5 or 32 or 267) { return false; }
            using (handle)
            {
                if (handle is null || !IsOrdinaryFile(handle, out var info) || FileLength(info) != offer.Length ||
                    (expected is { } saved && !saved.Matches(info))) return false;
                await using var file = new FileStream(handle, FileAccess.Read, 0, isAsync: false);
                using var marker = OpenChild(name + ":Zone.Identifier", 0x00100081, 1, 1, permitMissing: true);
                if (!await HasSameZoneAsync(marker, offer.ZoneId, token).ConfigureAwait(false) ||
                    !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(file, token).ConfigureAwait(false), offer.Digest))
                    return false;
                await BlockTransfer.AcknowledgeExistingAsync(connection, offer, token).ConfigureAwait(false);
                return true;
            }
        }
    }

    private static async Task<bool> HasSameZoneAsync(SafeFileHandle? handle, byte zone, CancellationToken token)
    {
        if (handle is null || zone == 0) return handle is null && zone == 0;
        var expected = ZoneMarker(zone);
        await using var stream = new FileStream(handle, FileAccess.Read, 0, isAsync: false);
        if (stream.Length != expected.Length) return false;
        var bytes = new byte[expected.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(bytes, expected);
    }

    private static byte[] ZoneMarker(byte zone) => zone == 3 ? "[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray() :
        "[ZoneTransfer]\r\nZoneId=4\r\n"u8.ToArray();

    private static int OperatingError(IOException error) => (error.InnerException as Win32Exception)?.NativeErrorCode ?? 0;

    private static bool IsOrdinaryFile(SafeFileHandle handle, out FileInfo info) =>
        GetFileInformationByHandle(handle, out info) && (info.Attributes & (ReparsePoint | 0x10)) == 0 && info.Links == 1;

    private static FileInfo RequireOrdinaryFile(SafeFileHandle handle) => IsOrdinaryFile(handle, out var info)
        ? info : throw new IOException("接收暂存必须是单链接普通文件。");

    private static long FileLength(FileInfo info) => ((long)info.SizeHigh << 32) | info.SizeLow;

    private int Prune(string prefix, string extension, string keep)
    {
        var count = 0;
        var expiry = DateTime.UtcNow.Subtract(Retention).ToFileTimeUtc();
        foreach (var entry in new DirectoryInfo(LongPath(Path)).EnumerateFileSystemInfos(prefix + "*" + extension))
        {
            var name = entry.Name;
            if (name.Length != prefix.Length + 64 + extension.Length ||
                name.AsSpan(prefix.Length, 64).IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0 ||
                !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.Equals(keep, StringComparison.OrdinalIgnoreCase) && entry.LastWriteTimeUtc.ToFileTimeUtc() < expiry)
            {
                try
                {
                    using var handle = OpenChild(name, 0x00110080, 0, 1, permitMissing: true);
                    if (handle is null) continue;
                    if (IsOrdinaryFile(handle, out var info) &&
                        (((long)info.Written.dwHighDateTime << 32) | (uint)info.Written.dwLowDateTime) < expiry &&
                        NtSetInformationFile(handle, out _, [1], 1, 13) >= 0) continue;
                }
                catch (IOException error) when (OperatingError(error) is 5 or 32 or 267) { }
            }
            count++;
        }
        return count;
    }

    private SafeFileHandle? OpenChild(string name, uint access, uint share, uint disposition, bool permitMissing = false)
    {
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            var bytes = checked((ushort)(name.Length * sizeof(char)));
            Marshal.StructureToPtr(new UnicodeString { Length = bytes, Capacity = checked((ushort)(bytes + 2)), Buffer = text }, unicode, false);
            var attrs = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), Root = directory.DangerousGetHandle(),
                Name = unicode, Attributes = 0x40
            };
            var status = NtCreateFile(out var partial, access, ref attrs, out _, IntPtr.Zero,
                0x80, share, disposition, OpenReparsePoint | 0x40 | 0x20, IntPtr.Zero, 0);
            if (status < 0)
            {
                partial?.Dispose();
                if (permitMissing && status is unchecked((int)0xc0000034) or unchecked((int)0xc000000f)) return null;
                throw new IOException("无法独占打开接收暂存文件。", new Win32Exception((int)RtlNtStatusToDosError(status)));
            }
            return partial;
        }
        finally { Marshal.FreeHGlobal(unicode); Marshal.FreeHGlobal(text); }
    }

    internal string ResolveRootFolder(string rootName, Dictionary<string, string> batchRootMap)
    {
        if (batchRootMap.TryGetValue(rootName, out var existing)) return existing;
        for (var i = 0; i < CandidateLimit; i++)
        {
            var candidate = i == 0 ? rootName : $"{rootName} ({i})";
            if (!IsOccupied(candidate))
            {
                batchRootMap[rootName] = candidate;
                return candidate;
            }
        }
        throw new IOException("同名目录过多，无法为本批次分配独立目录。");
    }

    internal string EnsureDirectory(string relativePath, Dictionary<string, string>? batchRootMap = null)
    {
        var segments = relativePath.Split('/');
        if (segments.Length > 32 || segments.Any(s => !IsComponent(s)))
            throw new InvalidDataException("目录路径包含非法片段。");
        if (batchRootMap is not null)
            segments[0] = ResolveRootFolder(segments[0], batchRootMap);
        using var created = OpenDirectoryHandle(segments);
        return System.IO.Path.Combine([Path, .. segments]);
    }

    private static bool IsComponent(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
        !name.EndsWith('.') && !name.EndsWith(' ') && name.IndexOfAny(['/', '\\', ':', '\0']) < 0;

    // Keep every ancestor open without delete sharing through the final rename.
    private sealed class DirectoryChain : IDisposable
    {
        internal readonly List<SafeFileHandle> Handles = [];
        internal SafeFileHandle Leaf => Handles[^1];
        public void Dispose()
        {
            for (var i = Handles.Count - 1; i >= 0; --i) Handles[i].Dispose();
        }
    }

    private DirectoryChain OpenDirectoryHandle(string[] segments)
    {
        var chain = new DirectoryChain();
        try
        {
            var current = directory;
            foreach (var seg in segments)
            {
                if (!IsComponent(seg))
                    throw new InvalidDataException("目录路径包含非法片段。");
                current = OpenOrCreateSubDirectory(current, seg);
                chain.Handles.Add(current);
            }
            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenOrCreateSubDirectory(SafeFileHandle parent, string name)
    {
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var added = false;
        try
        {
            parent.DangerousAddRef(ref added);
            var bytes = checked((ushort)(name.Length * sizeof(char)));
            Marshal.StructureToPtr(new UnicodeString { Length = bytes, Capacity = checked((ushort)(bytes + 2)), Buffer = text }, unicode, false);
            var attrs = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), Root = parent.DangerousGetHandle(),
                Name = unicode, Attributes = 0x40
            };
            var status = NtCreateFile(out var child, DirectoryAccess, ref attrs, out _, IntPtr.Zero,
                0x10, 3, 3, OpenReparsePoint | 0x01 | 0x20, IntPtr.Zero, 0);
            if (status < 0)
            {
                child?.Dispose();
                throw new IOException("无法打开或创建目标子目录。", new Win32Exception((int)RtlNtStatusToDosError(status)));
            }
            if (!GetFileInformationByHandle(child, out var info) || (info.Attributes & (ReparsePoint | 0x10)) != 0x10)
            {
                child.Dispose();
                throw new IOException("目标路径包含不支持的重解析点。");
            }
            return child;
        }
        finally
        {
            if (added) parent.DangerousRelease();
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(text);
        }
    }

    internal string Commit(FileStream partial, FileOffer offer, byte[] peer, Dictionary<string, string>? batchRootMap = null)
    {
        offer.Validate();
        var key = TransferKey(offer, peer);
        var info = RequireOrdinaryFile(partial.SafeFileHandle);
        if (offer.ZoneId != 0)
        {
            using var handle = OpenChild(StagePrefix + key + PartExtension + ":Zone.Identifier", 0x00100082, 7, 3)!;
            RequireOrdinaryFile(handle);
            using var zone = new FileStream(handle, FileAccess.Write, 0, isAsync: false);
            zone.SetLength(0);
            zone.Write(ZoneMarker(offer.ZoneId));
            zone.Flush(flushToDisk: true);
        }

        // Nested relative path inside a copied folder (e.g. "MyFolder/Sub/doc.txt").
        // Resolve a single leaf relative to the verified directory, including on long paths.
        if (offer.Name.Contains('/'))
        {
            var segments = offer.Name.Split('/');
            var rootMapped = batchRootMap is not null ? ResolveRootFolder(segments[0], batchRootMap) : segments[0];
            segments[0] = rootMapped;
            var parentSegments = segments[..^1];
            var parentFull = System.IO.Path.Combine([Path, .. parentSegments]);
            using var parents = OpenDirectoryHandle(parentSegments);
            var parentHandle = parents.Leaf;
            var actualParent = new StringBuilder(32768);
            var actualLen = GetFinalPathNameByHandleW(parentHandle, actualParent, (uint)actualParent.Capacity, 0);
            if (actualLen == 0 || actualLen >= actualParent.Capacity ||
                !string.Equals(actualParent.ToString(), LongPath(parentFull), StringComparison.OrdinalIgnoreCase))
                throw new IOException("目标子目录解析结果与收件目录不符。");
            var fileName = segments[^1];
            for (var idx = 0; idx < CandidateLimit; idx++)
            {
                var candName = CandidateName(fileName, idx);
                var candFull = System.IO.Path.Combine(parentFull, candName);
                if (IsOccupiedPath(candFull)) continue;
                var status = Rename(partial.SafeFileHandle, candName, parentHandle);
                if (status >= 0)
                    return string.Join('\\', parentSegments) + "\\" + candName;
                var winErr = (int)RtlNtStatusToDosError(status);
                if (winErr is not (80 or 183) && !(winErr is 5 or 32 && IsOccupiedPath(candFull)))
                    throw new IOException("无法排他提交文件夹内的文件，暂存文件已保留。", new Win32Exception(winErr));
            }
            throw new IOException("目标子目录中同名文件过多。");
        }

        using var journal = OpenIntent(key);
        for (var index = 0; index < CandidateLimit; index++)
        {
            var candidate = CandidateName(offer.Name, index);
            if (IsOccupied(candidate)) continue;
            var intent = new CommitIntent(index, info.Volume, info.IndexHigh, info.IndexLow, CreatedAt(info));
            intent.Write(journal);
            var status = Rename(partial.SafeFileHandle, candidate);
            if (status >= 0) return candidate;
            var reason = RtlNtStatusToDosError(status);
            if (reason is not (80 or 183) && !(reason is 5 or 32 && IsOccupied(candidate)))
                throw new IOException("无法排他提交文件，暂存文件已保留。", new Win32Exception((int)reason));
        }
        throw new IOException("同名文件过多，暂存文件已保留。");
    }

    private FileStream OpenIntent(string key)
    {
        var name = IntentPrefix + key + IntentExtension;
        lock (StagingGate)
        {
            var count = Prune(IntentPrefix, IntentExtension, name);
            var handle = OpenChild(name, 0x00100083, 0, 1, permitMissing: true);
            if (handle is null)
            {
                if (count >= 256) throw new IOException("接收目录的近期提交记录已满。");
                handle = OpenChild(name, 0x00100083, 0, 2)!;
            }
            try
            {
                RequireOrdinaryFile(handle);
                return new FileStream(handle, FileAccess.ReadWrite, 0, isAsync: false);
            }
            catch { handle.Dispose(); throw; }
        }
    }

    private CommitIntent? ReadIntent(string key)
    {
        using var handle = OpenChild(IntentPrefix + key + IntentExtension, 0x00100081, 1, 1, permitMissing: true);
        if (handle is null) return null;
        RequireOrdinaryFile(handle);
        using var file = new FileStream(handle, FileAccess.Read, 0, isAsync: false);
        return CommitIntent.Read(file);
    }

    private bool IsOccupied(string name) => IsOccupiedPath(System.IO.Path.Combine(Path, name));

    private static bool IsOccupiedPath(string fullPath)
    {
        try { return File.GetAttributes(LongPath(fullPath)) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static string LongPath(string fullPath) =>
        fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? fullPath : @"\\?\" + fullPath;

    private static string CandidateName(string original, int index) => index == 0 ? original :
        System.IO.Path.GetFileNameWithoutExtension(original) + $" ({index})" + System.IO.Path.GetExtension(original);

    private static long CreatedAt(FileInfo info) => ((long)info.Created.dwHighDateTime << 32) | (uint)info.Created.dwLowDateTime;

    private readonly record struct CommitIntent(int Candidate, uint Volume, uint High, uint Low, long Created)
    {
        private const int Size = 24;

        internal bool Matches(FileInfo info) =>
            Volume == info.Volume && High == info.IndexHigh && Low == info.IndexLow && Created == CreatedAt(info);

        internal void Write(FileStream file)
        {
            Span<byte> data = stackalloc byte[Size + SHA256.HashSizeInBytes];
            BitConverter.TryWriteBytes(data, Candidate);
            BitConverter.TryWriteBytes(data[4..], Volume);
            BitConverter.TryWriteBytes(data[8..], High);
            BitConverter.TryWriteBytes(data[12..], Low);
            BitConverter.TryWriteBytes(data[16..], Created);
            SHA256.HashData(data[..Size], data[Size..]);
            file.Position = 0;
            file.Write(data);
            file.SetLength(data.Length);
            file.Flush(flushToDisk: true);
        }

        internal static CommitIntent? Read(FileStream file)
        {
            Span<byte> data = stackalloc byte[Size + SHA256.HashSizeInBytes];
            if (file.Length != data.Length) return null;
            file.ReadExactly(data);
            if (!SHA256.HashData(data[..Size]).AsSpan().SequenceEqual(data[Size..])) return null;
            var index = BitConverter.ToInt32(data);
            if (index is < 0 or >= CandidateLimit) return null;
            return new CommitIntent(index, BitConverter.ToUInt32(data[4..]), BitConverter.ToUInt32(data[8..]),
                BitConverter.ToUInt32(data[12..]), BitConverter.ToInt64(data[16..]));
        }
    }

    private static int Rename(SafeFileHandle source, string targetName, SafeFileHandle? parent = null)
    {
        if (!IsComponent(targetName)) throw new InvalidDataException("无效的目标文件名。");
        var name = Encoding.Unicode.GetBytes(targetName);
        var lengthOffset = 2 * IntPtr.Size;
        var buffer = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
        BitConverter.GetBytes(name.Length).CopyTo(buffer, lengthOffset);
        name.CopyTo(buffer, lengthOffset + sizeof(int));
        var held = false;
        try
        {
            if (parent is not null)
            {
                parent.DangerousAddRef(ref held);
                var handle = parent.DangerousGetHandle();
                MemoryMarshal.Write(buffer.AsSpan(IntPtr.Size), in handle);
            }
            return NtSetInformationFile(source, out _, buffer, (uint)buffer.Length, 10);
        }
        finally { if (held) parent!.DangerousRelease(); }
    }

    public void Dispose() => directory.Dispose();
    private static IOException Win32Failure(string message) => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { internal ushort Length, Capacity; internal IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal int Length;
        internal IntPtr Root, Name;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { internal IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        out IoStatus io, IntPtr size, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatus io, byte[] value, uint length, int kind);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder? volume, uint volumeLength,
        out uint serial, out uint maximumName, out uint flags, StringBuilder format, uint formatLength);
}
