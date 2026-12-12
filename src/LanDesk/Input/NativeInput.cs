using System.Runtime.InteropServices;

namespace LanDesk;

internal enum InputKind { Edge = 1, Motion, Button, Wheel, Key, Returned, Applied }

[StructLayout(LayoutKind.Sequential)]
internal record struct InputEvent(InputKind Kind, int A, int B, int C, ulong Sequence, long Captured);
