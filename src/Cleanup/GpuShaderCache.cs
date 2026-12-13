using System;
using System.Collections.Generic;
using System.IO;

namespace DiskDesk
{
    internal static class GpuShaderCache
    {
        public const string Category = "gpu-cache";
        public const string Title = "GPU 着色器缓存";
        public const string Rule = "DirectX、NVIDIA、AMD、Intel 的用户态可再生着色器缓存（仅顶层 .bin、.nv、.toc 文件，最后修改超过 7 天，无需提权并跳过占用文件）。";

        internal static bool Allowed(string path)
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".nv", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".toc", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class ShaderSpec
        {
            public readonly string Title, RelativePath;
            public ShaderSpec(string title, string relativePath)
            {
                Title = title;
                RelativePath = relativePath;
            }
        }

        private static readonly ShaderSpec[] Specs = new[]
        {
            new ShaderSpec("DirectX 着色器缓存 (D3DSCache)", "D3DSCache"),
            new ShaderSpec("NVIDIA DXCache 着色器缓存", @"NVIDIA\DXCache"),
            new ShaderSpec("NVIDIA GLCache 着色器缓存", @"NVIDIA\GLCache"),
            new ShaderSpec("AMD DxCache 着色器缓存", @"AMD\DxCache"),
            new ShaderSpec("AMD GLCache 着色器缓存", @"AMD\GLCache"),
            new ShaderSpec("Intel 着色器缓存", @"Intel\ShaderCache")
        };

        public static IEnumerable<CleanupSource> Sources(string drive, string local)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            var root = Path.GetFullPath(local);
            if (!String.Equals(Path.GetPathRoot(root), drive, StringComparison.OrdinalIgnoreCase)) yield break;
            foreach (var spec in Specs)
            {
                yield return new CleanupSource(Category, spec.Title, Path.Combine(root, spec.RelativePath),
                    null, CleanupSourceKind.GpuShaderCache);
            }
        }
    }
}
