using System.Runtime.InteropServices;
using FuFuCode.Core.Plugins;

namespace FuFuCode.Fufu.Integration.ComputerUse;

public readonly record struct MousePacket(int X, int Y, uint Data, uint Flags);
public interface IAbsoluteMouseTransport
{
    ScreenArea VirtualDesktop { get; }
    bool Send(IReadOnlyList<MousePacket> packets);
}

/// <summary>Never delegates mouse movement/clicks to the external relative-Move implementation.</summary>
public sealed class AbsoluteComputerInput(IAbsoluteMouseTransport transport, IComputerInput keyboard) : IComputerInput
{
    public const uint AbsoluteMoveFlags = 0x0001 | 0x4000 | 0x8000; // MOVE | VIRTUALDESK | ABSOLUTE
    private MousePacket MovePacket(int x,int y)
    {
        var point = ComputerUseCoordinates.NormalizeAbsolute(new(x,y),transport.VirtualDesktop);
        return new(point.X,point.Y,0,AbsoluteMoveFlags);
    }
    public bool Move(int x,int y) => transport.Send([MovePacket(x,y)]);
    public bool Click(int x,int y,MouseButton button)
    {
        var (down,up) = button switch { MouseButton.Left => (2u,4u),MouseButton.Right => (8u,16u),MouseButton.Middle => (32u,64u),_ => throw new ArgumentOutOfRangeException(nameof(button)) };
        return transport.Send([MovePacket(x,y),new(0,0,0,down),new(0,0,0,up)]);
    }
    public bool DoubleClick(int x,int y) => transport.Send([MovePacket(x,y),new(0,0,0,2),new(0,0,0,4),new(0,0,0,2),new(0,0,0,4)]);
    public bool Scroll(int delta) => transport.Send([new(0,0,unchecked((uint)delta),0x0800)]);
    public bool TypeText(string text) => keyboard.TypeText(text);
    public bool PressKey(string key) => keyboard.PressKey(key);
    public bool Hotkey(IReadOnlyList<string> keys) => keyboard.Hotkey(keys);
}

/// <summary>Native input transport. Constructing does not inject input; tests use a fake transport.</summary>
public sealed class Win32AbsoluteMouseTransport : IAbsoluteMouseTransport
{
    public ScreenArea VirtualDesktop => new(GetSystemMetrics(76),GetSystemMetrics(77),GetSystemMetrics(78),GetSystemMetrics(79));
    public bool Send(IReadOnlyList<MousePacket> packets)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var inputs = packets.Select(p => new Input { Type = 0, Mouse = new MouseInput { X=p.X,Y=p.Y,Data=p.Data,Flags=p.Flags } }).ToArray();
        var count = SendInput((uint)inputs.Length,inputs,Marshal.SizeOf<Input>());
        if (count == inputs.Length) return true;
        // SendInput can partially insert an array. Always release all mouse buttons on failure.
        var release = new[] {new Input { Type=0, Mouse=new MouseInput {Flags=4|16|64} }};
        SendInput(1,release,Marshal.SizeOf<Input>());
        return false;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    { public int X,Y; public uint Data,Flags,Time; public UIntPtr ExtraInfo; }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll",SetLastError=true)] private static extern uint SendInput(uint count,Input[] inputs,int size);
}
