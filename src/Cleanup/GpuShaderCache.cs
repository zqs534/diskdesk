using System;
using System.Collections.Generic;
using System.IO;

namespace DiskDesk
{
    internal static class GpuShaderCache
    {
        public const string Category = "gpu-cache";
        public const string Title = "GPU 着色器缓存";
        public const string Rule = "DirectX、NVIDIA、AMD、Intel 的用户态可再生着色器缓存（按厂商目录精准匹配 .nvph、.dxcache、.bin、.nv、.toc，无需提权并自动跳过占用文件）。";

        internal static bool Allowed(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            var extension = Path.GetExtension(path);
            return extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".nv", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".nvph", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".toc", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".dxcache", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool AllowedInSource(string sourceRoot, string filePath)
        {
            if (!DiskScanner.IsWithin(sourceRoot, filePath) || DiskScanner.LocalScanPath(filePath) != filePath ||
                !Allowed(filePath)) return false;
            var root = DiskScanner.LocalScanPath(sourceRoot).TrimEnd('\\');
            var parent = DiskScanner.LocalParent(filePath);
            if (String.IsNullOrEmpty(parent)) return false;
            parent = parent.TrimEnd('\\');
            var ext = Path.GetExtension(filePath);
            string[] segments;
            if (String.Equals(parent, root, StringComparison.OrdinalIgnoreCase))
                segments = new string[0];
            else if (parent.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                segments = parent.Substring(root.Length + 1).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            else
                return false;

            if (EndsWithRelativePath(root, "D3DSCache"))
            {
                if (segments.Length == 0)
                    return ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dxcache", StringComparison.OrdinalIgnoreCase);
                return segments.Length == 1 && IsExactHexFolder(segments[0], 16) && ext.Equals(".dxcache", StringComparison.OrdinalIgnoreCase);
            }
            if (EndsWithRelativePath(root, @"NVIDIA\DXCache"))
            {
                return segments.Length == 0 && (ext.Equals(".nvph", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".nv", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".toc", StringComparison.OrdinalIgnoreCase));
            }
            if (EndsWithRelativePath(root, @"NVIDIA\GLCache"))
            {
                if (segments.Length == 0)
                    return ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) || ext.Equals(".toc", StringComparison.OrdinalIgnoreCase);
                return segments.Length == 2 && IsExactHexFolder(segments[0], 32) && IsExactHexFolder(segments[1], 16) &&
                    (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) || ext.Equals(".toc", StringComparison.OrdinalIgnoreCase));
            }
            if (EndsWithRelativePath(root, @"AMD\DxCache") || EndsWithRelativePath(root, @"Intel\ShaderCache"))
            {
                return segments.Length == 0 && (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dxcache", StringComparison.OrdinalIgnoreCase));
            }
            if (EndsWithRelativePath(root, @"AMD\GLCache"))
            {
                return segments.Length == 0 && (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) || ext.Equals(".toc", StringComparison.OrdinalIgnoreCase));
            }
            return false;
        }

        private static bool EndsWithRelativePath(string root, string relativePath)
        {
            return root.EndsWith("\\" + relativePath, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsExactHexFolder(string name, int exactLength)
        {
            if (String.IsNullOrEmpty(name) || name.Length != exactLength) return false;
            for (int i = 0; i < name.Length; i++)
            {
                if (!Uri.IsHexDigit(name[i])) return false;
            }
            return true;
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
            var root = DiskScanner.LocalScanPath(local);
            if (!DiskScanner.IsWithin(drive, root)) yield break;
            foreach (var spec in Specs)
            {
                yield return new CleanupSource(Category, spec.Title, Path.Combine(root, spec.RelativePath),
                    null, CleanupSourceKind.GpuShaderCache);
            }
        }
    }
}
