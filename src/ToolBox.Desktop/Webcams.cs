using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace LiuLian.ToolBox.Desktop;

internal static class Webcams
{
    private static readonly Guid SystemDeviceEnumerator = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    private static readonly Guid VideoInputDevices = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(in Guid category, out IEnumMoniker devices, int flags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        void Read([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object value, nint errorLog);
    }

    // Read device metadata only; never open a camera or reserve it against Discord.
    public static void AppendTo(List<LocalShareSource> sources, Catalog text, string? selectedId = null)
    {
        try
        {
            var system = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(SystemDeviceEnumerator, true)!)!;
            try
            {
                if (system.CreateClassEnumerator(VideoInputDevices, out var devices, 0) != 0) return;
                try
                {
                    var item = new IMoniker[1];
                    while (devices.Next(1, item, 0) == 0)
                    {
                        var device = item[0];
                        try
                        {
                            device.GetDisplayName(null!, null, out var id);
                            var iid = typeof(IPropertyBag).GUID;
                            device.BindToStorage(null!, null, ref iid, out var bag);
                            try
                            {
                                ((IPropertyBag)bag).Read("FriendlyName", out var value, 0);
                                if (value is string name && name.Length != 0)
                                {
                                    var sourceId = "camera:" + id;
                                    var path = sourceId == selectedId ? DevicePath((IPropertyBag)bag) : null;
                                    sources.Add(new(sourceId, text.Format("Webcam", name), "camera", name, CameraDevicePath: path));
                                }
                            }
                            finally { Marshal.ReleaseComObject(bag); }
                        }
                        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { }
                        finally { Marshal.ReleaseComObject(device); }
                    }
                }
                finally { Marshal.ReleaseComObject(devices); }
            }
            finally { Marshal.ReleaseComObject(system); }
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { }
    }

    private static string? DevicePath(IPropertyBag bag)
    {
        try
        {
            bag.Read("DevicePath", out var path, 0);
            return path is string value && !string.IsNullOrWhiteSpace(value) ? value : null;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { return null; }
    }
}
