using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LiuLian.ToolBox.Desktop;

internal sealed class IdleInputMonitor : NativeWindow, IDisposable
{
    private const int WmInput = 0x00FF;
    private const int WmInputDeviceChange = 0x00FE;
    private const int DeviceRemoval = 2;
    private const uint Remove = 0x0001;
    private const uint InputSink = 0x0100;
    private const uint DeviceNotify = 0x2000;
    private const uint ReadHeader = 0x10000005;
    private const uint ReadInput = 0x10000003;
    private const uint Mouse = 0;
    private const uint Keyboard = 1;
    private const ushort MoveAbsolute = 0x0001;
    private const ushort VirtualDesktop = 0x0002;
    private const ushort AttributesChanged = 0x0004;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<RawInputHeader>();
    private static readonly uint MouseInputSize = (uint)Marshal.SizeOf<RawMouseInput>();
    private static readonly uint DeviceSize = (uint)Marshal.SizeOf<RawInputDevice>();

    private Action<bool>? activity;
    private Dictionary<nint, (int X, int Y, bool Virtual)>? absolutePositions;

    // The message-only window receives input on the creating UI thread, independent of the form.
    public IdleInputMonitor(Action<bool> activity)
    {
        this.activity = activity;
        CreateHandle(new CreateParams { Parent = new nint(-3) }); // HWND_MESSAGE
        if (RegisterDevices(InputSink | DeviceNotify, InputSink, Handle)) return;

        var error = new Win32Exception();
        RegisterDevices(Remove, Remove, 0);
        DestroyHandle();
        throw error;
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        activity = null;
        RegisterDevices(Remove, Remove, 0);
        DestroyHandle();
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmInput)
        {
            var mouseMoved = ReadActivity(message.LParam);
            base.WndProc(ref message); // DefWindowProc performs foreground raw input cleanup.
            if (mouseMoved is bool isMouse) activity?.Invoke(isMouse);
            return;
        }

        if (message.Msg == WmInputDeviceChange && message.WParam == DeviceRemoval)
            absolutePositions?.Remove(message.LParam);
        base.WndProc(ref message);
    }

    private bool? ReadActivity(nint input)
    {
        // Only read the header for keyboard input; never retrieve key data.
        var size = HeaderSize;
        if (GetRawInputData(input, ReadHeader, out RawInputHeader header, ref size, HeaderSize) != HeaderSize)
            return null;
        if (header.Type == Keyboard) return false;
        if (header.Type != Mouse) return null;

        size = MouseInputSize;
        if (GetRawInputData(input, ReadInput, out RawMouseInput data, ref size, HeaderSize) != MouseInputSize)
            return null;
        var mouse = data.Mouse;
        if ((mouse.Flags & MoveAbsolute) == 0)
            return mouse.X != 0 || mouse.Y != 0 ? true : null;

        // An absolute device can resend its last position on button or wheel input.
        var position = (mouse.X, mouse.Y, (mouse.Flags & VirtualDesktop) != 0);
        absolutePositions ??= new();
        var knownDevice = absolutePositions.TryGetValue(header.Device, out var previous);
        if (knownDevice && position == previous) return null;
        absolutePositions[header.Device] = position;
        return knownDevice || (mouse.ButtonFlags == 0 && (mouse.Flags & AttributesChanged) == 0) ? true : null;
    }

    private static bool RegisterDevices(uint mouseFlags, uint keyboardFlags, nint target)
    {
        var devices = new RawInputDevices
        {
            Mouse = new RawInputDevice(0x02, mouseFlags, target),
            Keyboard = new RawInputDevice(0x06, keyboardFlags, target)
        };
        return RegisterRawInputDevices(in devices, 2, DeviceSize);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice(ushort usage, uint flags, nint target)
    {
        public ushort UsagePage = 0x01; // Generic desktop controls
        public ushort Usage = usage;
        public uint Flags = flags;
        public nint Target = target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevices
    {
        public RawInputDevice Mouse, Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type, Size;
        public nint Device, WParam;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(12)] public int X;
        [FieldOffset(16)] public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouseInput
    {
        public RawInputHeader Header;
        public RawMouse Mouse;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(in RawInputDevices devices, uint count, uint deviceSize);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetRawInputData(nint input, uint command, out RawInputHeader data, ref uint size, uint headerSize);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetRawInputData(nint input, uint command, out RawMouseInput data, ref uint size, uint headerSize);
}
