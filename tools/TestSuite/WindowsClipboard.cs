using System.Security.Principal;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using LanDesk;

internal static partial class TestSuiteProgram
{
    // Must be called in a fresh process, before WinForms/OLE starts. A desktop alone
    // shares the interactive clipboard: create an entirely separate window station.
    [DllImport("user32", SetLastError=true, CharSet=CharSet.Unicode)]
    private static extern nint CreateWindowStationW(string name, uint flags, uint rights, nint attributes);
    [DllImport("user32", SetLastError=true)]
    private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32")]
    private static extern nint GetProcessWindowStation();
    [DllImport("user32", SetLastError=true, CharSet=CharSet.Unicode)]
    private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint rights, nint attributes);
    [DllImport("user32", SetLastError=true)]
    private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint value);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint handle);

    private static int ClipboardStation()
    {
        var initial = GetProcessWindowStation();
        var name = "LanDeskTests" + Guid.NewGuid().ToString("N");
        using var user = WindowsIdentity.GetCurrent();
        var canName = new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        var station = CreateWindowStationW(canName ? name : string.Empty, 1, 0x02000000, 0);
        if (station == 0)
        {
            Console.Error.WriteLine($"Cannot create a private window station ({Marshal.GetLastWin32Error()}). Run this isolated test in a dedicated Windows test session.");
            return 2;
        }
        if (station == initial || !SetProcessWindowStation(station) ||
            GetProcessWindowStation() != station)
            throw new InvalidOperationException($"Cannot isolate Win32 clipboard: {Marshal.GetLastWin32Error()}");
        var desktop = CreateDesktopW(name, 0, 0, 0, 0x02000000, 0);
        if (desktop == 0) throw new InvalidOperationException($"CreateDesktop: {Marshal.GetLastWin32Error()}");
        var executable = Environment.ProcessPath!;
        var dll = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $" \"{typeof(TestSuiteProgram).Assembly.Location}\"" : "";
        var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = ObjectName(station) + "\\" + name };
        if (!CreateProcessW(executable, $"\"{executable}\"{dll} --private-clipboard {name}", 0, 0, true, 0, 0, null, ref start, out var info))
            throw new InvalidOperationException($"Private child: {Marshal.GetLastWin32Error()}");
        try
        {
            if (WaitForSingleObject(info.Process, 15000) != 0 || !GetExitCodeProcess(info.Process, out int exit))
                throw new TimeoutException("Clipboard test did not finish");
            return exit;
        }
        finally { CloseHandle(info.Thread); CloseHandle(info.Process); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, Count;
        public nint Values, In, Out, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint Process, Thread; public int Id, ThreadId; }
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool CreateProcessW(string app, string args, nint proc, nint thread, bool inherit,
        int flags, nint environment, string? cwd, ref StartupInfo startup, out ProcessInfo info);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(nint process, out int exit);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet=CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint obj, int index, StringBuilder text, int length, out int needed);

    private static string ObjectName(nint obj)
    {
        var buffer = new StringBuilder(256);
        if (!GetUserObjectInformationW(obj, 2, buffer, 512, out _)) throw new InvalidOperationException("Object name unavailable");
        return buffer.ToString();
    }

    private static int RunClipboardOnDesktop(string name)
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        Assert(name.StartsWith("LanDeskTests", StringComparison.Ordinal) && ObjectName(desktop) == name &&
            !ObjectName(GetProcessWindowStation()).Equals("WinSta0", StringComparison.OrdinalIgnoreCase),
            "Refusing to touch an interactive clipboard");
        using var owner = new Form();
        var window = owner.Handle;
        var folder = Directory.CreateTempSubdirectory("ld-shell-").FullName;
        try
        {
            RunSync("Win32 external OLE, Unicode, stale receive protection and echo prevention", () =>
            {
                const string sample = "test 🔬 中文\r\nnext";
                Clipboard.SetText(sample);
                var captured = ClipboardFiles.ReadForSync(ClipboardChannels.All);
                Assert(captured?.Text == sample && Clipboard.GetText() == sample, "external Unicode was altered");
                Clipboard.SetText("updated");
                Assert(!ClipboardFiles.TryPublishText("obsolete", captured!.Stamp) && Clipboard.GetText() == "updated",
                    "an older receive overwrote a new local copy");
                Assert(ClipboardFiles.TryPublishText(sample, ClipboardFiles.Current), "publish failed");
                Assert(Clipboard.GetText() == sample && ClipboardFiles.ReadForSync(ClipboardChannels.All)?.Text is null,
                    "another Windows app cannot paste text or LanDesk echoed it");
            });
            RunSync("Win32 protected data, opt-in values, cut versus copy, multi-selection", () =>
            {
                var files = new[] { Path.Combine(folder, "中文&A.docx"), Path.Combine(folder, "slides.pptx") };
                foreach (var file in files) File.WriteAllText(file, "payload");
                void SetFormats(string flag, int value)
                {
                    Assert(OpenClipboard(window), "open clipboard");
                    try
                    {
                        Assert(EmptyClipboard(), "empty private clipboard");
                        WriteFormat(15, ClipboardFiles.EncodeFileList(files)!);
                        WriteFormat(RegisterClipboardFormatW(flag), BitConverter.GetBytes(value));
                    }
                    finally { CloseClipboard(); }
                }
                foreach (var flag in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard",
                    "ExcludeClipboardContentFromMonitorProcessing", "Preferred DropEffect" })
                {
                    SetFormats(flag, flag == "Preferred DropEffect" ? 2 : 0);
                    Assert(ClipboardFiles.ReadForSync(ClipboardChannels.All)?.Files == null, "private item/cut leaked");
                    Assert(Clipboard.GetFileDropList().Cast<string>().SequenceEqual(files), "source application lost its files");
                    SetFormats(flag, 1);
                    Assert((ClipboardFiles.ReadForSync(ClipboardChannels.All)?.Files is not null) ==
                        (flag != "ExcludeClipboardContentFromMonitorProcessing"), "unexpected opt-in semantics");
                }
                Assert(ClipboardFiles.TryPublish(files, ClipboardFiles.Current), "HDROP publish");
                Assert(Clipboard.GetFileDropList().Cast<string>().SequenceEqual(files), "published HDROP data lost");
                Assert(ClipboardFiles.ReadForSync(ClipboardChannels.All)?.Files == null, "file echo");
                Assert(!ClipboardFiles.TryPublish([Path.Combine(folder, new string('a',260))], ClipboardFiles.Current) &&
                    Clipboard.GetFileDropList().Count == 2, "invalid target cleared existing content");
            });
            RunSync("Windows screenshot DIB to PNG and external image paste", () =>
            {
                using var bmp = new Bitmap(120, 64);
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.SteelBlue);
                Clipboard.SetImage(bmp);
                var snapshot = ClipboardFiles.ReadForSync(ClipboardChannels.All);
                Assert(snapshot?.ImagePng is not null, "external screenshot unreadable");
                Assert(ClipboardFiles.TryPublishImage(snapshot!.ImagePng!, snapshot.Stamp), "PNG publication failed");
                using var pasted = Clipboard.GetImage();
                Assert(pasted is Bitmap result && result.Width == 120 && result.Height == 64 &&
                    result.GetPixel(3, 3).ToArgb() == Color.SteelBlue.ToArgb(), "DIB pixel mismatch");
                Assert(ClipboardFiles.ReadForSync(ClipboardChannels.All)?.ImagePng is null, "image echoed");
            });
            RunSync("Delayed Win32 provider: retry unavailable data without a second copy", () =>
            {
                using var source = new DelayedTextOwner();
                source.Advertise();
                var sample = ClipboardFiles.ReadForSync(ClipboardChannels.All);
                Assert(sample?.Text == DelayedTextOwner.Content && source.Requests >= 2,
                    $"delayed copy was consumed before data was available, requests={source.Requests}");
                Assert(Clipboard.GetText() == DelayedTextOwner.Content, "external paste after delayed rendering");
                source.Advertise(neverReady: true);
                var unavailable = ClipboardFiles.ReadForSync(ClipboardChannels.All);
                Assert(unavailable is { Text: null, Message: not null } && source.Requests is >= 1 and <= 3,
                    "a permanently unavailable format must have a bounded retry policy");
                source.Advertise(protect: true);
                Assert(ClipboardFiles.ReadForSync(ClipboardChannels.All)?.Text is null && source.Requests == 0,
                    "tried to materialize excluded content");
                Clipboard.SetText("newer copy");
                Assert(ClipboardFiles.ReadForSync(ClipboardChannels.All)?.Text == "newer copy", "newer copy lost");
            });
            RunSync("Competing clipboard owner, bounded retry and handback to other software", () =>
            {
                Clipboard.SetText("before");
                var stamp = ClipboardFiles.Current;
                using var locked = new ManualResetEventSlim();
                var other = new Thread(() =>
                {
                    if (!SetThreadDesktop(desktop) || !OpenClipboard(0)) return;
                    try { locked.Set(); Thread.Sleep(95); }
                    finally { CloseClipboard(); }
                });
                other.Start();
                Assert(locked.Wait(2000), "other desktop client did not acquire clipboard");
                Assert(ClipboardFiles.TryPublishText("retry", stamp), "short contention lost the receive");
                other.Join();
                Assert(Clipboard.GetText() == "retry", "competing owner retry corruption");
                Clipboard.SetText("outside");
                Assert(Clipboard.GetText() == "outside", "clipboard remained locked");
            });
        }
        finally { TryDeleteDir(folder); }
        return failed == 0 ? 0 : 1;
    }

    // Simulate an external application which cannot service its first WM_RENDERFORMAT.
    private sealed class DelayedTextOwner : Form
    {
        internal const string Content = "ready on the next request";
        internal int Requests { get; private set; }

        private bool never;
        internal void Advertise(bool protect = false, bool neverReady = false)
        {
            Assert(OpenClipboard(Handle), "open delayed clipboard");
            try
            {
                Assert(EmptyClipboard(), "clear delayed clipboard");
                Requests = 0;
                never = neverReady;
                SetClipboardData(13, 0);
                if (protect)
                    WriteFormat(RegisterClipboardFormatW("CanIncludeInClipboardHistory"), BitConverter.GetBytes(0));
            }
            finally { CloseClipboard(); }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0305 && message.WParam == 13) // WM_RENDERFORMAT / CF_UNICODETEXT
            {
                if (++Requests >= 2 && !never) WriteFormat(13, Encoding.Unicode.GetBytes(Content + "\0"));
                return;
            }
            base.WndProc(ref message);
        }
    }

    private static void WriteFormat(uint id, byte[] data)
    {
        var handle = GlobalAlloc(2, (nuint)data.Length);
        var ptr = GlobalLock(handle);
        Assert(ptr != 0, "global clipboard buffer");
        Marshal.Copy(data, 0, ptr, data.Length);
        GlobalUnlock(handle);
        Assert(SetClipboardData(id, handle) != 0, "install format");
    }
}
