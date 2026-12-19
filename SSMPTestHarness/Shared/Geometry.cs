using System;
using System.Collections.Generic;

namespace SSMPTestHarness.Shared;

/// <summary>Pure geometry helpers for the scene map (no Unity; shared with the CLI's selftest).</summary>
internal static class Geometry {
    /// <summary>Douglas-Peucker polyline simplification. Closed polygons should pass the ring without repeating
    /// the first point; the result keeps first and last point.</summary>
    public static List<(float X, float Y)> Simplify(IReadOnlyList<(float X, float Y)> points, float tolerance) {
        if (points.Count <= 2) return new List<(float, float)>(points);
        var keep = new bool[points.Count];
        keep[0] = keep[points.Count - 1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, points.Count - 1));
        while (stack.Count > 0) {
            var (a, b) = stack.Pop();
            float maxD = -1;
            var idx = -1;
            for (var i = a + 1; i < b; i++) {
                var d = SegmentDistance(points[i], points[a], points[b]);
                if (d > maxD) {
                    maxD = d;
                    idx = i;
                }
            }

            if (idx >= 0 && maxD > tolerance) {
                keep[idx] = true;
                stack.Push((a, idx));
                stack.Push((idx, b));
            }
        }

        var result = new List<(float, float)>();
        for (var i = 0; i < points.Count; i++) {
            if (keep[i]) result.Add(points[i]);
        }

        return result;
    }

    public static float SegmentDistance((float X, float Y) p, (float X, float Y) a, (float X, float Y) b) {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-9f) return Dist(p, a);
        var t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2));
        return Dist(p, (a.X + t * dx, a.Y + t * dy));
    }

    private static float Dist((float X, float Y) p, (float X, float Y) q) =>
        (float) Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));

    /// <summary>True if a polygon ring is an axis-aligned rectangle (4 corners after simplification).</summary>
    public static bool IsAxisAlignedBox(IReadOnlyList<(float X, float Y)> ring, float eps, out (float X, float Y, float W, float H) box) {
        box = default;
        if (ring.Count != 4) return false;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var p in ring) {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        foreach (var p in ring) {
            var onX = Math.Abs(p.X - minX) < eps || Math.Abs(p.X - maxX) < eps;
            var onY = Math.Abs(p.Y - minY) < eps || Math.Abs(p.Y - maxY) < eps;
            if (!onX || !onY) return false;
        }

        box = (minX, minY, maxX - minX, maxY - minY);
        return true;
    }

    /// <summary>Round to 2 decimals for compact JSON.</summary>
    public static double R(float v) => Math.Round(v, 2);
}

/// <summary>ASCII occupancy grid (row 0 = top). Higher-priority symbols overwrite lower ones.</summary>
internal sealed class AsciiGrid {
    public static readonly (char Symbol, string Meaning)[] Legend = {
        ('#', "solid terrain"), ('=', "one-way platform"), ('^', "hazard (spikes, acid, lava, pit, ...)"),
        ('D', "transition gate / door"), ('B', "bench"), ('I', "other interactable / breakable / lever"),
        ('E', "enemy"), ('P', "other player"), ('H', "hero"), ('.', "empty")
    };

    private static int Priority(char c) => c switch {
        '.' => 0, '#' => 1, '=' => 2, 'I' => 3, 'D' => 4, 'B' => 5, '^' => 6, 'E' => 7, 'P' => 8, 'H' => 9,
        >= '0' and <= '9' => 4, // numbered gates (full maps)
        >= 'a' and <= 'z' => 7, // lettered enemies (full maps)
        _ => 1
    };

    /// <summary>
    /// Text with a coordinate ruler: a header line with x labels at every multiple of <paramref name="every"/>
    /// world units, and a y label in front of each row that contains a multiple of it. <paramref name="rows"/> may
    /// be run-length encoded (labels then refer to the decoded columns; the header is only exact for raw rows).
    /// </summary>
    public string WithRuler(IReadOnlyList<string> rows, float every = 10f) {
        const int pad = 6;
        var header = new char[Width];
        for (var i = 0; i < Width; i++) header[i] = ' ';
        var lastEnd = -1;
        for (var c = 0; c < Width; c++) {
            var x0 = Left + c * Cell;
            var x1 = x0 + Cell;
            var mark = Math.Ceiling(x0 / every) * every;
            if (mark >= x1 || c <= lastEnd) continue;
            var label = "|" + ((int) mark).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (c + label.Length > Width) break;
            for (var i = 0; i < label.Length; i++) header[c + i] = label[i];
            lastEnd = c + label.Length;
        }

        var sb = new System.Text.StringBuilder();
        sb.Append(new string(' ', pad)).Append(header).Append('\n');
        for (var r = 0; r < rows.Count; r++) {
            var y1 = Top - r * Cell;
            var y0 = y1 - Cell;
            var mark = Math.Floor(y1 / every) * every;
            var label = mark > y0 ? ((int) mark).ToString(System.Globalization.CultureInfo.InvariantCulture) + " -" : "";
            sb.Append(label.PadLeft(pad)).Append(rows[r]).Append('\n');
        }

        return sb.ToString();
    }

    private readonly char[,] _cells;
    public int Width { get; }
    public int Height { get; }
    public float Left { get; }
    public float Top { get; }
    public float Cell { get; }

    /// <param name="left">World x of the grid's left edge.</param>
    /// <param name="top">World y of the grid's top edge.</param>
    public AsciiGrid(int width, int height, float left, float top, float cell) {
        Width = width;
        Height = height;
        Left = left;
        Top = top;
        Cell = cell;
        _cells = new char[height, width];
        for (var r = 0; r < height; r++)
        for (var c = 0; c < width; c++)
            _cells[r, c] = '.';
    }

    public (float X, float Y) CellCenter(int col, int row) => (Left + (col + 0.5f) * Cell, Top - (row + 0.5f) * Cell);

    public void Set(int col, int row, char symbol) {
        if (col < 0 || row < 0 || col >= Width || row >= Height) return;
        if (Priority(symbol) >= Priority(_cells[row, col])) _cells[row, col] = symbol;
    }

    public char Get(int col, int row) => _cells[row, col];

    /// <summary>Mark every cell overlapping the world rectangle [minX,maxX] x [minY,maxY].</summary>
    public void FillRect(float minX, float minY, float maxX, float maxY, char symbol) {
        var c0 = (int) Math.Floor((minX - Left) / Cell);
        var c1 = (int) Math.Floor((maxX - Left) / Cell - 1e-4);
        var r0 = (int) Math.Floor((Top - maxY) / Cell);
        var r1 = (int) Math.Floor((Top - minY) / Cell - 1e-4);
        for (var r = Math.Max(0, r0); r <= Math.Min(Height - 1, r1); r++)
        for (var c = Math.Max(0, c0); c <= Math.Min(Width - 1, c1); c++)
            Set(c, r, symbol);
    }

    public void MarkPoint(float x, float y, char symbol) =>
        Set((int) Math.Floor((x - Left) / Cell), (int) Math.Floor((Top - y) / Cell), symbol);

    /// <summary>
    /// Run-length encode a row: runs of at least <paramref name="minRun"/> equal symbols become "S{n}" (e.g.
    /// "....######" with minRun 4 -> ".{4}#{6}"). Braces never occur as map symbols.
    /// </summary>
    public static string Rle(string row, int minRun = 4) {
        var sb = new System.Text.StringBuilder();
        var i = 0;
        while (i < row.Length) {
            var j = i;
            while (j < row.Length && row[j] == row[i]) j++;
            var n = j - i;
            if (n >= minRun) sb.Append(row[i]).Append('{').Append(n).Append('}');
            else sb.Append(row[i], n);
            i = j;
        }

        return sb.ToString();
    }

    public List<string> Rows() {
        var rows = new List<string>(Height);
        var chars = new char[Width];
        for (var r = 0; r < Height; r++) {
            for (var c = 0; c < Width; c++) chars[c] = _cells[r, c];
            rows.Add(new string(chars));
        }

        return rows;
    }
}
