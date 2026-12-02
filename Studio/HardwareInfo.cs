using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace QwenTtsStudio;

internal sealed record GraphicsAdapter(string Name, ulong DedicatedBytes);

internal sealed record HardwareInfo(string? Processor, ulong? InstalledRamBytes, IReadOnlyList<GraphicsAdapter> Graphics)
{
    private static readonly Guid Factory1Id = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const uint SoftwareAdapterFlag = 2;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1(nint factory, uint index, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1(nint adapter, out AdapterDescription description);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Name;
        public uint VendorId;
        public uint DeviceId;
        public uint SubsystemId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    internal static HardwareInfo Read()
    {
        string? cpu = null;
        try
        {
            cpu = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", null) as string)?.Trim();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }

        ulong? ram = GetPhysicallyInstalledSystemMemory(out var kilobytes) ? kilobytes * 1024 : null;
        return new HardwareInfo(cpu, ram, ReadGraphics());
    }

    private static IReadOnlyList<GraphicsAdapter> ReadGraphics()
    {
        var adapters = new List<GraphicsAdapter>();
        if (CreateDXGIFactory1(Factory1Id, out var factory) < 0 || factory == 0) return adapters;
        try
        {
            // Slots include IUnknown and the interfaces inherited by IDXGIFactory1 and IDXGIAdapter1.
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (uint index = 0; enumerate(factory, index, out var adapter) >= 0 && adapter != 0; index++)
            {
                try
                {
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var info) >= 0 &&
                        (info.Flags & SoftwareAdapterFlag) == 0 && !string.IsNullOrWhiteSpace(info.Name))
                        adapters.Add(new GraphicsAdapter(info.Name.Trim(), (ulong)info.DedicatedVideoMemory));
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return adapters;
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
}
