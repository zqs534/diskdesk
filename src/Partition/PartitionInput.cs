using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DiskDesk
{
    internal static class PartitionInput
    {
        private static readonly Regex DiskId = new Regex(@"\A[A-Za-z0-9._+&()#{}:\\? \-]{1,256}\z", RegexOptions.CultureInvariant);
        private static readonly Regex DevicePath = new Regex(@"\A\\\\[?.]\\[A-Za-z0-9._+&()#{}:\\ \-]{1,511}\z", RegexOptions.CultureInvariant);

        internal static bool MatchesNumber(object value, long expected)
        {
            if (expected < 0) return false;
            if (value is ulong) return (ulong)value == (ulong)expected;
            if (value is uint || value is ushort || value is int || value is long)
                return Convert.ToInt64(value, CultureInfo.InvariantCulture) == expected;
            return false;
        }

        internal static uint? StatusCode(object value)
        {
            if (value is uint) return (uint)value;
            if (value is int && (int)value >= 0) return (uint)(int)value;
            return null;
        }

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
            if (!IsValidVolumeLabel(label))
                throw new InvalidOperationException("卷标必须为 1 至 32 个允许的字符。");
        }

        private static bool IsValidVolumeLabel(string label)
        {
            if (String.IsNullOrEmpty(label) || label.Length > 32) return false;
            if (label[0] == ' ' || label[label.Length - 1] == ' ') return false;

            int index = 0;
            while (index < label.Length)
            {
                char ch = label[index];
                if (Char.IsLowSurrogate(ch)) return false;

                int step = 1;
                if (Char.IsHighSurrogate(ch))
                {
                    if (index + 1 >= label.Length || !Char.IsLowSurrogate(label[index + 1]))
                        return false;
                    step = 2;
                }

                var category = CharUnicodeInfo.GetUnicodeCategory(label, index);
                bool isLetterOrDigit =
                    category == UnicodeCategory.UppercaseLetter ||
                    category == UnicodeCategory.LowercaseLetter ||
                    category == UnicodeCategory.TitlecaseLetter ||
                    category == UnicodeCategory.ModifierLetter ||
                    category == UnicodeCategory.OtherLetter ||
                    category == UnicodeCategory.DecimalDigitNumber;

                if (!isLetterOrDigit)
                {
                    if (step != 1) return false;
                    bool allowedPunct = ch == '_' || (index > 0 && (ch == ' ' || ch == '.' || ch == '-'));
                    if (!allowedPunct) return false;
                }

                index += step;
            }
            return true;
        }
    }
}
