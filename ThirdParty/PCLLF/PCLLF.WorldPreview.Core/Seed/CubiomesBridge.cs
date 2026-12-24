// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
namespace PCLLF.WorldPreview.Core;

internal static partial class CubiomesBridge
{
    const string Library = "cubiomes_pcl";
    static readonly Lazy<IntPtr> Module = new(Load);
    static CubiomesBridge() => NativeLibrary.SetDllImportResolver(typeof(CubiomesBridge).Assembly,
        (name, _, _) => name == Library ? Module.Value : IntPtr.Zero);
    static IntPtr Load()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("种子预测需要 Windows x64。");
        using var stream = typeof(CubiomesBridge).Assembly.GetManifestResourceStream(Library + ".dll")!;
        var hash = SHA256.HashData(stream);
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCL Symbio Edition", "Native", Convert.ToHexString(hash));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Library + ".dll");
        if (!File.Exists(path))
        {
            string temp = Path.Combine(folder, Guid.NewGuid() + ".tmp");
            try
            {
                stream.Position = 0;
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.CopyTo(file);
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temp); }
        }
        using var check = File.OpenRead(path);
        if (!SHA256.HashData(check).SequenceEqual(hash)) throw new InvalidDataException("种子计算库校验失败。");
        return NativeLibrary.Load(path);
    }

    internal sealed class Generator : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Generator() : base(true) { }
        protected override bool ReleaseHandle() { pcl_cb_destroy(handle); return true; }
    }
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] internal static partial Generator pcl_cb_create(string version, WorldDimension dim, long seed);
    [LibraryImport(Library)] private static partial void pcl_cb_destroy(IntPtr handle);
    [LibraryImport(Library)] internal static partial IntPtr pcl_cb_name(Generator g, int id);
    [LibraryImport(Library)] internal static partial int pcl_cb_sample_biomes(Generator g, int scale, int x, int y, int z, int w, int h, [Out] int[] ids, [Out] int[] pixels);
    [LibraryImport(Library)] internal static partial int pcl_cb_sample_approx_height(Generator g, int x4, int z4, int w, int h, [Out] float[] heights);
    [LibraryImport(Library)] internal static partial void pcl_cb_get_spawn(Generator g, out int x, out int z);
    [LibraryImport(Library)] internal static partial int pcl_cb_is_slime_chunk(long seed, int cx, int cz);
    [LibraryImport(Library)] internal static partial int pcl_cb_find_structures(Generator g, int type, int x0, int z0, int x1, int z1, [Out] int[] pairs, int cap);
}
