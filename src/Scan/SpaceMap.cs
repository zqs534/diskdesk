using System;
using System.Collections.Generic;

namespace DiskDesk
{
    internal struct CategoryWeights
    {
        private string single;
        private long bytes;
        private long[] mixed;

        internal void Add(string category, long amount)
        {
            if (amount <= 0) return;
            if (mixed == null)
            {
                if (single == null || single == category)
                {
                    single = category;
                    bytes = DiskScanner.AddBytes(bytes, amount);
                    return;
                }
                mixed = new long[LargeFileClassifier.Categories.Length];
                mixed[Array.IndexOf(LargeFileClassifier.Categories, single)] = bytes;
            }
            int index = Array.IndexOf(LargeFileClassifier.Categories, category);
            mixed[index] = DiskScanner.AddBytes(mixed[index], amount);
        }

        internal long[] Mixed { get { return mixed; } }

        internal void Merge(long[] weights, string category, long total)
        {
            if (weights == null) Add(category, total);
            else for (int i = 0; i < weights.Length; i++)
                Add(LargeFileClassifier.Categories[i], weights[i]);
        }

        internal long Weight(int index)
        {
            if (mixed != null) return mixed[index];
            return LargeFileClassifier.Categories[index] == single ? bytes : 0;
        }

        internal string Dominant
        {
            get
            {
                if (mixed == null) return single ?? LargeFileClassifier.Other;
                int best = 0;
                for (int i = 1; i < mixed.Length; i++)
                    if (mixed[i] > mixed[best]) best = i;
                return LargeFileClassifier.Categories[best];
            }
        }
    }

    internal sealed class MapTile
    {
        internal DirectoryNode Directory;
        internal string Name, Path, Category;
        internal long Bytes;
        internal double X, Y, Width, Height, Share;
        internal double Area { get { return Width * Height; } }
        internal string Hint
        {
            get
            {
                return Name + "  ·  " + Units.Size(Bytes) + "  ·  " + (Share < 0.0001 ? "<0.01%" : Share.ToString("0.##%"))
                    + (Category == null ? "" : "  ·  " + Category) + Environment.NewLine + Path;
            }
        }
    }

    internal static class SpaceMap
    {
        private const int MaxDirectories = 240;
        private const double MinimumArea = 144;

        internal static List<MapTile> Layout(DirectoryNode node, double width, double height)
        {
            var tiles = new List<MapTile>();
            double surface = width * height;
            if (node == null || node.TotalBytes <= 0 || !(width > 0 && height > 0 && surface > 0) ||
                Double.IsInfinity(surface)) return tiles;

            // Children are sorted by the scanner. Do not allocate one visual or tile per directory.
            long grouped = 0;
            int count = 0;
            foreach (var child in node.Children)
            {
                if (child.TotalBytes <= 0) continue;
                if (tiles.Count >= MaxDirectories || child.TotalBytes * surface / node.TotalBytes < MinimumArea)
                {
                    grouped += child.TotalBytes;
                    count++;
                    continue;
                }
                tiles.Add(new MapTile { Name = child.Name, Path = child.Path, Directory = child,
                    Category = child.DominantCategory ?? LargeFileClassifier.Other, Bytes = child.TotalBytes });
            }
            if (count > 0) tiles.Add(new MapTile { Name = "小目录合计（" + count.ToString("N0") + "）",
                Path = node.Path, Bytes = grouped });
            long remaining = node.SelfBytes;
            for (int i = 0; i < LargeFileClassifier.Categories.Length; i++)
            {
                long amount = node.DirectWeight(i);
                if (amount <= 0) continue;
                string category = LargeFileClassifier.Categories[i];
                tiles.Add(new MapTile { Name = "直接文件 · " + category, Path = node.Path,
                    Category = category, Bytes = amount });
                remaining -= amount;
            }
            if (remaining > 0) tiles.Add(new MapTile { Name = "直接文件", Path = node.Path, Bytes = remaining });
            tiles.Sort((a, b) =>
            {
                int order = b.Bytes.CompareTo(a.Bytes);
                return order != 0 ? order : String.CompareOrdinal(a.Name, b.Name);
            });

            // Squarify each strip along the shorter side, minimizing its worst aspect ratio.
            double total = 0;
            foreach (var tile in tiles) total += tile.Bytes;
            foreach (var tile in tiles) tile.Share = tile.Bytes / total;
            double x = 0, y = 0;
            for (int start = 0; start < tiles.Count; )
            {
                double w = width - x, h = height - y;
                if (w <= 0 || h <= 0) break;
                bool vertical = w >= h;
                double side = Math.Min(w, h);
                double sum = 0, worst = Double.PositiveInfinity;
                int end = start;
                while (end < tiles.Count)
                {
                    double next = sum + tiles[end].Share * surface;
                    double ratio = next * next / (side * side);
                    double score = Math.Max(tiles[start].Share * surface / ratio,
                        ratio / (tiles[end].Share * surface));
                    if (end > start && score > worst) break;
                    sum = next;
                    worst = score;
                    end++;
                }
                double depth = end == tiles.Count ? Math.Max(w, h) : Math.Min(Math.Max(w, h), sum / side);
                double offset = 0;
                for (int i = start; i < end; i++)
                {
                    var tile = tiles[i];
                    double span = Math.Max(0, Math.Min(side - offset, i == end - 1 ? side - offset : tile.Share * surface / depth));
                    tile.X = vertical ? x : x + offset;
                    tile.Y = vertical ? y + offset : y;
                    tile.Width = vertical ? depth : span;
                    tile.Height = vertical ? span : depth;
                    offset += span;
                }
                if (vertical) x += depth; else y += depth;
                start = end;
            }
            return tiles;
        }
    }
}
