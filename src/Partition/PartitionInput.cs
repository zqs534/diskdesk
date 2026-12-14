using System;
using System.Text.RegularExpressions;

namespace DiskDesk
{
    internal static class PartitionInput
    {
        private static readonly Regex DiskId = new Regex(@"\A[A-Za-z0-9._+&()#{}:\\? \-]{1,256}\z", RegexOptions.CultureInvariant);
        private static readonly Regex DevicePath = new Regex(@"\A\\\\[?.]\\[A-Za-z0-9._+&()#{}:\\ \-]{1,511}\z", RegexOptions.CultureInvariant);
        private static readonly Regex VolumeLabel = new Regex(@"\A[\p{L}\p{Nd}_][\p{L}\p{Nd} ._\-]{0,31}\z", RegexOptions.CultureInvariant);

        public static void Disk(int number, string id, string path)
        {
            if (number < 0 || String.IsNullOrWhiteSpace(id) || !DiskId.IsMatch(id) ||
                path == null || !DevicePath.IsMatch(path))
                throw new InvalidOperationException("磁盘编号或 Windows 设备标识不符合要求。");
        }

        public static void Partition(int number, string id, string letter)
        {
            Guid parsed;
            if (number <= 0 || id == null || !((id.Length == 38 && Guid.TryParseExact(id, "B", out parsed)) ||
                (id.Length == 36 && Guid.TryParseExact(id, "D", out parsed))) ||
                parsed == Guid.Empty || letter == null || letter.Length != 2 || letter[0] < 'A' || letter[0] > 'Z' || letter[1] != ':')
                throw new InvalidOperationException("分区编号、GUID 或原盘符不符合要求。");
        }

        public static void Range(long offset, long size)
        {
            if (offset < 0 || size <= 0 || offset > Int64.MaxValue - size)
                throw new InvalidOperationException("分区偏移或容量超出有效范围。");
        }

        public static void Label(string label)
        {
            if (label == null || !VolumeLabel.IsMatch(label) || label.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidOperationException("卷标必须为 1 至 32 个允许的字符。");
        }
    }
}
