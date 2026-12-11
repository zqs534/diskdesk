using System;
using System.Collections.Generic;
using System.Linq;

namespace DiskDesk
{
    internal sealed class TransferPlan
    {
        public const long GiB = 1024L * 1024 * 1024;
        public string Error;
        public LayoutDisk Disk;
        public long Amount;
        public long? ShrinkLimit;
        public bool? HasPageFile;
        public long? PageFileBytes;
        public long OriginalTargetCap, OriginalTargetFree, OriginalDonorCap, OriginalDonorFree;
        public long TargetCap { get { return OriginalTargetCap + Amount; } }
        public long DonorCap { get { return OriginalDonorCap - Amount; } }
        public long TargetFree { get { return OriginalTargetFree + Amount; } }
        public long DonorFree { get { return OriginalDonorFree - Amount; } }
        public long? TargetFreeDeltaWithPageFile { get { return Amount - PageFileBytes; } }
        public List<LayoutSegment> Current;
        public List<LayoutSegment> ShrinkOnly;
        public List<LayoutSegment> Target;

        public static TransferPlan Create(LayoutView view, long amount)
        {
            var disk = view.Disks.FirstOrDefault(candidate => candidate.Partitions.Any(part => part.Letter == "C:"));
            if (disk == null) return Invalid("未读取到 C 盘所在的物理磁盘。");
            var c = disk.Partitions.First(part => part.Letter == "C:");
            var f = disk.Partitions.FirstOrDefault(part => part.Letter == "F:");
            if (f == null)
                return Invalid(view.Disks.Any(candidate => candidate.Partitions.Any(part => part.Letter == "F:"))
                    ? "C 盘和 F 盘位于不同物理磁盘，无法这样划分。" : "未读取到 F 盘分区。");
            if (disk.Offline || disk.ReadOnly || c.Offline || c.ReadOnly || f.Offline || f.ReadOnly)
                return Invalid("磁盘或相关分区处于脱机或只读状态。");
            if ((disk.Style != 1 && disk.Style != 2) || disk.Partitions.Any(part => part.Dynamic))
                return Invalid("此布局预览适用于基本磁盘。");
            var ordered = disk.Partitions.OrderBy(part => part.Offset).ToList();
            var position = ordered.IndexOf(c);
            if (position + 1 >= ordered.Count || ordered[position + 1] != f || c.Offset + c.Bytes != f.Offset)
                return Invalid("当前预览适用于 F 盘直接位于 C 盘右侧、且两者紧邻的布局。");
            var cVolume = Volume(view, @"C:\");
            var fVolume = Volume(view, @"F:\");
            if (cVolume == null || fVolume == null) return Invalid("未读取到 C 盘或 F 盘的可用空间。");
            if (!String.Equals(cVolume.Format, "NTFS", StringComparison.OrdinalIgnoreCase) || !String.Equals(fVolume.Format, "NTFS", StringComparison.OrdinalIgnoreCase))
                return Invalid("当前预览适用于 NTFS 的 C 盘与 F 盘。");
            if (amount <= 0) return Invalid("请输入大于 0 的容量。");
            if (amount >= fVolume.Free || amount >= f.Bytes)
                return Invalid("划出容量需小于 F 盘当前剩余空间 " + Units.Size(fVolume.Free) + "，以便容纳已有数据。");
            var plan = new TransferPlan
            {
                Disk = disk, Amount = amount, HasPageFile = view.FPageFile, PageFileBytes = view.FPageFileBytes,
                OriginalTargetCap = c.Bytes, OriginalDonorCap = f.Bytes,
                OriginalTargetFree = cVolume.Free, OriginalDonorFree = fVolume.Free,
                ShrinkLimit = view.FMinimumBytes > 0 && view.FMinimumBytes <= f.Bytes ? f.Bytes - view.FMinimumBytes : null,
                Current = DiskLayout.Segments(disk), ShrinkOnly = new List<LayoutSegment>(), Target = new List<LayoutSegment>()
            };
            foreach (var segment in plan.Current)
            {
                if (segment.Partition == c)
                {
                    plan.ShrinkOnly.Add(segment);
                    plan.Target.Add(new LayoutSegment { Offset = c.Offset, Bytes = plan.TargetCap, Partition = c });
                }
                else if (segment.Partition == f)
                {
                    plan.ShrinkOnly.Add(new LayoutSegment { Offset = f.Offset, Bytes = plan.DonorCap, Partition = f });
                    plan.ShrinkOnly.Add(new LayoutSegment { Offset = f.Offset + plan.DonorCap, Bytes = amount });
                    plan.Target.Add(new LayoutSegment { Offset = f.Offset + amount, Bytes = plan.DonorCap, Partition = f });
                }
                else
                {
                    plan.ShrinkOnly.Add(segment);
                    plan.Target.Add(segment);
                }
            }
            return plan;
        }

        public static int SuggestedGiB(LayoutView view)
        {
            var donor = Volume(view, @"F:\");
            if (donor == null) return 30;
            return (int)Math.Max(1, Math.Min(30, (donor.Free - 1) / GiB));
        }

        private static VolumeInfo Volume(LayoutView view, string path)
        {
            return view.Volumes.FirstOrDefault(volume => String.Equals(volume.Root, path, StringComparison.OrdinalIgnoreCase));
        }

        private static TransferPlan Invalid(string reason) { return new TransferPlan { Error = reason }; }
    }
}
