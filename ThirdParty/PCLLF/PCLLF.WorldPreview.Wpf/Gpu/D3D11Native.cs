// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PCLLF.WorldPreview.Core.Worker;

namespace PCLLF.WorldPreview.Wpf.Gpu;

internal static partial class D3D11Native
{
    const string Library = "world_d3d11";
    static readonly Lazy<IntPtr> Module = new(Load);
    static D3D11Native() => NativeLibrary.SetDllImportResolver(typeof(D3D11Native).Assembly,
        (name, _, _) => name == Library ? Module.Value : IntPtr.Zero);
    static IntPtr Load()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        using var source = typeof(D3D11Native).Assembly.GetManifestResourceStream(Library + ".dll")!;
        byte[] buffer = new byte[source.Length]; source.ReadExactly(buffer);
        var hash = SHA256.HashData(buffer);
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCL Symbio Edition", "Native", Convert.ToHexString(hash), Library + ".dll");
        if (!File.Exists(path)) WorldGenRuntime.AtomicWrite(path, buffer);
        using var check = File.OpenRead(path);
        if (check.Length != buffer.Length || !SHA256.HashData(check).SequenceEqual(hash))
            throw new InvalidDataException("图形组件校验失败。");
        return NativeLibrary.Load(path, typeof(D3D11Native).Assembly, DllImportSearchPath.System32 | DllImportSearchPath.UseDllDirectoryForDependencies);
    }
    internal sealed class Device : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Device() : base(true) { }
        protected override bool ReleaseHandle() { map_destroy(handle); return true; }
        public static Device Create()
        {
            int hr = map_create(out var result);
            if (hr < 0) { result.Dispose(); Marshal.ThrowExceptionForHR(hr); }
            return result;
        }
        internal unsafe void Upload(int slot, ReadOnlySpan<int> values)
        {
            if (values.IsEmpty) return;
            fixed (int* data = values) Marshal.ThrowExceptionForHR(map_upload(this, (uint)slot, data, checked((uint)values.Length * 4)));
        }
        internal unsafe void Draw(int w, int h, ReadOnlySpan<int> parameters)
        {
            fixed (int* data = parameters) Marshal.ThrowExceptionForHR(map_draw(this, (uint)w, (uint)h, data, (uint)parameters.Length * 4));
        }
        internal unsafe int[] Read(int w, int h)
        {
            var pixels = new int[checked(w * h)];
            fixed (int* data = pixels) Marshal.ThrowExceptionForHR(map_read(this, data, (uint)pixels.Length));
            return pixels;
        }
        internal IntPtr Present()
        {
            Marshal.ThrowExceptionForHR(map_present(this, out var surface));
            return surface;
        }
    }
    [LibraryImport(Library)] private static partial int map_create(out Device device);
    [LibraryImport(Library)] private static partial void map_destroy(IntPtr device);
    [LibraryImport(Library)] private static unsafe partial int map_upload(Device device, uint slot, int* data, uint bytes);
    [LibraryImport(Library)] private static unsafe partial int map_draw(Device device, uint w, uint h, int* data, uint bytes);
    [LibraryImport(Library)] private static unsafe partial int map_read(Device device, int* pixels, uint count);
    [LibraryImport(Library)] private static partial int map_present(Device device, out IntPtr surface);
}
