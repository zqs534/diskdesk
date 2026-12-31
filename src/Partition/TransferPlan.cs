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
        public LayoutPartition Recipient, Donor;
        public long Amount;
        public long? ShrinkLimit { get; private set; }
        public bool? HasPageFile { get { return Paging.Active; } }
        public long? PageFileBytes { get { return Paging.Allocated; } }
        public long? ConfiguredPageFileBytes { get { return Paging.ConfiguredInitialBytes; } }
        public PagingStatus Paging { get; private set; }
        public long OriginalTargetCap, OriginalTargetFree, OriginalDonorCap, OriginalDonorFree;
        public long TargetCap { get { return OriginalTargetCap + Amount; } }
        public long DonorCap { get { return OriginalDonorCap - Amount; } }
        public long TargetFree { get { return OriginalTargetFree + Amount; } }
        public long DonorFree { get { return OriginalDonorFree - Amount; } }
        public long? TargetFreeDeltaWithPageFile { get { return PageFileBytes.HasValue && PageFileBytes.Value > 0 ? (long?)(Amount - PageFileBytes.Value) : null; } }
        public List<LayoutSegment> Current;
        public List<LayoutSegment> ShrinkOnly;
        public List<LayoutSegment> Target;

        private TransferPlan()
        {
            Paging = new PagingStatus();
        }

        public static TransferPlan Create(LayoutView view, string targetDrive, string donorDrive, long amount)
        {
            if (view == null) return Invalid("尚未读取磁盘布局。");
            LayoutDisk disk, donorDisk;
            LayoutPartition target, donor;
            if (!DiskLayout.FindPartition(view.Disks, targetDrive, out disk, out target))
                return Invalid("无法唯一确认接收卷所在的物理分区。");
            if (!DiskLayout.FindPartition(view.Disks, donorDrive, out donorDisk, out donor))
                return Invalid("无法唯一确认划出卷所在的物理分区。");
            if (disk != donorDisk) return Invalid("接收卷和划出卷位于不同物理磁盘。");
            if (target == donor) return Invalid("请选择两个不同的分区。");
            if (disk.Offline || disk.ReadOnly || target.Offline || target.ReadOnly || donor.Offline || donor.ReadOnly)
                return Invalid("磁盘或相关分区处于脱机或只读状态。");
            if ((disk.Style != 1 && disk.Style != 2) || disk.Partitions.Any(part => part.Dynamic))
                return Invalid("此布局预览适用于基本磁盘。");
            var ordered = disk.Partitions.OrderBy(part => part.Offset).ToList();
            var position = ordered.IndexOf(target);
            if (position + 1 >= ordered.Count || ordered[position + 1] != donor || target.Offset + target.Bytes != donor.Offset)
                return Invalid("此布局预览需要划出卷直接位于接收卷右侧，且两者紧邻。");
            var targetVolume = view.Volume(targetDrive);
            var donorVolume = view.Volume(donorDrive);
            if (!ValidVolume(targetVolume, target.Bytes) || !ValidVolume(donorVolume, donor.Bytes))
                return Invalid("所选卷容量与分区布局不一致或可用空间无法确认，请刷新布局。");
            if (!String.Equals(targetVolume.Format, "NTFS", StringComparison.OrdinalIgnoreCase) || !String.Equals(donorVolume.Format, "NTFS", StringComparison.OrdinalIgnoreCase))
                return Invalid("当前预览适用于两个 NTFS 卷。");
            if (amount <= 0) return Invalid("请输入大于 0 的容量。");
            if (amount >= donorVolume.Free || amount >= donor.Bytes)
                return Invalid("划出容量需小于 " + DiskLayout.DriveName(donorDrive) + "当前剩余空间 " + Units.Size(donorVolume.Free) + "，以便容纳已有数据。");
            var plan = new TransferPlan
            {
                Disk = disk, Recipient = target, Donor = donor, Amount = amount,
                OriginalTargetCap = target.Bytes, OriginalDonorCap = donor.Bytes,
                OriginalTargetFree = targetVolume.Free, OriginalDonorFree = donorVolume.Free,
                Current = DiskLayout.Segments(disk), ShrinkOnly = new List<LayoutSegment>(), Target = new List<LayoutSegment>()
            };
            foreach (var segment in plan.Current)
            {
                if (segment.Partition == target)
                {
                    plan.ShrinkOnly.Add(segment);
                    plan.Target.Add(new LayoutSegment { Offset = target.Offset, Bytes = plan.TargetCap, Partition = target });
                }
                else if (segment.Partition == donor)
                {
                    plan.ShrinkOnly.Add(new LayoutSegment { Offset = donor.Offset, Bytes = plan.DonorCap, Partition = donor });
                    plan.ShrinkOnly.Add(new LayoutSegment { Offset = donor.Offset + plan.DonorCap, Bytes = amount });
                    plan.Target.Add(new LayoutSegment { Offset = donor.Offset + amount, Bytes = plan.DonorCap, Partition = donor });
                }
                else
                {
                    plan.ShrinkOnly.Add(segment);
                    plan.Target.Add(segment);
                }
            }
            return plan;
        }

        private static bool ValidVolume(VolumeInfo volume, long partitionBytes)
        {
            return volume != null && volume.Total > 0 && volume.Total <= partitionBytes &&
                volume.Free >= 0 && volume.Free <= volume.Total;
        }

        public void ApplyMeasurements(PartitionMeasurements details)
        {
            ShrinkLimit = null;
            Paging = new PagingStatus();
            if (details == null || Error != null) return;
            if (details.Minimum > 0 && details.Minimum <= OriginalDonorCap &&
                (!details.Maximum.HasValue || details.Maximum >= OriginalDonorCap))
                ShrinkLimit = OriginalDonorCap - details.Minimum.Value;
            var paging = details.Paging;
            if (paging == null) return;
            Paging.Active = paging.Active;
            Paging.Configured = paging.Configured;
            if (paging.Active == true && paging.Allocated > 0 && paging.Allocated <= OriginalDonorCap)
                Paging.Allocated = paging.Allocated;
            if (paging.Configured == true && paging.ConfiguredInitialBytes > 0)
                Paging.ConfiguredInitialBytes = paging.ConfiguredInitialBytes;
        }

        public static int SuggestedGiB(LayoutView view, string donorDrive)
        {
            var donor = view == null ? null : view.Volume(donorDrive);
            if (!ValidVolume(donor, Int64.MaxValue) || donor.Free <= GiB) return 0;
            return (int)Math.Min(30, (donor.Free - 1) / GiB);
        }

        private static TransferPlan Invalid(string reason) { return new TransferPlan { Error = reason }; }
    }
}
