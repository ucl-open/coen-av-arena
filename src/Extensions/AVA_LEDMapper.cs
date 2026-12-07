// AVA_LEDMapper.cs
// Builds a map of where each LED is, both in camera pixels and in physical mm.
// It needs no rows, columns or LED count: it works the grid out from where the
// camera saw the LEDs, so it copes with any number of tiles, in any order.
//
// Input: the AVA_LEDStep stream from AVA_LEDSweep, which carries the measured
// camera centroid of each LED.
//
// Working out the grid, once the sweep ends:
//   1. The LED spacing in pixels is the median distance from each LED to its
//      nearest neighbour.
//   2. The grid's angle in the image is the average direction of the links
//      between neighbours (folded to within +/-45 degrees, so the grid axes are
//      the ones closest to the image axes).
//   3. The LEDs are joined by their shortest links (a minimum spanning tree), and
//      each link is rounded to a whole number of grid steps. Stepping along short
//      links keeps the rounding right even when the camera sees the arena at a
//      slight angle, and across a gap between tiles.
// Column 0 is the left of the straightened camera image and row 0 the top. The
// physical origin is the centre of the grid, +X to the right, +Y up the image.
// The tiles must sit on one regular grid with the same LED spacing (SpacingMm).
//
// When the grid is known it fits a homography (a perspective-correct 2D map) from
// pixels to mm, so any pixel position, e.g. the animal's centroid, can be
// converted to mm with map.PixelToMm(point).
//
// Output: an AVA_LEDMap after every LED (IsComplete = false, for live progress),
// and once more when the sweep ends (IsComplete = true, with the grid and the fit).
// If OutputPath is set and the sweep found any LEDs, the completed map is also
// saved there as JSON.
//
// Workflow wiring:
//   AVA_LEDSweep ──→ AVA_LEDMapper

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reactive.Linq;
using Bonsai;
using Newtonsoft.Json;
using OpenCV.Net;

public class AVA_LEDPoint
{
    public int Index { get; set; }

    [Description("Grid row worked out from the camera image (0 = top), or -1 if the LED was not seen.")]
    public int Row { get; set; }

    [Description("Grid column worked out from the camera image (0 = left), or -1 if the LED was not seen.")]
    public int Column { get; set; }

    [Description("False if no valid centroid was seen while this LED was on.")]
    public bool Detected { get; set; }

    [Description("Number of centroid frames averaged.")]
    public int Samples { get; set; }

    public double PixelX { get; set; }
    public double PixelY { get; set; }

    [Description("Standard deviation of the centroid over the averaged frames, in pixels. Large values mean the blob was jumping around.")]
    public double PixelStd { get; set; }

    [Description("Position on the grid in mm, from its centre. NaN if the LED was not seen.")]
    public double PhysicalXMm { get; set; }
    public double PhysicalYMm { get; set; }

    [Description("Distance in mm between the grid position and where the fitted map puts this LED's pixel centroid. NaN until the fit exists.")]
    public double ResidualMm { get; set; }

    public override string ToString()
    {
        return Detected
            ? string.Format("LED {0} px({1:F1},{2:F1}) mm({3:F1},{4:F1})", Index, PixelX, PixelY, PhysicalXMm, PhysicalYMm)
            : string.Format("LED {0} NOT DETECTED", Index);
    }
}

public class AVA_LEDMap
{
    public AVA_LEDMap()
    {
        Points = new List<AVA_LEDPoint>();
        RmsErrorMm = double.NaN;
        MeanMmPerPixel = double.NaN;
        GridAngleDeg = double.NaN;
        SpacingPx = double.NaN;
    }

    [Description("False while the sweep is still running; true on the final map.")]
    public bool IsComplete { get; set; }

    public DateTime Timestamp { get; set; }

    [Description("Number of LEDs in the chain the sweep found (LED 0 to the last one seen).")]
    public int LedCount { get; set; }

    [Description("Grid size worked out from the camera image.")]
    public int Columns { get; set; }
    public int Rows { get; set; }

    public double SpacingXMm { get; set; }
    public double SpacingYMm { get; set; }

    [Description("LED spacing seen by the camera, in pixels.")]
    public double SpacingPx { get; set; }

    [Description("Angle of the grid's rows in the camera image, in degrees.")]
    public double GridAngleDeg { get; set; }

    [Description("How the sweep and the grid fit went, in words.")]
    public string Status { get; set; }

    public List<AVA_LEDPoint> Points { get; set; }

    [Description("3x3 homography (row-major) taking pixel (x,y,1) to mm. Null if there was no fit.")]
    public double[] PixelToMmHomography { get; set; }

    [Description("3x3 homography (row-major) taking mm (x,y,1) to pixels. Null if there was no fit.")]
    public double[] MmToPixelHomography { get; set; }

    [Description("Root-mean-square distance between the grid positions and the fitted map, in mm. A good fit is a small fraction of the LED spacing.")]
    public double RmsErrorMm { get; set; }

    [Description("Average size of one pixel in mm near the LEDs. Only an approximation if the camera is tilted; use PixelToMm for exact conversion.")]
    public double MeanMmPerPixel { get; set; }

    [JsonIgnore]
    public int DetectedCount
    {
        get { int n = 0; foreach (var p in Points) if (p.Detected) n++; return n; }
    }

    [JsonIgnore]
    public bool HasFit { get { return PixelToMmHomography != null; } }

    public Point2f PixelToMm(Point2f pixel)
    {
        if (!HasFit) return new Point2f(float.NaN, float.NaN);
        return AVA_Homography.Apply(PixelToMmHomography, pixel);
    }

    public Point2f MmToPixel(Point2f mm)
    {
        if (!HasFit) return new Point2f(float.NaN, float.NaN);
        return AVA_Homography.Apply(MmToPixelHomography, mm);
    }

    public override string ToString()
    {
        if (!IsComplete)
            return string.Format("Mapping... {0} LEDs measured, {1} seen", Points.Count, DetectedCount);
        return Status;
    }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Collects the camera centroid of each LED from AVA_LEDSweep, works out the LED grid (rows and columns) from the image and builds a pixel<->mm map. Only the LED spacing is needed.")]
public class AVA_LEDMapper
{
    [Description("Distance between neighbouring LEDs, centre to centre, in mm. The same in both directions and on every tile.")]
    public double SpacingMm { get; set; }

    [Description("If set, the completed map is saved to this file as JSON. Leave empty to not save.")]
    [Editor("Bonsai.Design.SaveFileNameEditor, Bonsai.Design", "System.Drawing.Design.UITypeEditor, System.Drawing, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
    public string OutputPath { get; set; }

    public AVA_LEDMapper()
    {
        SpacingMm = 20;
        OutputPath = "";
    }

    public IObservable<AVA_LEDMap> Process(IObservable<AVA_LEDStep> steps)
    {
        return Observable.Defer(() =>
        {
            var points = new List<AVA_LEDPoint>();
            return steps.SelectMany(step =>
            {
                if (step.Previous != null && step.Previous.Index >= 0)
                    points.Add(step.Previous);

                if (step.IsFinal)
                {
                    var found = new List<AVA_LEDPoint>();
                    foreach (var p in points)
                        if (p.Index < step.LedCount) found.Add(p);
                    points = new List<AVA_LEDPoint>();

                    var map = BuildMap(found, step.LedCount, step.Status);
                    if (step.LedCount > 0) Save(map);
                    Console.WriteLine("AVA_LEDMapper: " + map.Status);
                    return Observable.Return(map);
                }

                if (step.Index == -1)
                {
                    points = new List<AVA_LEDPoint>(); // new sweep
                    return Observable.Empty<AVA_LEDMap>();
                }

                if (points.Count == 0) return Observable.Empty<AVA_LEDMap>();
                return Observable.Return(new AVA_LEDMap
                {
                    Timestamp = DateTime.Now,
                    Points = new List<AVA_LEDPoint>(points)
                });
            });
        });
    }

    // Public so it can be tested away from a rig: points carry Index and the pixel
    // measurement; Row, Column and the physical positions are filled in here.
    public AVA_LEDMap BuildMap(List<AVA_LEDPoint> points, int ledCount, string sweepStatus)
    {
        double spacing = SpacingMm;
        var map = new AVA_LEDMap
        {
            IsComplete = true,
            Timestamp = DateTime.Now,
            LedCount = ledCount,
            SpacingXMm = spacing,
            SpacingYMm = spacing,
            Points = points
        };

        var seen = new List<AVA_LEDPoint>();
        foreach (var p in points)
        {
            p.Row = p.Column = -1;
            p.PhysicalXMm = p.PhysicalYMm = p.ResidualMm = double.NaN;
            if (p.Detected) seen.Add(p);
        }

        var notes = new List<string>();
        if (!string.IsNullOrEmpty(sweepStatus)) notes.Add(sweepStatus);
        if (points.Count > seen.Count)
        {
            var missing = new List<string>();
            foreach (var p in points) if (!p.Detected) missing.Add(p.Index.ToString());
            notes.Add(string.Format("Not seen: LED {0}.", string.Join(", ", missing)));
        }

        string gridNote = AVA_LEDGrid.Assign(seen, spacing, map);
        if (gridNote != null) notes.Add(gridNote);

        if (map.Rows >= 2 && map.Columns >= 2 && seen.Count >= 4)
            Fit(map, seen);
        else if (seen.Count > 0)
            notes.Add("No pixel-to-mm fit: it needs LEDs in at least 2 rows and 2 columns.");

        if (map.HasFit)
            notes.Add(string.Format("Grid {0} x {1}, RMS error {2:F2} mm, ~{3:F3} mm/px.", map.Columns, map.Rows, map.RmsErrorMm, map.MeanMmPerPixel));
        map.Status = string.Join(" ", notes);
        return map;
    }

    static void Fit(AVA_LEDMap map, List<AVA_LEDPoint> seen)
    {
        var pixel = new List<double[]>();
        var physical = new List<double[]>();
        foreach (var p in seen)
        {
            pixel.Add(new[] { p.PixelX, p.PixelY });
            physical.Add(new[] { p.PhysicalXMm, p.PhysicalYMm });
        }

        var h = AVA_Homography.Fit(pixel, physical);
        if (h == null) return;
        var inverse = AVA_Homography.Invert(h);
        if (inverse == null) return;
        map.PixelToMmHomography = h;
        map.MmToPixelHomography = inverse;

        double sumSq = 0;
        foreach (var p in seen)
        {
            var mm = AVA_Homography.Apply(h, new Point2f((float)p.PixelX, (float)p.PixelY));
            double dx = mm.X - p.PhysicalXMm, dy = mm.Y - p.PhysicalYMm;
            p.ResidualMm = Math.Sqrt(dx * dx + dy * dy);
            sumSq += dx * dx + dy * dy;
        }
        map.RmsErrorMm = Math.Sqrt(sumSq / seen.Count);
        map.MeanMmPerPixel = MeanScale(seen);
    }

    // Mean of (mm distance / pixel distance) over all detected neighbouring pairs.
    static double MeanScale(List<AVA_LEDPoint> points)
    {
        var byCell = new Dictionary<long, AVA_LEDPoint>();
        foreach (var p in points)
            byCell[((long)p.Row << 32) | (uint)p.Column] = p;

        double sum = 0;
        int n = 0;
        foreach (var p in byCell.Values)
        {
            AVA_LEDPoint q;
            if (byCell.TryGetValue(((long)p.Row << 32) | (uint)(p.Column + 1), out q)) { sum += Ratio(p, q); n++; }
            if (byCell.TryGetValue(((long)(p.Row + 1) << 32) | (uint)p.Column, out q)) { sum += Ratio(p, q); n++; }
        }
        return n > 0 ? sum / n : double.NaN;
    }

    static double Ratio(AVA_LEDPoint a, AVA_LEDPoint b)
    {
        double mm = Math.Sqrt(Math.Pow(a.PhysicalXMm - b.PhysicalXMm, 2) + Math.Pow(a.PhysicalYMm - b.PhysicalYMm, 2));
        double px = Math.Sqrt(Math.Pow(a.PixelX - b.PixelX, 2) + Math.Pow(a.PixelY - b.PixelY, 2));
        return mm / px;
    }

    void Save(AVA_LEDMap map)
    {
        if (string.IsNullOrWhiteSpace(OutputPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(OutputPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(OutputPath, JsonConvert.SerializeObject(map, Formatting.Indented));
        }
        catch (Exception ex)
        {
            // Don't kill the workflow over a bad path; the map is still emitted.
            Console.Error.WriteLine("AVA_LEDMapper: could not save map to {0}: {1}", OutputPath, ex.Message);
        }
    }
}

// Works out each seen LED's grid row and column from its pixel position alone.
public static class AVA_LEDGrid
{
    // Fills Row, Column, PhysicalXMm, PhysicalYMm of 'seen' and the grid fields of
    // 'map'. Returns a note for the status line, or null if all went well.
    public static string Assign(List<AVA_LEDPoint> seen, double spacingMm, AVA_LEDMap map)
    {
        int n = seen.Count;
        if (n == 0) return null;

        // 1. Spacing in pixels: median nearest-neighbour distance.
        var nearest = new double[n];
        for (int i = 0; i < n; i++)
        {
            nearest[i] = double.MaxValue;
            for (int j = 0; j < n; j++)
                if (i != j) nearest[i] = Math.Min(nearest[i], Distance(seen[i], seen[j]));
        }
        double pitch = n > 1 ? Median(nearest) : 1;
        if (n > 1 && pitch < 1e-6)
            return "No grid: two LEDs were seen at the same place.";

        // 2. Grid angle: average direction of neighbour links, folded by 90 degrees
        //    (angles x4 on the unit circle, so 0, 90, 180 and 270 all agree).
        double c4 = 0, s4 = 0;
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            {
                double d = Distance(seen[i], seen[j]);
                if (d < 0.7 * pitch || d > 1.3 * pitch) continue;
                double a = Math.Atan2(seen[j].PixelY - seen[i].PixelY, seen[j].PixelX - seen[i].PixelX);
                c4 += Math.Cos(4 * a);
                s4 += Math.Sin(4 * a);
            }
        double angle = (c4 == 0 && s4 == 0) ? 0 : Math.Atan2(s4, c4) / 4;
        double cos = Math.Cos(angle), sin = Math.Sin(angle);

        // Straightened position in grid steps: rotate by -angle, divide by the pitch.
        var u = new double[n];
        var v = new double[n];
        for (int i = 0; i < n; i++)
        {
            u[i] = (seen[i].PixelX * cos + seen[i].PixelY * sin) / pitch;
            v[i] = (-seen[i].PixelX * sin + seen[i].PixelY * cos) / pitch;
        }

        // 3. Minimum spanning tree (Prim), rounding each link to whole grid steps.
        var col = new int[n];
        var row = new int[n];
        var inTree = new bool[n];
        var best = new double[n];
        var parent = new int[n];
        for (int i = 0; i < n; i++) { best[i] = double.MaxValue; parent[i] = -1; }
        best[0] = 0;
        int longLinks = 0;
        for (int k = 0; k < n; k++)
        {
            int next = -1;
            for (int i = 0; i < n; i++)
                if (!inTree[i] && (next < 0 || best[i] < best[next])) next = i;
            inTree[next] = true;
            int from = parent[next];
            if (from >= 0)
            {
                col[next] = col[from] + (int)Math.Round(u[next] - u[from]);
                row[next] = row[from] + (int)Math.Round(v[next] - v[from]);
                if (best[next] > 1.6 * pitch) longLinks++;
            }
            for (int i = 0; i < n; i++)
            {
                if (inTree[i]) continue;
                double d = Distance(seen[next], seen[i]);
                if (d < best[i]) { best[i] = d; parent[i] = next; }
            }
        }

        int minC = int.MaxValue, maxC = int.MinValue, minR = int.MaxValue, maxR = int.MinValue;
        for (int i = 0; i < n; i++)
        {
            minC = Math.Min(minC, col[i]); maxC = Math.Max(maxC, col[i]);
            minR = Math.Min(minR, row[i]); maxR = Math.Max(maxR, row[i]);
        }
        int cols = maxC - minC + 1, rows = maxR - minR + 1;

        var cells = new Dictionary<long, int>();
        var clashes = new List<string>();
        for (int i = 0; i < n; i++)
        {
            var p = seen[i];
            p.Column = col[i] - minC;
            p.Row = row[i] - minR;
            p.PhysicalXMm = (p.Column - (cols - 1) / 2.0) * spacingMm;
            p.PhysicalYMm = ((rows - 1) / 2.0 - p.Row) * spacingMm;

            long key = ((long)p.Row << 32) | (uint)p.Column;
            int other;
            if (cells.TryGetValue(key, out other))
                clashes.Add(string.Format("{0} and {1}", other, p.Index));
            else
                cells[key] = p.Index;
        }

        map.Columns = cols;
        map.Rows = rows;
        map.SpacingPx = n > 1 ? pitch : double.NaN;
        map.GridAngleDeg = angle * 180 / Math.PI;

        var notes = new List<string>();
        if (clashes.Count > 0)
            notes.Add(string.Format("WARNING: LEDs landed on the same grid spot ({0}); the grid is not regular or the camera saw something else.", string.Join("; ", clashes)));
        if (longLinks > 0)
            notes.Add(string.Format("{0} gap(s) wider than one LED spacing were bridged; check the residuals there.", longLinks));
        if (Math.Abs(Math.Abs(map.GridAngleDeg) - 45) < 5)
            notes.Add("The grid is at about 45 degrees in the camera image, so which way is rows and which is columns is a guess.");
        return notes.Count > 0 ? string.Join(" ", notes) : null;
    }

    static double Distance(AVA_LEDPoint a, AVA_LEDPoint b)
    {
        double dx = a.PixelX - b.PixelX, dy = a.PixelY - b.PixelY;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    static double Median(double[] values)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int m = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2;
    }
}

// Least-squares homography fit (normalised DLT with h33 = 1). Self-contained so it
// doesn't depend on OpenCV.Net's matrix API.
public static class AVA_Homography
{
    public static Point2f Apply(double[] h, Point2f p)
    {
        double w = h[6] * p.X + h[7] * p.Y + h[8];
        return new Point2f(
            (float)((h[0] * p.X + h[1] * p.Y + h[2]) / w),
            (float)((h[3] * p.X + h[4] * p.Y + h[5]) / w));
    }

    // Returns H (row-major 3x3) such that dst ~ H * src, or null if degenerate.
    public static double[] Fit(List<double[]> src, List<double[]> dst)
    {
        var ts = NormalisingTransform(src);
        var td = NormalisingTransform(dst);

        var ata = new double[8, 8];
        var atb = new double[8];
        for (int i = 0; i < src.Count; i++)
        {
            var s = Transform(ts, src[i]);
            var d = Transform(td, dst[i]);
            double x = s[0], y = s[1], u = d[0], v = d[1];
            Accumulate(ata, atb, new[] { x, y, 1, 0, 0, 0, -u * x, -u * y }, u);
            Accumulate(ata, atb, new[] { 0, 0, 0, x, y, 1, -v * x, -v * y }, v);
        }

        var sol = Solve(ata, atb);
        if (sol == null) return null;
        var hn = new[] { sol[0], sol[1], sol[2], sol[3], sol[4], sol[5], sol[6], sol[7], 1.0 };

        // Undo normalisation: H = Td^-1 * Hn * Ts
        var h = Multiply(Invert(td), Multiply(hn, ts));
        if (h == null || Math.Abs(h[8]) < 1e-15) return null;
        for (int i = 0; i < 9; i++) h[i] /= h[8];
        return h;
    }

    static void Accumulate(double[,] ata, double[] atb, double[] row, double rhs)
    {
        for (int r = 0; r < 8; r++)
        {
            atb[r] += row[r] * rhs;
            for (int c = 0; c < 8; c++) ata[r, c] += row[r] * row[c];
        }
    }

    // Translate to the centroid and scale so the mean distance from it is sqrt(2).
    static double[] NormalisingTransform(List<double[]> pts)
    {
        double cx = 0, cy = 0;
        foreach (var p in pts) { cx += p[0]; cy += p[1]; }
        cx /= pts.Count; cy /= pts.Count;
        double mean = 0;
        foreach (var p in pts) mean += Math.Sqrt((p[0] - cx) * (p[0] - cx) + (p[1] - cy) * (p[1] - cy));
        mean /= pts.Count;
        double s = mean > 1e-12 ? Math.Sqrt(2) / mean : 1;
        return new[] { s, 0, -s * cx, 0, s, -s * cy, 0, 0, 1 };
    }

    static double[] Transform(double[] t, double[] p)
    {
        return new[] { t[0] * p[0] + t[1] * p[1] + t[2], t[3] * p[0] + t[4] * p[1] + t[5] };
    }

    static double[] Multiply(double[] a, double[] b)
    {
        if (a == null || b == null) return null;
        var r = new double[9];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                for (int k = 0; k < 3; k++)
                    r[i * 3 + j] += a[i * 3 + k] * b[k * 3 + j];
        return r;
    }

    public static double[] Invert(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        double det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (Math.Abs(det) < 1e-15) return null;
        var r = new[]
        {
            (e * i - f * h), -(b * i - c * h), (b * f - c * e),
            -(d * i - f * g), (a * i - c * g), -(a * f - c * d),
            (d * h - e * g), -(a * h - b * g), (a * e - b * d)
        };
        for (int k = 0; k < 9; k++) r[k] /= det;
        return r;
    }

    // Gaussian elimination with partial pivoting. Returns null if singular.
    static double[] Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var x = (double[])b.Clone();
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < n; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-12) return null;
            if (pivot != col)
            {
                for (int c = 0; c < n; c++) { var t = m[col, c]; m[col, c] = m[pivot, c]; m[pivot, c] = t; }
                var tb = x[col]; x[col] = x[pivot]; x[pivot] = tb;
            }
            for (int r = col + 1; r < n; r++)
            {
                double f = m[r, col] / m[col, col];
                for (int c = col; c < n; c++) m[r, c] -= f * m[col, c];
                x[r] -= f * x[col];
            }
        }
        for (int r = n - 1; r >= 0; r--)
        {
            for (int c = r + 1; c < n; c++) x[r] -= m[r, c] * x[c];
            x[r] /= m[r, r];
        }
        return x;
    }
}
