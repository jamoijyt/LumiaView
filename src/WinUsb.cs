using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LumiaView;

/// <summary>Finds the phone's projection interface and opens it through the WinUSB driver.</summary>
internal sealed unsafe class UsbPhoneFinder : IPhoneFinder
{
    private static readonly Guid Projection = new("31648E59-6FCB-4D81-9C97-D00999B0459A");

    public bool IsPresent() => Find() != null;

    public IPhoneLink? Open() => Find() is { } f ? new WinUsbLink(f.Path, f.Name) : null;

    public string Hint() => Phones().Count == 0 ? "" :
        "Windows sees the phone, but not its screen projection. Unlock it, unplug it and plug it back in. If that doesn't help, use \"USB report\".";

    private static (string Path, string Name)? Find()
    {
        var guid = Projection;
        IntPtr set = Native.SetupDiGetClassDevs(&guid, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (set == -1) return null;
        try
        {
            var itf = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = sizeof(Native.SP_DEVICE_INTERFACE_DATA) };
            if (!Native.SetupDiEnumDeviceInterfaces(set, null, &guid, 0, &itf)) return null;
            int size = 0;
            var dev = new Native.SP_DEVINFO_DATA { cbSize = sizeof(Native.SP_DEVINFO_DATA) };
            Native.SetupDiGetDeviceInterfaceDetail(set, &itf, null, 0, &size, null);
            if (size < 6) return null;
            var detail = new byte[size];
            fixed (byte* p = detail)
            {
                *(int*)p = 8; // size of the fixed part on 64-bit Windows
                if (!Native.SetupDiGetDeviceInterfaceDetail(set, &itf, p, size, null, &dev)) return null;
                return (new string((char*)(p + 4)), PhoneName(dev.DevInst));
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
    }

    private static string PhoneName(uint node)
    {
        // The projection function's parent is the phone itself; its bus-reported name is e.g. "Lumia 950".
        if (Native.CM_Get_Parent(out uint parent, node, 0) == 0 && Native.NodeString(parent, Native.BusReportedName) is { Length: > 0 } name) return name;
        return Native.NodeString(node, Native.BusReportedName) is { Length: > 0 } own ? own : "Windows phone";
    }

    /// <summary>Describes connected phones and their USB functions, for troubleshooting.</summary>
    public static string Report()
    {
        var text = new StringBuilder();
        text.AppendLine("LumiaView USB report");
        text.AppendLine($"Windows {Environment.OSVersion.Version}");
        text.AppendLine($"Projection interface found: {(Find() is { } f ? $"yes ({f.Name})" : "no")}");
        text.AppendLine();
        var phones = Phones();
        // The last part of an instance ID can be a serial number, so it is left out.
        foreach (var (id, name, driver) in phones)
            text.AppendLine($"{id[..id.LastIndexOf('\\')]}  name=\"{name}\"  driver={(driver.Length > 0 ? driver : "none")}");
        if (phones.Count == 0) text.AppendLine("Windows doesn't see a phone. Try another cable (some only charge) or another USB port.");
        return text.ToString();
    }

    private static List<(string Id, string Name, string Driver)> Phones()
    {
        var all = new List<(string Id, string Name, string Driver)>();
        IntPtr set = Native.SetupDiGetClassDevs(null, "USB", IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES);
        if (set == -1) return all;
        try
        {
            var dev = new Native.SP_DEVINFO_DATA { cbSize = sizeof(Native.SP_DEVINFO_DATA) };
            char* buffer = stackalloc char[512];
            for (int i = 0; Native.SetupDiEnumDeviceInfo(set, i, &dev); i++)
            {
                if (!Native.SetupDiGetDeviceInstanceId(set, &dev, buffer, 512, null)) continue;
                var id = new string(buffer).ToUpperInvariant();
                if (id.Contains("VID_0421") || id.Contains("VID_045E"))
                    all.Add((id, Native.NodeString(dev.DevInst, Native.BusReportedName), Native.NodeString(dev.DevInst, Native.Service)));
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }

        // Microsoft's vendor ID also covers mice, keyboards and Xbox controllers, so go by product name there.
        static string Product(string id) => id.Split('\\')[1].Split("&MI_")[0];
        var phones = all.Where(d => d.Id.Contains("VID_0421") || new[] { "Lumia", "Nokia", "Phone", "RM-" }.Any(n => d.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
            .Select(d => Product(d.Id)).ToHashSet();
        return all.Where(d => phones.Contains(Product(d.Id))).ToList();
    }
}

internal sealed unsafe class WinUsbLink : IPhoneLink
{
    private const string Unexpected = "The phone's projection interface looks different from what was expected.";
    private readonly SafeFileHandle _file;
    private IntPtr _usb;
    private readonly byte _in, _out;
    private const int Queue = 3; // reads in flight; the phone itself keeps up to two frames on the way
    private readonly ManualResetEvent _writeDone = new(false);
    private readonly ManualResetEvent[] _readDone = [.. Enumerable.Range(0, Queue).Select(_ => new ManualResetEvent(false))];
    private readonly byte[][] _buffers = [.. Enumerable.Range(0, Queue).Select(_ => GC.AllocateArray<byte>(Protocol.ReadSize, pinned: true))];
    private NativeOverlapped* _reads, _write;
    private int _oldest, _queued;

    public string Name { get; }
    public WaitHandle ReadDone => _readDone[_oldest];
    /// <summary>512 on USB 2, 1024 on USB 3.</summary>
    public int PacketSize { get; }

    public WinUsbLink(string path, string name)
    {
        Name = name;
        _file = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero); // read+write, shared, overlapped
        if (_file.IsInvalid)
        {
            int e = Marshal.GetLastPInvokeError();
            throw new IOException(e is 5 or 32
                ? "Another program is using the phone. Close Microsoft's Project My Screen app, then press Connect."
                : $"Can't open the phone: {new Win32Exception(e).Message}");
        }
        try
        {
            if (!Native.WinUsb_Initialize(_file, out _usb))
            {
                int e = Marshal.GetLastPInvokeError();
                _usb = IntPtr.Zero;
                throw new IOException($"Can't open the phone: {new Win32Exception(e).Message} If Microsoft's Project My Screen app is open, close it.");
            }
            _reads = (NativeOverlapped*)NativeMemory.AllocZeroed(Queue, (nuint)sizeof(NativeOverlapped));
            _write = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            for (byte i = 0; i < 2; i++)
            {
                if (!Native.WinUsb_QueryPipe(_usb, 0, i, out var pipe) || pipe.Type != 2) throw new IOException(Unexpected);
                if ((pipe.Id & 0x80) != 0) { _in = pipe.Id; PacketSize = pipe.MaxPacket; } else _out = pipe.Id;
            }
            if (_in == 0 || _out == 0) throw new IOException(Unexpected);
            Native.WinUsb_ResetPipe(_usb, _in);
            Native.WinUsb_ResetPipe(_usb, _out);
            byte on = 1;
            Native.WinUsb_SetPipePolicy(_usb, _in, 7, 1, &on); // RAW_IO: reads go straight to the USB stack
        }
        catch { Dispose(); throw; }
    }

    public bool Control(byte request)
    {
        // Host to device, class, interface. No data stage, and value/index must be zero.
        var setup = new Native.WINUSB_SETUP_PACKET { RequestType = 0x21, Request = request };
        return Native.WinUsb_ControlTransfer(_usb, setup, null, 0, out _, null);
    }

    public void BeginRead()
    {
        for (; _queued < Queue; _queued++)
        {
            int i = (_oldest + _queued) % Queue;
            _readDone[i].Reset();
            _reads[i] = default;
            _reads[i].EventHandle = _readDone[i].SafeWaitHandle.DangerousGetHandle();
            fixed (byte* p = _buffers[i]) // the array is pinned for good; this only gets its address
                if (!Native.WinUsb_ReadPipe(_usb, _in, p, Protocol.ReadSize, null, _reads + i) && Marshal.GetLastPInvokeError() != 997) throw Failed();
        }
    }

    public ReadOnlySpan<byte> EndRead()
    {
        int i = _oldest;
        bool ok = Native.WinUsb_GetOverlappedResult(_usb, _reads + i, out uint n, true);
        _oldest = (i + 1) % Queue;
        _queued--;
        if (!ok) throw Failed();
        return _buffers[i].AsSpan(0, (int)n);
    }

    private static IOException Failed() => new($"USB read failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

    public bool Write(byte[] message)
    {
        _writeDone.Reset();
        *_write = default;
        _write->EventHandle = _writeDone.SafeWaitHandle.DangerousGetHandle();
        fixed (byte* p = message)
        {
            if (!Native.WinUsb_WritePipe(_usb, _out, p, (uint)message.Length, null, _write) && Marshal.GetLastPInvokeError() != 997) return false;
            if (!_writeDone.WaitOne(500)) Native.WinUsb_AbortPipe(_usb, _out); // the phone isn't listening
            return Native.WinUsb_GetOverlappedResult(_usb, _write, out uint n, true) && n == message.Length;
        }
    }

    public void Dispose()
    {
        if (_usb != IntPtr.Zero)
        {
            // The buffers must stay valid until the cancelled reads have really finished.
            if (_queued > 0) Native.WinUsb_AbortPipe(_usb, _in);
            for (; _queued > 0; _queued--, _oldest = (_oldest + 1) % Queue) Native.WinUsb_GetOverlappedResult(_usb, _reads + _oldest, out _, true);
            Native.WinUsb_Free(_usb);
            _usb = IntPtr.Zero;
            NativeMemory.Free(_reads);
            NativeMemory.Free(_write);
            _reads = _write = null;
        }
        _file.Dispose();
        foreach (var e in _readDone) e.Dispose();
        _writeDone.Dispose();
    }
}

internal static unsafe class Native
{
    public const int DIGCF_PRESENT = 2, DIGCF_ALLCLASSES = 4, DIGCF_DEVICEINTERFACE = 16;

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid Guid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINUSB_PIPE_INFORMATION { public int Type; public byte Id; public ushort MaxPacket; public byte Interval; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WINUSB_SETUP_PACKET { public byte RequestType, Request; public ushort Value, Index, Length; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DEVPROPKEY { public Guid Format; public uint Id; }

    public static readonly DEVPROPKEY BusReportedName = new() { Format = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), Id = 4 };
    public static readonly DEVPROPKEY Service = new() { Format = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 6 };

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevs(Guid* guid, string? enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll")]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll")]
    public static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, SP_DEVINFO_DATA* data);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    public static extern bool SetupDiGetDeviceInstanceId(IntPtr set, SP_DEVINFO_DATA* data, char* id, int size, int* required);
    [DllImport("setupapi.dll")]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, SP_DEVINFO_DATA* dev, Guid* guid, int index, SP_DEVICE_INTERFACE_DATA* data);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
    public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, SP_DEVICE_INTERFACE_DATA* itf, byte* detail, int size, int* required, SP_DEVINFO_DATA* dev);

    [DllImport("cfgmgr32.dll")]
    public static extern int CM_Get_Parent(out uint parent, uint node, int flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern int CM_Get_DevNode_Property(uint node, in DEVPROPKEY key, out int type, byte* buffer, ref int size, int flags);

    public static string NodeString(uint node, in DEVPROPKEY key)
    {
        byte* buffer = stackalloc byte[1024];
        int size = 1024;
        return CM_Get_DevNode_Property(node, key, out int type, buffer, ref size, 0) == 0 && type == 0x12 ? new string((char*)buffer) : "";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    public static extern SafeFileHandle CreateFile(string path, uint access, int share, IntPtr security, int creation, int flags, IntPtr template);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_Initialize(SafeFileHandle file, out IntPtr usb);
    [DllImport("winusb.dll")]
    public static extern bool WinUsb_Free(IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_QueryPipe(IntPtr usb, byte alternate, byte index, out WINUSB_PIPE_INFORMATION info);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_SetPipePolicy(IntPtr usb, byte pipe, int policy, int size, byte* value);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ResetPipe(IntPtr usb, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_AbortPipe(IntPtr usb, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ControlTransfer(IntPtr usb, WINUSB_SETUP_PACKET setup, byte* buffer, uint length, out uint transferred, NativeOverlapped* overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, byte* buffer, uint length, uint* transferred, NativeOverlapped* overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_WritePipe(IntPtr usb, byte pipe, byte* buffer, uint length, uint* transferred, NativeOverlapped* overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_GetOverlappedResult(IntPtr usb, NativeOverlapped* overlapped, out uint transferred, bool wait);
}
