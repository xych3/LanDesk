using System.Runtime.InteropServices;

namespace LanDesk;

internal enum InputKind { Edge = 1, Motion, Button, Wheel, Key, Returned, Applied }

[StructLayout(LayoutKind.Sequential)]
internal record struct InputEvent(InputKind Kind, int A, int B, int C, ulong Sequence, long Captured);

internal sealed class NativeInput : IDisposable
{
    internal NativeInput(bool host, bool right)
    {
        if (Start(host ? 1 : 0, right ? 1 : 0) != 1)
        {
            Stop();
            throw new InvalidOperationException("原生输入组件启动失败。请在本机已解锁的交互桌面运行。");
        }
    }

    internal bool Wait(uint milliseconds = 20) => WaitNative(milliseconds) == 1;
    internal bool TryRead(out InputEvent value) => Next(out value) == 1;
    internal int TakeFault(out long tick) => Fault(out tick);
    internal bool TryActivate(int y) => Activate(y) == 1;
    internal bool TryRenew() => Renew() == 1;
    internal bool CanPrepare() => Prepare() == 1;
    internal bool IsActive => Active() == 1;
    internal bool HotkeyAvailable => Hotkey() == 1;
    internal bool Release(int y = -1) => End(y) == 1;
    internal bool AcceptInjection(in InputEvent input) => Inject(input) >= 0;
    public void Dispose() => Stop();

    private const string Library = "LanDeskInput";
    [DllImport(Library, EntryPoint = "ld_start", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Start(int host, int right);
    [DllImport(Library, EntryPoint = "ld_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Stop();
    [DllImport(Library, EntryPoint = "ld_wait", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WaitNative(uint milliseconds);
    [DllImport(Library, EntryPoint = "ld_next", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Next(out InputEvent value);
    [DllImport(Library, EntryPoint = "ld_fault", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Fault(out long tick);
    [DllImport(Library, EntryPoint = "ld_activate", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Activate(int y);
    [DllImport(Library, EntryPoint = "ld_renew", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Renew();
    [DllImport(Library, EntryPoint = "ld_prepare", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare();
    [DllImport(Library, EntryPoint = "ld_is_active", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Active();
    [DllImport(Library, EntryPoint = "ld_hotkey_available", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Hotkey();
    [DllImport(Library, EntryPoint = "ld_release", CallingConvention = CallingConvention.Cdecl)]
    private static extern int End(int y);
    [DllImport(Library, EntryPoint = "ld_inject", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Inject(in InputEvent value);
}
