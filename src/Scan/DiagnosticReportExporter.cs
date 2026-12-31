using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DiskDesk
{
    internal sealed class DiagnosticReportData
    {
        public DateTime GeneratedAt { get; set; }
        public string TargetDrive { get; set; }
        public IReadOnlyList<VolumeInfo> Volumes { get; set; }
        public LayoutView Layout { get; set; }
        public DiskHealthReport DiskHealth { get; set; }
        public ScanResult Scan { get; set; }
        public SpaceDiagnosticsReport SpaceDiagnostics { get; set; }
        public CleanupPreview CleanupPreview { get; set; }
        public CleanupRehearsal LatestRehearsal { get; set; }
        public Snapshot SnapshotBefore { get; set; }
        public Snapshot SnapshotAfter { get; set; }
        public SnapshotDiff SnapshotDiff { get; set; }
        public SnapshotHistory History { get; set; }
        public string SnapshotLoadWarning { get; set; }

        public DiagnosticReportData()
        {
            GeneratedAt = DateTime.Now;
        }
    }

    internal sealed class DiagnosticExportOptions
    {
        public bool RedactUserPaths { get; set; }
        public string UserNameOverride { get; set; }
        public string UserProfileOverride { get; set; }
        public int MaxDirectories { get; set; }
        public int MaxLargeFiles { get; set; }

        public DiagnosticExportOptions()
        {
            RedactUserPaths = true;
            MaxDirectories = 30;
            MaxLargeFiles = 20;
        }
    }

    internal static class DiagnosticReportExporter
    {
        public static string RedactText(string text, DiagnosticExportOptions options)
        {
            if (String.IsNullOrEmpty(text)) return text ?? "";
            if (options != null && !options.RedactUserPaths) return text;

            var names = new List<string>();
            var profiles = new List<string>();
            bool hasOverride = options != null &&
                (!String.IsNullOrWhiteSpace(options.UserNameOverride) ||
                 !String.IsNullOrWhiteSpace(options.UserProfileOverride));

            if (hasOverride)
            {
                if (!String.IsNullOrWhiteSpace(options.UserNameOverride))
                    AddDistinct(names, options.UserNameOverride.Trim());
                if (!String.IsNullOrWhiteSpace(options.UserProfileOverride))
                {
                    var profile = options.UserProfileOverride.Trim().TrimEnd('\\', '/');
                    AddDistinct(profiles, profile);
                    AddDistinct(names, LastPathSegment(profile));
                }
            }
            else
            {
                AddDistinct(names, Environment.UserName);
                var envProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!String.IsNullOrWhiteSpace(envProfile))
                {
                    var profile = envProfile.Trim().TrimEnd('\\', '/');
                    AddDistinct(profiles, profile);
                    AddDistinct(names, LastPathSegment(profile));
                }
            }

            var expandedProfiles = new List<string>();
            for (int i = 0; i < profiles.Count; i++)
            {
                AddDistinct(expandedProfiles, profiles[i]);
                var shortProfile = TryGetShortPath(profiles[i]);
                if (!String.IsNullOrWhiteSpace(shortProfile))
                {
                    AddDistinct(expandedProfiles, shortProfile);
                    AddDistinct(names, LastPathSegment(shortProfile));
                }
            }

            string result = text;
            // A profile leaf can include spaces. Match the whole segment before considering known aliases.
            const string usersSegment = @"([A-Za-z]:[\\/]Users[\\/])(?!(?:<USER>|Public|Default|Default User|All Users)(?:[\\/]|$))(?:(?![A-Za-z]:[\\/])[^\\/\r\n""<>|:])+";
            result = Regex.Replace(result, usersSegment, "$1<USER>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var profile in expandedProfiles)
            {
                if (String.IsNullOrWhiteSpace(profile)) continue;
                var trimmedProfile = profile.Trim().TrimEnd('\\', '/');
                if (trimmedProfile.Length < 4) continue;
                int sep = trimmedProfile.LastIndexOfAny(new[] { '\\', '/' });
                if (sep < 1) continue;
                var parent = trimmedProfile.Substring(0, sep);
                var leaf = trimmedProfile.Substring(sep + 1);
                if (String.IsNullOrWhiteSpace(parent) || String.IsNullOrWhiteSpace(leaf)) continue;
                var parentPattern = BuildParentPatternWithShortAliases(parent);
                var leafPattern = BuildShortAliasAlternation(leaf);
                var profilePattern = "(" + parentPattern + @"[\\/])" + leafPattern + @"(?=[\\/]|$|\s|""|'|\)|\]|\||,|;)";
                result = Regex.Replace(result, profilePattern, "$1<USER>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            foreach (var name in names)
            {
                if (String.IsNullOrWhiteSpace(name)) continue;
                var pattern = @"((?:[A-Za-z]:)?[\\/]Users[\\/])" + BuildShortAliasAlternation(name) + @"(?=[\\/]|$|\s|""|'|\)|\]|\||,|;)";
                result = Regex.Replace(result, pattern, "$1<USER>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            return result;
        }

        public static string HtmlEncode(string text)
        {
            if (String.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length + 16);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                switch (ch)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&#39;"); break;
                    default: sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }

        public static void ExportToFile(string filePath, DiagnosticReportData data, DiagnosticExportOptions options = null)
        {
            if (String.IsNullOrWhiteSpace(filePath)) throw new ArgumentNullException("filePath");
            var opts = options ?? new DiagnosticExportOptions();
            var ext = Path.GetExtension(filePath) ?? "";
            bool isHtml = ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);
            string content = isHtml ? ToHtml(data, opts) : ToMarkdown(data, opts);
            var folder = Path.GetDirectoryName(filePath);
            if (!String.IsNullOrEmpty(folder) && !Directory.Exists(folder))
                Directory.CreateDirectory(folder);
            File.WriteAllText(filePath, content, new UTF8Encoding(false));
        }

        public static string ToMarkdown(DiagnosticReportData data, DiagnosticExportOptions options = null)
        {
            var report = data ?? new DiagnosticReportData();
            var opts = options ?? new DiagnosticExportOptions();
            var generated = report.GeneratedAt == default(DateTime) ? DateTime.Now : report.GeneratedAt;
            var sb = new StringBuilder();

            sb.AppendLine("# DiskDesk 只读磁盘诊断报告");
            sb.AppendLine();
            sb.AppendLine("- 生成时间：" + generated.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("- 目标盘符：" + (String.IsNullOrWhiteSpace(report.TargetDrive) ? "未指定" : MdCell(report.TargetDrive, opts)));
            sb.AppendLine("- 路径脱敏：" + (opts.RedactUserPaths ? "已开启（用户目录名替换为 <USER>）" : "未开启（保留原始路径）"));
            sb.AppendLine("- 模式声明：100% 本地只读导出，未执行任何文件修改、清理或注册表/环境变量写入。");
            sb.AppendLine();

            // 1. Volumes
            sb.AppendLine("## 1. 卷容量概览");
            sb.AppendLine();
            if (report.Volumes == null || report.Volumes.Count == 0)
            {
                sb.AppendLine("尚未读取本机固定卷容量信息。");
            }
            else
            {
                sb.AppendLine("| 盘符 | 卷标 | 文件系统 | 总容量 | 已用 | 剩余 | 使用率 |");
                sb.AppendLine("| :--- | :--- | :--- | ---: | ---: | ---: | ---: |");
                foreach (var v in report.Volumes)
                {
                    var label = String.IsNullOrWhiteSpace(v.Label) ? "本地磁盘" : v.Label;
                    sb.AppendLine("| " + MdCode(v.Root, opts) + " | " + MdCell(label, opts) + " | " + MdCell(v.Format ?? "—", opts) +
                        " | " + Units.Size(v.Total) + " | " + Units.Size(Math.Max(0, v.Total - v.Free)) + " | " +
                        Units.Size(v.Free) + " | " + v.UsedPercent.ToString("F1") + "% |");
                }
            }
            sb.AppendLine();

            // 2. Partition Layout
            sb.AppendLine("## 2. 磁盘分区布局摘要");
            sb.AppendLine();
            if (report.Layout == null || report.Layout.Disks.Count == 0)
            {
                sb.AppendLine("尚未读取磁盘分区布局（可在「磁盘分区」页点击刷新读取）。");
            }
            else
            {
                sb.AppendLine("- 读取时间：" + report.Layout.ReadAt.ToString("yyyy-MM-dd HH:mm:ss"));
                if (report.Layout.SystemExtension != null && !String.IsNullOrWhiteSpace(report.Layout.SystemExtension.Detail))
                    sb.AppendLine("- 系统盘扩展条件：" + MdCell(report.Layout.SystemExtension.Detail, opts));
                sb.AppendLine();
                foreach (var disk in report.Layout.Disks)
                {
                    sb.AppendLine("### 磁盘 " + disk.Number + " · " + MdCell(SnapshotStore.Known(disk.Name), opts) +
                        " (" + MdCell(disk.StyleName, opts) + " · " + Units.Size(disk.Bytes) + ")");
                    sb.AppendLine();
                    var segments = DiskLayout.Segments(disk);
                    if (segments.Count == 0)
                    {
                        sb.AppendLine("无可见分区或未分配区段。");
                    }
                    else
                    {
                        sb.AppendLine("| 区段 | 盘符 | 类型 | 大小 |");
                        sb.AppendLine("| :--- | :--- | :--- | ---: |");
                        foreach (var seg in segments)
                        {
                            var title = seg.IsGap ? "未分配（估算）" : "分区 " + seg.Partition.Number;
                            var letter = seg.IsGap || String.IsNullOrWhiteSpace(seg.Partition.Letter) ? "—" : seg.Partition.Letter;
                            var type = seg.IsGap ? "未分配" : seg.Partition.Type;
                            sb.AppendLine("| " + MdCell(title, opts) + " | " + MdCell(letter, opts) + " | " +
                                MdCell(type, opts) + " | " + Units.Size(seg.Bytes) + " |");
                        }
                    }
                    sb.AppendLine();
                }
            }
            sb.AppendLine();

            // 3. Directory Usage Top
            sb.AppendLine("## 3. 目录占用 Top " + Math.Max(1, opts.MaxDirectories));
            sb.AppendLine();
            var topDirs = TopDirectories(report.Scan, opts.MaxDirectories);
            if (report.Scan == null || report.Scan.Tree == null)
            {
                sb.AppendLine("尚未执行磁盘扫描，暂无目录占用树数据。");
            }
            else
            {
                sb.AppendLine("- 扫描模式：" + MdCell(report.Scan.Mode ?? "—", opts) +
                    " · 范围：" + MdCode(report.Scan.Root, opts) +
                    " · 总文件：" + report.Scan.FileCount.ToString("N0") +
                    " · 跳过链接/云占位：" + report.Scan.LinkCount.ToString("N0") +
                    " · 无法读取：" + report.Scan.ErrorCount.ToString("N0"));
                sb.AppendLine();
                if (topDirs.Count == 0)
                {
                    sb.AppendLine("已扫描目录内暂无子目录统计。");
                }
                else
                {
                    long rootTotal = Math.Max(1L, report.Scan.Tree.TotalBytes);
                    sb.AppendLine("| # | 目录路径 | 逻辑大小 | 文件数 | 占扫描根比例 |");
                    sb.AppendLine("| ---: | :--- | ---: | ---: | ---: |");
                    for (int i = 0; i < topDirs.Count; i++)
                    {
                        var node = topDirs[i];
                        double pct = node.TotalBytes * 100.0 / rootTotal;
                        sb.AppendLine("| " + (i + 1) + " | " + MdCode(node.Path, opts) + " | " +
                            Units.Size(node.TotalBytes) + " | " + node.TotalFileCount.ToString("N0") + " | " + pct.ToString("F1") + "% |");
                    }
                }
            }
            sb.AppendLine();

            // 4. Large Files Top 20
            sb.AppendLine("## 4. 大文件 Top " + Math.Max(1, opts.MaxLargeFiles));
            sb.AppendLine();
            if (report.Scan == null || report.Scan.LargeFiles.Count == 0)
            {
                sb.AppendLine("尚未执行磁盘扫描或未检出大文件记录。");
            }
            else
            {
                var summaries = LargeFileClassifier.Summarize(report.Scan.LargeFiles);
                decimal largeTotal = summaries.Sum(s => s.Bytes);
                if (summaries.Count > 0)
                {
                    sb.AppendLine("### 大文件分类分布摘要（已采集 " + report.Scan.LargeFiles.Count + " 个大文件，合计 " + Units.TotalSize(largeTotal) + "）");
                    sb.AppendLine();
                    sb.AppendLine("| 类别 | 文件数 | 总大小 | 占比 |");
                    sb.AppendLine("| :--- | ---: | ---: | ---: |");
                    foreach (var s in summaries)
                    {
                        sb.AppendLine("| " + MdCell(s.Category, opts) + " | " + s.Count.ToString("N0") + " | " + MdCell(s.Size, opts) + " | " + MdCell(s.ShareText, opts) + " |");
                    }
                    sb.AppendLine();
                }

                var files = report.Scan.LargeFiles.Take(Math.Max(1, opts.MaxLargeFiles)).ToList();
                sb.AppendLine("### 大文件明细");
                sb.AppendLine();
                sb.AppendLine("| # | 文件名 | 类别 | 大小 | 路径 |");
                sb.AppendLine("| ---: | :--- | :--- | ---: | :--- |");
                for (int i = 0; i < files.Count; i++)
                {
                    var f = files[i];
                    var cat = LargeFileClassifier.Classify(f.Path ?? f.Name);
                    sb.AppendLine("| " + (i + 1) + " | " + MdCell(f.Name, opts) + " | " + MdCell(cat, opts) + " | " + MdCell(f.Size, opts) + " | " + MdCode(f.Path, opts) + " |");
                }
            }
            sb.AppendLine();

            // 5. Space Diagnostics & Known User Folders
            sb.AppendLine("## 5. 「空间大户」诊断清单与已知用户文件夹状态");
            sb.AppendLine();
            if (report.SpaceDiagnostics == null)
            {
                sb.AppendLine("尚未执行「空间大户」只读诊断。");
            }
            else
            {
                sb.AppendLine("- 检测时间：" + report.SpaceDiagnostics.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss") +
                    " · 合计约 " + Units.TotalSize(report.SpaceDiagnostics.TotalBytes) +
                    " · 跳过链接/云占位 " + report.SpaceDiagnostics.SkippedLinks.ToString("N0") + " 处");
                sb.AppendLine();
                sb.AppendLine("### 常见空间大户");
                sb.AppendLine();
                if (report.SpaceDiagnostics.Items.Count == 0)
                {
                    sb.AppendLine("未命中常见空间大户。");
                }
                else
                {
                    sb.AppendLine("| 项目 | 分类 | 大小 | 路径 | 安全建议 |");
                    sb.AppendLine("| :--- | :--- | ---: | :--- | :--- |");
                    foreach (var item in report.SpaceDiagnostics.Items)
                    {
                        var advice = item.Advice ?? "";
                        if (item.Category == SpaceHogCategory.VirtualDisk)
                            advice = item.AllocationLabel + "。 " + advice;
                        if (item.Category != SpaceHogCategory.VirtualDisk && !String.IsNullOrWhiteSpace(item.SuggestedCommand))
                            advice += "（命令：" + item.SuggestedCommand + "）";
                        sb.AppendLine("| " + MdCell(item.Name, opts) + " | " + MdCell(item.CategoryLabel, opts) + " | " +
                            MdCell(item.Size, opts) + " | " + MdCode(item.Path, opts) + " | " + MdCell(advice, opts) + " |");
                    }
                }
                sb.AppendLine();

                sb.AppendLine("### 系统盘已知用户文件夹（只读诊断）");
                sb.AppendLine();
                if (report.SpaceDiagnostics.UserFolders.Count == 0)
                {
                    sb.AppendLine("当前诊断卷非系统盘，或未检测到用户个人文件夹。");
                }
                else
                {
                    sb.AppendLine("| 文件夹 | 状态 | 大小 | 路径 | 迁移引导 |");
                    sb.AppendLine("| :--- | :--- | ---: | :--- | :--- |");
                    foreach (var folder in report.SpaceDiagnostics.UserFolders)
                    {
                        string status = !folder.OnSystemDrive ? "已位于其他盘" : folder.SkippedAsLink ? "重解析/云占位已跳过" : "仍在系统盘";
                        string size = (folder.OnSystemDrive && !folder.SkippedAsLink) ? folder.Size : "—";
                        sb.AppendLine("| " + MdCell(folder.Name, opts) + " | " + status + " | " + size + " | " +
                            MdCode(folder.Path, opts) + " | " + MdCell(folder.Advice, opts) + " |");
                    }
                }
            }
            sb.AppendLine();

            // 6. Cleanup Preview & Rehearsal
            sb.AppendLine("## 6. 最近一次清理预览与演练估算摘要");
            sb.AppendLine();
            if (report.CleanupPreview == null && report.LatestRehearsal == null)
            {
                sb.AppendLine("尚未生成清理预览或只读演练记录。");
            }
            else
            {
                if (report.CleanupPreview != null)
                {
                    decimal totalCleanable = report.CleanupPreview.Items.Sum(i => (decimal)i.Bytes);
                    sb.AppendLine("### 清理候选预览（合计 " + Units.TotalSize(totalCleanable) + "）");
                    sb.AppendLine();
                    var activeItems = report.CleanupPreview.Items.Where(i => i.Count > 0).ToList();
                    if (activeItems.Count == 0)
                    {
                        sb.AppendLine("当前扫描范围内没有可清理的候选缓存或临时文件。");
                    }
                    else
                    {
                        sb.AppendLine("| 项目 | 分类 | 候选数 | 估算大小 | 路径 |");
                        sb.AppendLine("| :--- | :--- | ---: | ---: | :--- |");
                        foreach (var item in activeItems)
                        {
                            sb.AppendLine("| " + MdCell(item.Name, opts) + " | " + MdCell(item.Category ?? "—", opts) + " | " +
                                item.Count.ToString("N0") + " | " + MdCell(item.Size, opts) + " | " + MdCode(item.Path, opts) + " |");
                        }
                    }
                    sb.AppendLine();
                }

                if (report.LatestRehearsal != null)
                {
                    var r = report.LatestRehearsal;
                    sb.AppendLine("### 最近只读演练结果");
                    sb.AppendLine();
                    sb.AppendLine("- 演练时间：" + r.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss") +
                        " · 目标盘：" + MdCode(r.Drive, opts) +
                        " · 选中 " + r.Selected + " 项 · 通过校验 " + r.Eligible + " 项（约 " + Units.Size(r.EligibleBytes) + "）· 跳过 " + r.Skipped + " 项");
                    if (r.Details.Count > 0)
                    {
                        sb.AppendLine();
                        foreach (var line in r.Details.Take(20))
                            sb.AppendLine("- " + MdCell(line, opts));
                    }
                    sb.AppendLine();
                }
            }
            sb.AppendLine();

            // 7. Snapshot Diff
            sb.AppendLine("## 7. 最近两次环境快照变化摘要");
            sb.AppendLine();
            if (report.SnapshotBefore == null || report.SnapshotAfter == null)
            {
                sb.AppendLine(!String.IsNullOrWhiteSpace(report.SnapshotLoadWarning)
                    ? MdCell(report.SnapshotLoadWarning, opts)
                    : "本地少于两份环境快照，暂无对比差异摘要。");
            }
            else
            {
                var diff = report.SnapshotDiff ?? SnapshotStore.CompareDetailed(report.SnapshotBefore, report.SnapshotAfter);
                sb.AppendLine("- 基准快照：" + report.SnapshotBefore.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("- 较新快照：" + report.SnapshotAfter.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine();
                if (diff.GeneralChanges != null && diff.GeneralChanges.Count > 0)
                {
                    sb.AppendLine("### 系统、硬件与分区变化");
                    sb.AppendLine();
                    foreach (var line in diff.GeneralChanges)
                        sb.AppendLine("- " + MdCell(line, opts));
                    sb.AppendLine();
                }
                if (diff.VolumeChanges.Count > 0)
                {
                    sb.AppendLine("### 卷容量变化");
                    sb.AppendLine();
                    foreach (var line in diff.VolumeChanges)
                        sb.AppendLine("- " + MdCell(line, opts));
                    sb.AppendLine();
                }
                if (diff.AppChanges.Count > 0)
                {
                    sb.AppendLine("### 软件安装与版本变化（最多 30 条）");
                    sb.AppendLine();
                    foreach (var line in diff.AppChanges.Take(30))
                        sb.AppendLine("- " + MdCell(line, opts));
                    sb.AppendLine();
                }
                if (!diff.HasDirectorySummaries)
                {
                    sb.AppendLine(MdCell(diff.DirectoryNotice ?? "旧版快照不含目录摘要，仅展示卷与软件差异。", opts));
                }
                else
                {
                    if (!String.IsNullOrWhiteSpace(diff.DirectoryNotice))
                    {
                        sb.AppendLine("- 目录对比提示：" + MdCell(diff.DirectoryNotice, opts));
                        sb.AppendLine();
                    }
                    AppendMarkdownDeltaGroup(sb, "体积暴涨目录", diff.SurgingDirectories, opts);
                    AppendMarkdownDeltaGroup(sb, "新进入前 200 目录（原体积未收录/低于门槛）", diff.AddedLargeDirectories, opts);
                    AppendMarkdownDeltaGroup(sb, "明显缩减目录", diff.ShrunkDirectories, opts);
                    AppendMarkdownDeltaGroup(sb, "移出前 200 目录（本次未收录）", diff.ExitedLargeDirectories, opts);
                }
            }
            sb.AppendLine();

            AppendHistory(sb, report, opts, false);

            // 8. Disk Health (SMART)
            sb.AppendLine("## 8. 磁盘健康（SMART）");
            sb.AppendLine();
            if (report.DiskHealth == null)
            {
                sb.AppendLine("尚未执行磁盘健康（SMART）只读检测（可在「磁盘健康」页检测后导出）。");
            }
            else
            {
                sb.AppendLine("- 检测时间：" + report.DiskHealth.CheckedAt.ToString("yyyy-MM-dd HH:mm:ss") +
                    " · 物理磁盘数：" + report.DiskHealth.Disks.Count);
                if (!String.IsNullOrWhiteSpace(report.DiskHealth.Notice))
                    sb.AppendLine("- 提示：" + MdCell(report.DiskHealth.Notice, opts));
                sb.AppendLine();
                if (report.DiskHealth.Disks.Count == 0)
                {
                    sb.AppendLine("未读取到物理磁盘健康记录。");
                }
                else
                {
                    sb.AppendLine("| 磁盘 | 接口 / 介质 | 容量 | 状态 | 温度 | 通电时长 | 磨损度 | 读写错误 | 介质错误 | 说明与建议 |");
                    sb.AppendLine("| :--- | :--- | ---: | :--- | ---: | ---: | ---: | :--- | ---: | :--- |");
                    foreach (var d in report.DiskHealth.Disks)
                    {
                        var diskName = (String.IsNullOrWhiteSpace(d.DeviceId) ? "" : "磁盘 " + d.DeviceId + " · ") + d.FriendlyName;
                        var busMedia = d.BusType + " / " + d.MediaType;
                        var noteParts = new List<string>();
                        if (d.RiskReasons.Count > 0) noteParts.Add(String.Join("；", d.RiskReasons.ToArray()));
                        if (!String.IsNullOrEmpty(d.DataSourceNote)) noteParts.Add(d.DataSourceNote);
                        if (!String.IsNullOrEmpty(d.DegradedReason)) noteParts.Add(d.DegradedReason);
                        if (!String.IsNullOrEmpty(d.Advice)) noteParts.Add(d.Advice);
                        sb.AppendLine("| " + MdCell(diskName, opts) + " | " + MdCell(busMedia, opts) + " | " + MdCell(d.Size, opts) +
                            " | " + MdCell(d.StatusLabel, opts) + " | " + MdCell(d.TemperatureDisplay, opts) + " | " +
                            MdCell(d.PowerOnDisplay, opts) + " | " + MdCell(d.WearDisplay, opts) + " | " +
                            MdCell(d.ErrorsDisplay, opts) + " | " + MdCell(d.MediaErrorsDisplay, opts) + " | " +
                            MdCell(String.Join(" · ", noteParts.ToArray()), opts) + " |");
                    }
                }
            }

            return sb.ToString();
        }

        public static string ToHtml(DiagnosticReportData data, DiagnosticExportOptions options = null)
        {
            var report = data ?? new DiagnosticReportData();
            var opts = options ?? new DiagnosticExportOptions();
            var generated = report.GeneratedAt == default(DateTime) ? DateTime.Now : report.GeneratedAt;
            var sb = new StringBuilder();

            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang=\"zh-CN\">");
            sb.AppendLine("<head>");
            sb.AppendLine("<meta charset=\"utf-8\">");
            sb.AppendLine("<title>DiskDesk 只读磁盘诊断报告</title>");
            sb.AppendLine("<style>");
            sb.AppendLine("body{font-family:\"Segoe UI\",\"Microsoft YaHei\",sans-serif;background:#f4f7fb;color:#1f2937;margin:0;padding:28px;line-height:1.55;}");
            sb.AppendLine(".wrap{max-width:1040px;margin:0 auto;}");
            sb.AppendLine(".header{background:linear-gradient(135deg,#1d4ed8,#2563eb);color:#fff;padding:24px 28px;border-radius:14px;margin-bottom:20px;}");
            sb.AppendLine(".header h1{margin:0 0 8px 0;font-size:24px;}");
            sb.AppendLine(".meta{font-size:13px;opacity:.92;}");
            sb.AppendLine(".card{background:#fff;border:1px solid #e2e8f0;border-radius:12px;padding:18px 22px;margin-bottom:16px;}");
            sb.AppendLine(".card h2{margin:0 0 12px 0;font-size:18px;color:#0f172a;border-bottom:1px solid #eef2f7;padding-bottom:8px;}");
            sb.AppendLine(".card h3{margin:14px 0 8px 0;font-size:15px;color:#334155;}");
            sb.AppendLine(".muted{color:#64748b;font-size:13px;}");
            sb.AppendLine(".pill{display:inline-block;padding:2px 8px;border-radius:999px;font-size:12px;background:#e0f2fe;color:#0369a1;font-weight:600;}");
            sb.AppendLine(".pill-warn{background:#fef3c7;color:#92400e;}");
            sb.AppendLine(".pill-ok{background:#dcfce7;color:#166534;}");
            sb.AppendLine(".pill-danger{background:#fee2e2;color:#991b1b;}");
            sb.AppendLine(".pill-neutral{background:#e2e8f0;color:#334155;}");
            sb.AppendLine("table{width:100%;border-collapse:collapse;margin-top:8px;font-size:13px;}");
            sb.AppendLine("th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #e2e8f0;vertical-align:top;word-break:break-all;}");
            sb.AppendLine("th{background:#f8fafc;color:#475569;font-weight:600;}");
            sb.AppendLine("td.num,th.num{text-align:right;white-space:nowrap;word-break:normal;}");
            sb.AppendLine("code{font-family:Consolas,\"Courier New\",monospace;background:#f1f5f9;padding:1px 5px;border-radius:4px;font-size:12px;}");
            sb.AppendLine("ul{margin:6px 0 0 18px;padding:0;font-size:13px;}");
            sb.AppendLine("</style>");
            sb.AppendLine("</head>");
            sb.AppendLine("<body>");
            sb.AppendLine("<div class=\"wrap\">");

            sb.AppendLine("<div class=\"header\">");
            sb.AppendLine("<h1>DiskDesk 只读磁盘诊断报告</h1>");
            sb.AppendLine("<div class=\"meta\">生成时间：" + SafeHtml(generated.ToString("yyyy-MM-dd HH:mm:ss"), opts) +
                " · 目标盘符：" + (String.IsNullOrWhiteSpace(report.TargetDrive) ? "未指定" : SafeHtml(report.TargetDrive, opts)) +
                " · 路径脱敏：" + (opts.RedactUserPaths ? "已开启 (&lt;USER&gt;)" : "未开启") + "</div>");
            sb.AppendLine("<div class=\"meta\">声明：100% 本地只读导出，未对文件、分区、环境变量或注册表做任何修改。</div>");
            sb.AppendLine("</div>");

            // 1. Volumes
            sb.AppendLine("<div class=\"card\"><h2>1. 卷容量概览</h2>");
            if (report.Volumes == null || report.Volumes.Count == 0)
            {
                sb.AppendLine("<p class=\"muted\">尚未读取本机固定卷容量信息。</p>");
            }
            else
            {
                sb.AppendLine("<table><thead><tr><th>盘符</th><th>卷标</th><th>文件系统</th><th class=\"num\">总容量</th><th class=\"num\">已用</th><th class=\"num\">剩余</th><th class=\"num\">使用率</th></tr></thead><tbody>");
                foreach (var v in report.Volumes)
                {
                    var label = String.IsNullOrWhiteSpace(v.Label) ? "本地磁盘" : v.Label;
                    sb.AppendLine("<tr><td><code>" + SafeHtml(v.Root, opts) + "</code></td><td>" + SafeHtml(label, opts) +
                        "</td><td>" + SafeHtml(v.Format ?? "—", opts) + "</td><td class=\"num\">" + Units.Size(v.Total) +
                        "</td><td class=\"num\">" + Units.Size(Math.Max(0, v.Total - v.Free)) + "</td><td class=\"num\">" +
                        Units.Size(v.Free) + "</td><td class=\"num\">" + v.UsedPercent.ToString("F1") + "%</td></tr>");
                }
                sb.AppendLine("</tbody></table>");
            }
            sb.AppendLine("</div>");

            // 2. Partition Layout
            sb.AppendLine("<div class=\"card\"><h2>2. 磁盘分区布局摘要</h2>");
            if (report.Layout == null || report.Layout.Disks.Count == 0)
            {
                sb.AppendLine("<p class=\"muted\">尚未读取磁盘分区布局（可在「磁盘分区」页点击刷新读取）。</p>");
            }
            else
            {
                sb.AppendLine("<p class=\"muted\">读取时间：" + SafeHtml(report.Layout.ReadAt.ToString("yyyy-MM-dd HH:mm:ss"), opts) + "</p>");
                if (report.Layout.SystemExtension != null && !String.IsNullOrWhiteSpace(report.Layout.SystemExtension.Detail))
                    sb.AppendLine("<p>系统盘扩展条件：" + SafeHtml(report.Layout.SystemExtension.Detail, opts) + "</p>");
                foreach (var disk in report.Layout.Disks)
                {
                    sb.AppendLine("<h3>磁盘 " + disk.Number + " · " + SafeHtml(SnapshotStore.Known(disk.Name), opts) +
                        " (" + SafeHtml(disk.StyleName, opts) + " · " + Units.Size(disk.Bytes) + ")</h3>");
                    var segments = DiskLayout.Segments(disk);
                    if (segments.Count == 0)
                    {
                        sb.AppendLine("<p class=\"muted\">无可见分区或未分配区段。</p>");
                    }
                    else
                    {
                        sb.AppendLine("<table><thead><tr><th>区段</th><th>盘符</th><th>类型</th><th class=\"num\">大小</th></tr></thead><tbody>");
                        foreach (var seg in segments)
                        {
                            var title = seg.IsGap ? "未分配（估算）" : "分区 " + seg.Partition.Number;
                            var letter = seg.IsGap || String.IsNullOrWhiteSpace(seg.Partition.Letter) ? "—" : seg.Partition.Letter;
                            var type = seg.IsGap ? "未分配" : seg.Partition.Type;
                            sb.AppendLine("<tr><td>" + SafeHtml(title, opts) + "</td><td>" + SafeHtml(letter, opts) +
                                "</td><td>" + SafeHtml(type, opts) + "</td><td class=\"num\">" + Units.Size(seg.Bytes) + "</td></tr>");
                        }
                        sb.AppendLine("</tbody></table>");
                    }
                }
            }
            sb.AppendLine("</div>");

            // 3. Directory Usage Top
            sb.AppendLine("<div class=\"card\"><h2>3. 目录占用 Top " + Math.Max(1, opts.MaxDirectories) + "</h2>");
            var topDirs = TopDirectories(report.Scan, opts.MaxDirectories);
            if (report.Scan == null || report.Scan.Tree == null)
            {
                sb.AppendLine("<p class=\"muted\">尚未执行磁盘扫描，暂无目录占用树数据。</p>");
            }
            else
            {
                sb.AppendLine("<p class=\"muted\">扫描模式：" + SafeHtml(report.Scan.Mode ?? "—", opts) +
                    " · 范围：<code>" + SafeHtml(report.Scan.Root, opts) + "</code> · 总文件：" + report.Scan.FileCount.ToString("N0") +
                    " · 跳过链接/云占位：" + report.Scan.LinkCount.ToString("N0") + " · 无法读取：" + report.Scan.ErrorCount.ToString("N0") + "</p>");
                if (topDirs.Count == 0)
                {
                    sb.AppendLine("<p class=\"muted\">已扫描目录内暂无子目录统计。</p>");
                }
                else
                {
                    long rootTotal = Math.Max(1L, report.Scan.Tree.TotalBytes);
                    sb.AppendLine("<table><thead><tr><th class=\"num\">#</th><th>目录路径</th><th class=\"num\">逻辑大小</th><th class=\"num\">文件数</th><th class=\"num\">占比</th></tr></thead><tbody>");
                    for (int i = 0; i < topDirs.Count; i++)
                    {
                        var node = topDirs[i];
                        double pct = node.TotalBytes * 100.0 / rootTotal;
                        sb.AppendLine("<tr><td class=\"num\">" + (i + 1) + "</td><td><code>" + SafeHtml(node.Path, opts) +
                            "</code></td><td class=\"num\">" + Units.Size(node.TotalBytes) + "</td><td class=\"num\">" +
                            node.TotalFileCount.ToString("N0") + "</td><td class=\"num\">" + pct.ToString("F1") + "%</td></tr>");
                    }
                    sb.AppendLine("</tbody></table>");
                }
            }
            sb.AppendLine("</div>");

            // 4. Large Files Top 20
            sb.AppendLine("<div class=\"card\"><h2>4. 大文件 Top " + Math.Max(1, opts.MaxLargeFiles) + "</h2>");
            if (report.Scan == null || report.Scan.LargeFiles.Count == 0)
            {
                sb.AppendLine("<p class=\"muted\">尚未执行磁盘扫描或未检出大文件记录。</p>");
            }
            else
            {
                var summaries = LargeFileClassifier.Summarize(report.Scan.LargeFiles);
                decimal largeTotal = summaries.Sum(s => s.Bytes);
                if (summaries.Count > 0)
                {
                    sb.AppendLine("<h3>大文件分类分布摘要（已采集 " + report.Scan.LargeFiles.Count + " 个大文件，合计 " + Units.TotalSize(largeTotal) + "）</h3>");
                    sb.AppendLine("<table><thead><tr><th>类别</th><th class=\"num\">文件数</th><th class=\"num\">总大小</th><th class=\"num\">占比</th></tr></thead><tbody>");
                    foreach (var s in summaries)
                    {
                        sb.AppendLine("<tr><td><span class=\"pill\">" + SafeHtml(s.Category, opts) + "</span></td><td class=\"num\">" +
                            s.Count.ToString("N0") + "</td><td class=\"num\">" + SafeHtml(s.Size, opts) +
                            "</td><td class=\"num\">" + SafeHtml(s.ShareText, opts) + "</td></tr>");
                    }
                    sb.AppendLine("</tbody></table>");
                }

                var files = report.Scan.LargeFiles.Take(Math.Max(1, opts.MaxLargeFiles)).ToList();
                sb.AppendLine("<h3>大文件明细</h3>");
                sb.AppendLine("<table><thead><tr><th class=\"num\">#</th><th>文件名</th><th>类别</th><th class=\"num\">大小</th><th>路径</th></tr></thead><tbody>");
                for (int i = 0; i < files.Count; i++)
                {
                    var f = files[i];
                    var cat = LargeFileClassifier.Classify(f.Path ?? f.Name);
                    sb.AppendLine("<tr><td class=\"num\">" + (i + 1) + "</td><td>" + SafeHtml(f.Name, opts) +
                        "</td><td><span class=\"pill\">" + SafeHtml(cat, opts) + "</span></td><td class=\"num\">" +
                        SafeHtml(f.Size, opts) + "</td><td><code>" + SafeHtml(f.Path, opts) + "</code></td></tr>");
                }
                sb.AppendLine("</tbody></table>");
            }
            sb.AppendLine("</div>");

            // 5. Space Diagnostics & Known User Folders
            sb.AppendLine("<div class=\"card\"><h2>5. 「空间大户」诊断清单与已知用户文件夹状态</h2>");
            if (report.SpaceDiagnostics == null)
            {
                sb.AppendLine("<p class=\"muted\">尚未执行「空间大户」只读诊断。</p>");
            }
            else
            {
                sb.AppendLine("<p class=\"muted\">检测时间：" + SafeHtml(report.SpaceDiagnostics.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss"), opts) +
                    " · 合计约 " + Units.TotalSize(report.SpaceDiagnostics.TotalBytes) +
                    " · 跳过链接/云占位 " + report.SpaceDiagnostics.SkippedLinks.ToString("N0") + " 处</p>");
                sb.AppendLine("<h3>常见空间大户</h3>");
                if (report.SpaceDiagnostics.Items.Count == 0)
                {
                    sb.AppendLine("<p class=\"muted\">未命中常见空间大户。</p>");
                }
                else
                {
                    sb.AppendLine("<table><thead><tr><th>项目</th><th>分类</th><th class=\"num\">大小</th><th>路径</th><th>安全建议</th></tr></thead><tbody>");
                    foreach (var item in report.SpaceDiagnostics.Items)
                    {
                        var advice = item.Advice ?? "";
                        if (item.Category == SpaceHogCategory.VirtualDisk)
                            advice = item.AllocationLabel + "。 " + advice;
                        if (item.Category != SpaceHogCategory.VirtualDisk && !String.IsNullOrWhiteSpace(item.SuggestedCommand))
                            advice += "（命令：" + item.SuggestedCommand + "）";
                        sb.AppendLine("<tr><td>" + SafeHtml(item.Name, opts) + "</td><td><span class=\"pill\">" + SafeHtml(item.CategoryLabel, opts) +
                            "</span></td><td class=\"num\">" + SafeHtml(item.Size, opts) + "</td><td><code>" + SafeHtml(item.Path, opts) +
                            "</code></td><td>" + SafeHtml(advice, opts) + "</td></tr>");
                    }
                    sb.AppendLine("</tbody></table>");
                }

                sb.AppendLine("<h3>系统盘已知用户文件夹（只读诊断）</h3>");
                if (report.SpaceDiagnostics.UserFolders.Count == 0)
                {
                    sb.AppendLine("<p class=\"muted\">当前诊断卷非系统盘，或未检测到用户个人文件夹。</p>");
                }
                else
                {
                    sb.AppendLine("<table><thead><tr><th>文件夹</th><th>状态</th><th class=\"num\">大小</th><th>路径</th><th>迁移引导</th></tr></thead><tbody>");
                    foreach (var folder in report.SpaceDiagnostics.UserFolders)
                    {
                        string status = !folder.OnSystemDrive ? "已位于其他盘" : folder.SkippedAsLink ? "重解析/云占位已跳过" : "仍在系统盘";
                        string pillClass = !folder.OnSystemDrive ? "pill pill-ok" : folder.SkippedAsLink ? "pill" : "pill pill-warn";
                        string size = (folder.OnSystemDrive && !folder.SkippedAsLink) ? folder.Size : "—";
                        sb.AppendLine("<tr><td>" + SafeHtml(folder.Name, opts) + "</td><td><span class=\"" + pillClass + "\">" + status +
                            "</span></td><td class=\"num\">" + SafeHtml(size, opts) + "</td><td><code>" + SafeHtml(folder.Path, opts) +
                            "</code></td><td>" + SafeHtml(folder.Advice, opts) + "</td></tr>");
                    }
                    sb.AppendLine("</tbody></table>");
                }
            }
            sb.AppendLine("</div>");

            // 6. Cleanup Preview & Rehearsal
            sb.AppendLine("<div class=\"card\"><h2>6. 最近一次清理预览与演练估算摘要</h2>");
            if (report.CleanupPreview == null && report.LatestRehearsal == null)
            {
                sb.AppendLine("<p class=\"muted\">尚未生成清理预览或只读演练记录。</p>");
            }
            else
            {
                if (report.CleanupPreview != null)
                {
                    decimal totalCleanable = report.CleanupPreview.Items.Sum(i => (decimal)i.Bytes);
                    sb.AppendLine("<h3>清理候选预览（合计 " + Units.TotalSize(totalCleanable) + "）</h3>");
                    var activeItems = report.CleanupPreview.Items.Where(i => i.Count > 0).ToList();
                    if (activeItems.Count == 0)
                    {
                        sb.AppendLine("<p class=\"muted\">当前扫描范围内没有可清理的候选缓存或临时文件。</p>");
                    }
                    else
                    {
                        sb.AppendLine("<table><thead><tr><th>项目</th><th>分类</th><th class=\"num\">候选数</th><th class=\"num\">估算大小</th><th>路径</th></tr></thead><tbody>");
                        foreach (var item in activeItems)
                        {
                            sb.AppendLine("<tr><td>" + SafeHtml(item.Name, opts) + "</td><td>" + SafeHtml(item.Category ?? "—", opts) +
                                "</td><td class=\"num\">" + item.Count.ToString("N0") + "</td><td class=\"num\">" + SafeHtml(item.Size, opts) +
                                "</td><td><code>" + SafeHtml(item.Path, opts) + "</code></td></tr>");
                        }
                        sb.AppendLine("</tbody></table>");
                    }
                }
                if (report.LatestRehearsal != null)
                {
                    var r = report.LatestRehearsal;
                    sb.AppendLine("<h3>最近只读演练结果</h3>");
                    sb.AppendLine("<p>演练时间：" + SafeHtml(r.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss"), opts) +
                        " · 目标盘：<code>" + SafeHtml(r.Drive, opts) + "</code> · 选中 " + r.Selected + " 项 · 通过校验 " + r.Eligible +
                        " 项（约 " + Units.Size(r.EligibleBytes) + "）· 跳过 " + r.Skipped + " 项</p>");
                    if (r.Details.Count > 0)
                    {
                        sb.AppendLine("<ul>");
                        foreach (var line in r.Details.Take(20))
                            sb.AppendLine("<li>" + SafeHtml(line, opts) + "</li>");
                        sb.AppendLine("</ul>");
                    }
                }
            }
            sb.AppendLine("</div>");

            // 7. Snapshot Diff
            sb.AppendLine("<div class=\"card\"><h2>7. 最近两次环境快照变化摘要</h2>");
            if (report.SnapshotBefore == null || report.SnapshotAfter == null)
            {
                sb.AppendLine("<p class=\"muted\">" + (!String.IsNullOrWhiteSpace(report.SnapshotLoadWarning)
                    ? SafeHtml(report.SnapshotLoadWarning, opts)
                    : "本地少于两份环境快照，暂无对比差异摘要。") + "</p>");
            }
            else
            {
                var diff = report.SnapshotDiff ?? SnapshotStore.CompareDetailed(report.SnapshotBefore, report.SnapshotAfter);
                sb.AppendLine("<p class=\"muted\">基准快照：" + report.SnapshotBefore.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") +
                    " → 较新快照：" + report.SnapshotAfter.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + "</p>");
                if (diff.GeneralChanges != null && diff.GeneralChanges.Count > 0)
                {
                    sb.AppendLine("<h3>系统、硬件与分区变化</h3><ul>");
                    foreach (var line in diff.GeneralChanges)
                        sb.AppendLine("<li>" + SafeHtml(line, opts) + "</li>");
                    sb.AppendLine("</ul>");
                }
                if (diff.VolumeChanges.Count > 0)
                {
                    sb.AppendLine("<h3>卷容量变化</h3><ul>");
                    foreach (var line in diff.VolumeChanges)
                        sb.AppendLine("<li>" + SafeHtml(line, opts) + "</li>");
                    sb.AppendLine("</ul>");
                }
                if (diff.AppChanges.Count > 0)
                {
                    sb.AppendLine("<h3>软件安装与版本变化（最多 30 条）</h3><ul>");
                    foreach (var line in diff.AppChanges.Take(30))
                        sb.AppendLine("<li>" + SafeHtml(line, opts) + "</li>");
                    sb.AppendLine("</ul>");
                }
                if (!diff.HasDirectorySummaries)
                {
                    sb.AppendLine("<p class=\"muted\">" + SafeHtml(diff.DirectoryNotice ?? "旧版快照不含目录摘要，仅展示卷与软件差异。", opts) + "</p>");
                }
                else
                {
                    if (!String.IsNullOrWhiteSpace(diff.DirectoryNotice))
                        sb.AppendLine("<p class=\"muted\">" + SafeHtml(diff.DirectoryNotice, opts) + "</p>");
                    AppendHtmlDeltaGroup(sb, "体积暴涨目录", diff.SurgingDirectories, opts);
                    AppendHtmlDeltaGroup(sb, "新进入前 200 目录（原体积未收录/低于门槛）", diff.AddedLargeDirectories, opts);
                    AppendHtmlDeltaGroup(sb, "明显缩减目录", diff.ShrunkDirectories, opts);
                    AppendHtmlDeltaGroup(sb, "移出前 200 目录（本次未收录）", diff.ExitedLargeDirectories, opts);
                }
            }
            sb.AppendLine("</div>");

            AppendHistory(sb, report, opts, true);

            // 8. Disk Health (SMART)
            sb.AppendLine("<div class=\"card\"><h2>8. 磁盘健康（SMART）</h2>");
            if (report.DiskHealth == null)
            {
                sb.AppendLine("<p class=\"muted\">尚未执行磁盘健康（SMART）只读检测（可在「磁盘健康」页检测后导出）。</p>");
            }
            else
            {
                sb.AppendLine("<p class=\"muted\">检测时间：" + SafeHtml(report.DiskHealth.CheckedAt.ToString("yyyy-MM-dd HH:mm:ss"), opts) +
                    " · 物理磁盘数：" + report.DiskHealth.Disks.Count + "</p>");
                if (!String.IsNullOrWhiteSpace(report.DiskHealth.Notice))
                    sb.AppendLine("<p class=\"muted\">提示：" + SafeHtml(report.DiskHealth.Notice, opts) + "</p>");
                if (report.DiskHealth.Disks.Count == 0)
                {
                    sb.AppendLine("<p class=\"muted\">未读取到物理磁盘健康记录。</p>");
                }
                else
                {
                    sb.AppendLine("<table><thead><tr><th>磁盘</th><th>接口 / 介质</th><th class=\"num\">容量</th><th>状态</th><th class=\"num\">温度</th><th class=\"num\">通电时长</th><th class=\"num\">磨损度</th><th>读写错误</th><th class=\"num\">介质错误</th><th>说明与建议</th></tr></thead><tbody>");
                    foreach (var d in report.DiskHealth.Disks)
                    {
                        var diskName = (String.IsNullOrWhiteSpace(d.DeviceId) ? "" : "磁盘 " + d.DeviceId + " · ") + d.FriendlyName;
                        var busMedia = d.BusType + " / " + d.MediaType;
                        string pillClass = d.Level == DiskHealthLevel.Healthy ? "pill pill-ok"
                            : d.Level == DiskHealthLevel.Warning ? "pill pill-warn"
                            : d.Level == DiskHealthLevel.Critical ? "pill pill-danger" : "pill pill-neutral";
                        var noteParts = new List<string>();
                        if (d.RiskReasons.Count > 0) noteParts.Add(String.Join("；", d.RiskReasons.ToArray()));
                        if (!String.IsNullOrEmpty(d.DataSourceNote)) noteParts.Add(d.DataSourceNote);
                        if (!String.IsNullOrEmpty(d.DegradedReason)) noteParts.Add(d.DegradedReason);
                        if (!String.IsNullOrEmpty(d.Advice)) noteParts.Add(d.Advice);
                        sb.AppendLine("<tr><td>" + SafeHtml(diskName, opts) + "</td><td>" + SafeHtml(busMedia, opts) +
                            "</td><td class=\"num\">" + SafeHtml(d.Size, opts) + "</td><td><span class=\"" + pillClass + "\">" +
                            SafeHtml(d.StatusLabel, opts) + "</span></td><td class=\"num\">" + SafeHtml(d.TemperatureDisplay, opts) +
                            "</td><td class=\"num\">" + SafeHtml(d.PowerOnDisplay, opts) + "</td><td class=\"num\">" +
                            SafeHtml(d.WearDisplay, opts) + "</td><td>" + SafeHtml(d.ErrorsDisplay, opts) + "</td><td class=\"num\">" +
                            SafeHtml(d.MediaErrorsDisplay, opts) + "</td><td>" +
                            SafeHtml(String.Join(" · ", noteParts.ToArray()), opts) + "</td></tr>");
                    }
                    sb.AppendLine("</tbody></table>");
                }
            }
            sb.AppendLine("</div>");

            sb.AppendLine("</div></body></html>");
            return sb.ToString();
        }

        private static List<DirectoryNode> TopDirectories(ScanResult scan, int maxCount)
        {
            return DirectoryQuery.Top(scan == null ? null : scan.Tree, 1, Int32.MaxValue, Math.Max(1, maxCount))
                .Select(item => item.Node).ToList();
        }

        private static void AppendHistory(StringBuilder sb, DiagnosticReportData report, DiagnosticExportOptions opts, bool html)
        {
            var history = report.History;
            if (history == null) return;
            var title = "多期容量趋势 · " + history.Drive + " · 最近 " + SnapshotHistory.Limit + " 份有效快照";
            sb.AppendLine(html ? "<div class=\"card\"><h2>" + SafeHtml(title, opts) + "</h2>" : "## " + MdCell(title, opts));
            if (history.Warning != null && report.SnapshotBefore != null)
                sb.AppendLine(html ? "<p>" + SafeHtml(history.Warning, opts) + "</p>" : MdCell(history.Warning, opts));
            var samples = history.Samples;
            if (samples.Count == 0) sb.AppendLine(html ? "<p>暂无有效容量记录。</p>" : "暂无有效容量记录。");
            else
            {
                if (html && samples.Count > 1)
                {
                    long first = samples.First().At.Ticks;
                    long span = Math.Max(1L, samples.Last().At.Ticks - first);
                    long low = samples.Min(s => s.Used), high = samples.Max(s => s.Used);
                    var coords = samples.Select(s => String.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0:0.##},{1:0.##}", 12 + (s.At.Ticks - first) * 616.0 / span,
                        high == low ? 60 : 10 + (high - s.Used) * 100.0 / (high - low)));
                    sb.AppendLine("<svg viewBox=\"0 0 640 120\" role=\"img\" aria-label=\"各期已用容量，按时间排列\">" +
                        "<polyline stroke=\"#2467ae\" stroke-width=\"3\" fill=\"none\" points=\"" +
                        String.Join(" ", coords) + "\"/></svg>");
                }
                sb.AppendLine(html ? "<table><thead><tr><th>采集时间</th><th>已用</th><th>剩余</th><th>总容量</th></tr></thead><tbody>" :
                    "\n| 采集时间 | 已用 | 剩余 | 总容量 |\n| :--- | ---: | ---: | ---: |");
                foreach (var point in samples)
                {
                    var values = new[] { point.Label, Units.Size(point.Used), Units.Size(point.Free), Units.Size(point.Total) };
                    sb.AppendLine(html ? "<tr><td>" + String.Join("</td><td>", values.Select(HtmlEncode)) + "</td></tr>" :
                        "| " + String.Join(" | ", values.Select(v => MdCell(v, opts))) + " |");
                }
                sb.AppendLine(html ? "</tbody></table>" : "");
            }
            sb.AppendLine(html ? "<p>" + SafeHtml(history.Scope, opts) + "</p>" : MdCell(history.Scope, opts));
            foreach (var group in new[] { history.Growth, history.Released })
            {
                var heading = group == history.Growth ? SnapshotHistory.GrowthTitle : SnapshotHistory.ReleasedTitle;
                if (group.Count == 0)
                    sb.AppendLine(html ? "<h3>" + heading + "</h3><p>暂无符合条件的变化。</p>" : "\n### " + heading + "\n\n暂无符合条件的变化。");
                else if (html) AppendHtmlDeltaGroup(sb, heading, group, opts);
                else AppendMarkdownDeltaGroup(sb, heading, group, opts);
            }
            sb.AppendLine(html ? "</div>" : "");
        }

        private static void AppendMarkdownDeltaGroup(StringBuilder sb, string title, IReadOnlyList<DirectoryDelta> items, DiagnosticExportOptions opts)
        {
            if (items == null || items.Count == 0) return;
            sb.AppendLine("### " + title);
            sb.AppendLine();
            sb.AppendLine("| 目录路径 | 原大小 | 现大小 | 净变化 |");
            sb.AppendLine("| :--- | ---: | ---: | ---: |");
            foreach (var d in items.Take(15))
            {
                sb.AppendLine("| " + MdCode(d.Path, opts) + " | " + d.BeforeSize + " | " + d.AfterSize + " | " + d.SignedDelta + " |");
            }
            sb.AppendLine();
        }

        private static void AppendHtmlDeltaGroup(StringBuilder sb, string title, IReadOnlyList<DirectoryDelta> items, DiagnosticExportOptions opts)
        {
            if (items == null || items.Count == 0) return;
            sb.AppendLine("<h3>" + HtmlEncode(title) + "</h3>");
            sb.AppendLine("<table><thead><tr><th>目录路径</th><th class=\"num\">原大小</th><th class=\"num\">现大小</th><th class=\"num\">净变化</th></tr></thead><tbody>");
            foreach (var d in items.Take(15))
            {
                sb.AppendLine("<tr><td><code>" + SafeHtml(d.Path, opts) + "</code></td><td class=\"num\">" +
                    HtmlEncode(d.BeforeSize) + "</td><td class=\"num\">" + HtmlEncode(d.AfterSize) +
                    "</td><td class=\"num\">" + HtmlEncode(d.SignedDelta) + "</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        private static string SafeText(string raw, DiagnosticExportOptions opts)
        {
            return RedactText(raw ?? "", opts);
        }

        private static string SafeHtml(string raw, DiagnosticExportOptions opts)
        {
            return HtmlEncode(SafeText(raw, opts));
        }

        private static string MdCell(string raw, DiagnosticExportOptions opts)
        {
            var text = SafeText(raw, opts).Replace("\r", " ").Replace("\n", " ");
            return Regex.Replace(text, @"([&\\\x60*_\[\]|~<>])", @"\$1");
        }

        private static string MdCode(string raw, DiagnosticExportOptions opts)
        {
            var clean = SafeText(raw, opts).Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");
            if (clean.Length == 0) return "—";
            int longest = 0;
            foreach (Match run in Regex.Matches(clean, "\x60+")) longest = Math.Max(longest, run.Length);
            string fence = new string('\x60', longest + 1);
            return longest == 0 ? fence + clean + fence : fence + " " + clean + " " + fence;
        }

        private static string EscapePathSeparators(string path)
        {
            var sb = new StringBuilder(path.Length * 2);
            for (int i = 0; i < path.Length; i++)
            {
                char ch = path[i];
                if (ch == '\\' || ch == '/')
                    sb.Append(@"[\\/]");
                else
                    sb.Append(Regex.Escape(ch.ToString()));
            }
            return sb.ToString();
        }

        private static string BuildParentPatternWithShortAliases(string parent)
        {
            if (String.IsNullOrEmpty(parent)) return "";
            var normalized = parent.Replace('/', '\\').TrimEnd('\\');
            var parts = normalized.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return EscapePathSeparators(parent);
            var sb = new StringBuilder();
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) sb.Append(@"[\\/]");
                if (i == 0 && parts[i].Length == 2 && parts[i][1] == ':')
                    sb.Append(Regex.Escape(parts[i]));
                else
                    sb.Append(BuildShortAliasAlternation(parts[i]));
            }
            return sb.ToString();
        }

        private static string ShortTildeSuffix(int prefixLength)
        {
            if (prefixLength >= 6) return @"~[1-9]";
            int extra = 6 - prefixLength;
            return extra == 1 ? @"~[1-9]\d?" : @"~[1-9]\d{0," + extra + "}";
        }

        private static string Compact83Chars(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch == ' ' || ch == '.' || ch == ',' || ch == '+' || ch == '=' || ch == '[' || ch == ']' || ch == ';')
                    continue;
                if (ch >= 0x21 && ch <= 0x7E)
                    sb.Append(ch);
            }
            return sb.ToString();
        }

        private static string BuildShortAliasAlternation(string segment)
        {
            var alternatives = new List<string>();
            AddDistinct(alternatives, Regex.Escape(segment));
            bool mayHaveShortAlias = segment.Length > 8 || segment.IndexOf(' ') >= 0 || segment.IndexOf('.') >= 0;
            if (mayHaveShortAlias)
            {
                var compact = Compact83Chars(segment);
                if (compact.Length >= 6)
                {
                    AddDistinct(alternatives, Regex.Escape(compact.Substring(0, 6)) + ShortTildeSuffix(6));
                    AddDistinct(alternatives, Regex.Escape(compact.Substring(0, 5)) + ShortTildeSuffix(5));
                }
                else if (compact.Length >= 2)
                {
                    AddDistinct(alternatives, Regex.Escape(compact) + ShortTildeSuffix(compact.Length));
                }

                int lastDot = segment.LastIndexOf('.');
                if (lastDot > 0 && lastDot < segment.Length - 1)
                {
                    var baseCompact = Compact83Chars(segment.Substring(0, lastDot));
                    var extCompact = Compact83Chars(segment.Substring(lastDot + 1));
                    var extShort = extCompact.Length > 3 ? extCompact.Substring(0, 3) : extCompact;
                    if (baseCompact.Length >= 1 && extShort.Length >= 1)
                    {
                        string extSuffix = @"\." + Regex.Escape(extShort);
                        if (baseCompact.Length >= 6)
                        {
                            AddDistinct(alternatives, Regex.Escape(baseCompact.Substring(0, 6)) + ShortTildeSuffix(6) + extSuffix);
                            AddDistinct(alternatives, Regex.Escape(baseCompact.Substring(0, 5)) + ShortTildeSuffix(5) + extSuffix);
                        }
                        else
                        {
                            AddDistinct(alternatives, Regex.Escape(baseCompact) + ShortTildeSuffix(baseCompact.Length) + extSuffix);
                            if (baseCompact.Length >= 2)
                                AddDistinct(alternatives, Regex.Escape(baseCompact.Substring(0, baseCompact.Length - 1)) + ShortTildeSuffix(baseCompact.Length - 1) + extSuffix);
                        }
                    }
                }
            }
            if (alternatives.Count == 1) return alternatives[0];
            return "(?:" + String.Join("|", alternatives.ToArray()) + ")";
        }

        private static string TryGetShortPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var buffer = new StringBuilder(1024);
                uint len = GetShortPathName(path, buffer, (uint)buffer.Capacity);
                if (len == 0) return null;
                if (len >= buffer.Capacity)
                {
                    buffer = new StringBuilder((int)len + 1);
                    len = GetShortPathName(path, buffer, (uint)buffer.Capacity);
                    if (len == 0 || len >= buffer.Capacity) return null;
                }
                var shortPath = buffer.ToString().TrimEnd('\\', '/');
                if (String.Equals(shortPath, path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return null;
                return shortPath;
            }
            catch (Exception)
            {
                return null;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint bufferLength);

        private static string LastPathSegment(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return "";
            var trimmed = path.Trim().TrimEnd('\\', '/');
            int sep = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            return sep >= 0 ? trimmed.Substring(sep + 1) : trimmed;
        }

        private static void AddDistinct(List<string> list, string candidate)
        {
            if (String.IsNullOrWhiteSpace(candidate)) return;
            if (!list.Any(item => String.Equals(item, candidate, StringComparison.OrdinalIgnoreCase)))
                list.Add(candidate);
        }
    }
}
