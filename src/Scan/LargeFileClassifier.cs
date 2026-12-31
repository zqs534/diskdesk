using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DiskDesk
{
    internal sealed class LargeFileCategorySummary
    {
        public string Category { get; set; }
        public int Count { get; set; }
        public decimal Bytes { get; set; }
        public double SharePercent { get; set; }
        public string Size { get { return Units.TotalSize(Bytes); } }
        public string ExactSize { get { return Bytes.ToString("N0") + " 字节"; } }
        public string ShareText { get { return SharePercent.ToString("F1", CultureInfo.InvariantCulture) + "%"; } }
    }

    internal static class LargeFileClassifier
    {
        public const string All = "全部";
        public const string VideoAndMedia = "视频与媒体";
        public const string ArchivesAndImages = "镜像与压缩包";
        public const string VirtualDisks = "虚拟磁盘与容器";
        public const string InstallersAndApps = "安装包与程序";
        public const string LogsAndTemp = "日志与临时/备份";
        public const string DatabasesAndModels = "数据库与模型";
        public const string Other = "其他文件";

        internal static readonly string[] Categories = { VideoAndMedia, ArchivesAndImages, VirtualDisks,
            InstallersAndApps, LogsAndTemp, DatabasesAndModels, Other };

        private static readonly Dictionary<string, string> ExtensionMap = BuildExtensionMap();

        private static Dictionary<string, string> BuildExtensionMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Register(map, VideoAndMedia, ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".ts", ".m2ts", ".wav", ".flac");
            Register(map, ArchivesAndImages, ".iso", ".img", ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".wim", ".esd");
            Register(map, VirtualDisks, ".vhdx", ".vhd", ".vmdk", ".vdi", ".qcow2");
            Register(map, InstallersAndApps, ".exe", ".msi", ".msix", ".appx", ".cab", ".msp");
            Register(map, LogsAndTemp, ".log", ".dmp", ".bak", ".tmp", ".old", ".etl");
            Register(map, DatabasesAndModels, ".db", ".sqlite", ".mdf", ".ldf", ".gguf", ".safetensors", ".pt", ".onnx");
            return map;
        }

        private static void Register(Dictionary<string, string> map, string category, params string[] extensions)
        {
            foreach (var ext in extensions)
                map[ext] = category;
        }

        public static string Classify(string pathOrName)
        {
            if (String.IsNullOrWhiteSpace(pathOrName)) return Other;
            var trimmed = pathOrName.Trim();
            int dot = trimmed.LastIndexOf('.');
            if (dot <= 0 || dot >= trimmed.Length - 1 ||
                dot <= Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/')) + 1) return Other;
            var ext = trimmed.Substring(dot);
            string category;
            return ExtensionMap.TryGetValue(ext, out category) ? category : Other;
        }

        public static List<LargeFileCategorySummary> Summarize(IEnumerable<SizeRow> files)
        {
            var result = new List<LargeFileCategorySummary>();
            if (files == null) return result;

            var totals = new Dictionary<string, LargeFileCategorySummary>(StringComparer.Ordinal);
            decimal totalBytes = 0;
            foreach (var row in files)
            {
                if (row == null) continue;
                long rowBytes = Math.Max(0L, row.Bytes);
                totalBytes += rowBytes;
                var category = Classify(row.Path ?? row.Name);
                LargeFileCategorySummary entry;
                if (!totals.TryGetValue(category, out entry))
                {
                    entry = new LargeFileCategorySummary { Category = category };
                    totals[category] = entry;
                }
                entry.Count++;
                entry.Bytes += rowBytes;
            }

            foreach (var entry in totals.Values)
            {
                entry.SharePercent = totalBytes > 0 ? (double)(entry.Bytes * 100m / totalBytes) : 0.0;
                result.Add(entry);
            }

            result.Sort((a, b) =>
            {
                int byBytes = b.Bytes.CompareTo(a.Bytes);
                if (byBytes != 0) return byBytes;
                int byCount = b.Count.CompareTo(a.Count);
                if (byCount != 0) return byCount;
                return String.Compare(a.Category, b.Category, StringComparison.Ordinal);
            });
            return result;
        }

        public static List<SizeRow> Filter(IEnumerable<SizeRow> files, string category)
        {
            var list = new List<SizeRow>();
            if (files == null) return list;
            bool all = String.IsNullOrEmpty(category) || String.Equals(category, All, StringComparison.Ordinal);
            foreach (var row in files)
            {
                if (row == null) continue;
                if (all || String.Equals(Classify(row.Path ?? row.Name), category, StringComparison.Ordinal))
                    list.Add(row);
            }
            return list;
        }
    }
}
