using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;

namespace DiskDesk
{
    internal sealed class CapacitySample
    {
        internal DateTime At;
        internal long Total, Free;
        internal long Used { get { return Total - Free; } }
        internal string Label
        {
            get { return At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture); }
        }
    }

    internal sealed class SnapshotHistory
    {
        internal const int Limit = 30;
        internal const string GrowthTitle = "增长最快 Top 5";
        internal const string ReleasedTitle = "释放最多 Top 5";
        internal readonly List<CapacitySample> Samples = new List<CapacitySample>();
        internal readonly List<DirectoryDelta> Growth = new List<DirectoryDelta>();
        internal readonly List<DirectoryDelta> Released = new List<DirectoryDelta>();
        internal string Drive, LatestPath, PreviousPath;
        internal Snapshot Latest, Previous;
        internal string Scope = "同卷、同扫描方式的有效目录摘要不足两期，暂无可比目录。";
        internal int Skipped;
        internal string Warning
        {
            get { return Skipped == 0 ? null : "已跳过 " + Skipped + " 份损坏、不可读或采集时间重复的快照。"; }
        }

        internal static SnapshotHistory Read(SnapshotStore store, string drive, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var history = new SnapshotHistory { Drive = DiskLayout.DriveRoot(drive) };
            var recent = new SortedDictionary<DateTime, Snapshot>();
            var times = new HashSet<DateTime>();
            string[] files;
            try { files = store.Files(); }
            catch (IOException) { history.Skipped++; return history; }
            catch (UnauthorizedAccessException) { history.Skipped++; return history; }
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                Snapshot snap;
                try { snap = store.Load(file); }
                catch (InvalidDataException) { history.Skipped++; continue; }
                catch (IOException) { history.Skipped++; continue; }
                catch (UnauthorizedAccessException) { history.Skipped++; continue; }
                catch (SerializationException) { history.Skipped++; continue; }
                catch (System.Xml.XmlException) { history.Skipped++; continue; }
                catch (ArgumentException) { history.Skipped++; continue; }
                catch (FormatException) { history.Skipped++; continue; }
                catch (OverflowException) { history.Skipped++; continue; }
                if (snap.CapturedAt == default(DateTime) || !Valid(snap))
                {
                    history.Skipped++;
                    continue;
                }
                var at = snap.CapturedAt.ToUniversalTime();
                if (!times.Add(at)) { history.Skipped++; continue; }
                if (history.Latest == null || at > history.Latest.CapturedAt.ToUniversalTime())
                {
                    history.Previous = history.Latest;
                    history.PreviousPath = history.LatestPath;
                    history.Latest = snap;
                    history.LatestPath = file;
                }
                else if (history.Previous == null || at > history.Previous.CapturedAt.ToUniversalTime())
                {
                    history.Previous = snap;
                    history.PreviousPath = file;
                }
                // Do not retain application inventories and partition layouts for the whole time series.
                if (recent.Count == Limit && at < recent.First().Key) continue;
                recent.Add(at, new Snapshot
                {
                    CapturedAt = at, Volumes = snap.Volumes, DirectoryScanMode = snap.DirectoryScanMode,
                    DirectoryRoot = snap.DirectoryRoot, Directories = snap.Directories
                });
                if (recent.Count > Limit) recent.Remove(recent.First().Key);
            }
            token.ThrowIfCancellationRequested();
            history.Build(recent.Values);
            return history;
        }

        private static bool Valid(Snapshot snap)
        {
            var volumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in snap.Volumes)
                if (v.Free > v.Total || !volumes.Add(DiskLayout.DriveRoot(v.Root) ?? v.Root)) return false;
            if (snap.Directories == null) return true;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in snap.Directories)
            {
                var path = SnapshotStore.NormalizeDirectoryPath(dir.Path);
                if (path.Length == 0 || !paths.Add(path)) return false;
            }
            return true;
        }

        private void Build(IEnumerable<Snapshot> snapshots)
        {
            if (Drive == null) return;
            var comparable = new List<Snapshot>();
            foreach (var snap in snapshots)
            {
                var volume = snap.Volumes.FirstOrDefault(v => DiskLayout.DriveRoot(v.Root) == Drive);
                if (volume != null && volume.Total > 0)
                    Samples.Add(new CapacitySample { At = snap.CapturedAt, Total = volume.Total, Free = volume.Free });
                if (snap.Directories != null && snap.Directories.Count > 0 && DiskLayout.DriveRoot(snap.DirectoryRoot) == Drive &&
                    !String.IsNullOrWhiteSpace(snap.DirectoryScanMode) &&
                    snap.Directories.All(d => SnapshotStore.NormalizeDirectoryPath(d.Path).StartsWith(Drive, StringComparison.OrdinalIgnoreCase)))
                    comparable.Add(snap);
            }
            if (comparable.Count < 2) return;
            var last = comparable.Last();
            var series = comparable.Where(s => s.DirectoryScanMode == last.DirectoryScanMode).ToList();
            if (series.Count < 2) return;
            var first = series[0];
            var diff = new SnapshotDiff();
            SnapshotStore.CompareDirectories(diff, first, last);
            Growth.AddRange(diff.SurgingDirectories.Take(5));
            Released.AddRange(diff.ShrunkDirectories.Take(5));
            Scope = last.DirectoryScanMode + " · " + series.Count + " 期 · " +
                first.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) +
                " → " + last.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) +
                "。按首尾均收录目录的净变化排序，父子目录可能重叠，不可相加。";
        }
    }
}
