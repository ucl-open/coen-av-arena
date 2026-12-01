// AVA_LEDMapper.cs
// Builds a map of where each LED is, both in camera pixels and in physical mm.
//
// Inputs (two edges into this node):
//   Source1: AVA_LEDStep stream from AVA_LEDSweep (which LED is on, and when)
//   Source2: Point2f centroid stream from the camera (Centroid node)
//
// For every LED step it waits SettleMs (for the serial command, the LED and the
// camera to catch up), then averages every valid centroid until the next step.
// That average is the LED's pixel position.
//
// The physical position of each LED comes from the grid layout properties
// (Columns, Rows, SpacingXMm, SpacingYMm). Origin is the centre of the grid,
// +X runs along a row (increasing LED index), +Y runs from the last row to row 0.
//
// When the sweep ends it fits a homography (a perspective-correct 2D map)
// from pixels to mm, so any pixel position, e.g. the animal's centroid, can be
// converted to mm with map.PixelToMm(point).
//
// Output: an AVA_LEDMap after every LED (IsComplete = false, for live progress),
// and once more when the sweep ends (IsComplete = true, with the fit). If
// OutputPath is set, the completed map is also saved there as JSON.
//
// Workflow wiring:
//   AVA_LEDSweep ──────────────────→ AVA_LEDMapper (Source1)
//   Camera → ... → Centroid ───────→ AVA_LEDMapper (Source2)

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Bonsai;
using Newtonsoft.Json;
using OpenCV.Net;

public class AVA_LEDPoint
{
    public int Index { get; set; }
    public int Row { get; set; }
    public int Column { get; set; }

    [Description("False if no valid centroid was seen while this LED was on.")]
    public bool Detected { get; set; }

    [Description("Number of centroid frames averaged.")]
    public int Samples { get; set; }

    public double PixelX { get; set; }
    public double PixelY { get; set; }

    [Description("Standard deviation of the centroid over the averaged frames, in pixels. Large values mean the blob was jumping around.")]
    public double PixelStd { get; set; }

    public double PhysicalXMm { get; set; }
    public double PhysicalYMm { get; set; }

    [Description("Distance in mm between the known physical position and where the fitted map puts this LED's pixel centroid. NaN until the fit exists.")]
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
    }

    [Description("False while the sweep is still running; true on the final map.")]
    public bool IsComplete { get; set; }

    public DateTime Timestamp { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }
    public double SpacingXMm { get; set; }
    public double SpacingYMm { get; set; }

    public List<AVA_LEDPoint> Points { get; set; }

    [Description("3x3 homography (row-major) taking pixel (x,y,1) to mm. Null if fewer than 4 LEDs were detected.")]
    public double[] PixelToMmHomography { get; set; }

    [Description("3x3 homography (row-major) taking mm (x,y,1) to pixels. Null if fewer than 4 LEDs were detected.")]
    public double[] MmToPixelHomography { get; set; }

    [Description("Root-mean-square distance between the known LED positions and the fitted map, in mm. A good fit is a small fraction of the LED spacing.")]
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
            return string.Format("Mapping... {0} LEDs measured, {1} detected", Points.Count, DetectedCount);
        if (!HasFit)
            return string.Format("Map FAILED: only {0}/{1} LEDs detected (need 4)", DetectedCount, Points.Count);
        return string.Format("Map done: {0}/{1} LEDs, RMS error {2:F2} mm, ~{3:F3} mm/px",
            DetectedCount, Points.Count, RmsErrorMm, MeanMmPerPixel);
    }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Combinator)]
[Description("Records the camera centroid of each LED during an AVA_LEDSweep and builds a pixel<->mm map from the known LED spacing. Source1 = AVA_LEDSweep, Source2 = centroid (Point2f).")]
public class AVA_LEDMapper
{
    [Description("Number of LEDs per row (along the strip direction).")]
    public int Columns { get; set; }

    [Description("Number of rows.")]
    public int Rows { get; set; }

    [Description("Physical distance between neighbouring LEDs in the same row, centre to centre, in mm.")]
    public double SpacingXMm { get; set; }

    [Description("Physical distance between neighbouring rows, centre to centre, in mm.")]
    public double SpacingYMm { get; set; }

    [Description("True if the LED strip zig-zags (odd rows run right-to-left). False if every row starts on the same side.")]
    public bool Serpentine { get; set; }

    [Description("Time to wait after each LED turns on before using centroids, in ms. Covers serial, LED and camera latency. Must be shorter than AVA_LEDSweep.DelayMs.")]
    public int SettleMs { get; set; }

    [Description("Minimum number of valid centroid frames needed to count an LED as detected.")]
    public int MinSamples { get; set; }

    [Description("If set, the completed map is saved to this file as JSON. Leave empty to not save.")]
    [Editor("Bonsai.Design.SaveFileNameEditor, Bonsai.Design", "System.Drawing.Design.UITypeEditor, System.Drawing, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
    public string OutputPath { get; set; }

    public AVA_LEDMapper()
    {
        Columns = 4;
        Rows = 4;
        SpacingXMm = 25;
        SpacingYMm = 25;
        Serpentine = false;
        SettleMs = 300;
        MinSamples = 3;
        OutputPath = "";
    }

    public IObservable<AVA_LEDMap> Process(IObservable<AVA_LEDStep> steps, IObservable<Point2f> centroids)
    {
        return Observable.Create<AVA_LEDMap>(observer =>
        {
            var gate = new object();
            AVA_LEDStep current = null;
            long stepStart = 0;
            double sumX = 0, sumY = 0, sumSq = 0;
            int count = 0;
            var points = new List<AVA_LEDPoint>();
            long settleTicks = 0;

            Action finishCurrentLed = () =>
            {
                if (current == null) return;
                var point = MakePoint(current.Index);
                point.Samples = count;
                point.Detected = count >= Math.Max(1, MinSamples);
                if (count > 0)
                {
                    point.PixelX = sumX / count;
                    point.PixelY = sumY / count;
                    double variance = sumSq / count - (point.PixelX * point.PixelX + point.PixelY * point.PixelY);
                    point.PixelStd = Math.Sqrt(Math.Max(0, variance));
                }
                else
                {
                    point.PixelX = point.PixelY = point.PixelStd = double.NaN;
                }
                points.Add(point);
                current = null;
            };

            var stepSubscription = steps.Subscribe(step =>
            {
                lock (gate)
                {
                    finishCurrentLed();

                    if (step.IsFinal)
                    {
                        var map = BuildMap(points, true);
                        points = new List<AVA_LEDPoint>();
                        Save(map);
                        observer.OnNext(map);
                        return;
                    }

                    if (step.Index == 0)
                        points = new List<AVA_LEDPoint>(); // new sweep

                    current = step;
                    stepStart = Stopwatch.GetTimestamp();
                    settleTicks = (long)(Stopwatch.Frequency * (SettleMs / 1000.0));
                    sumX = sumY = sumSq = 0;
                    count = 0;

                    if (points.Count > 0)
                        observer.OnNext(BuildMap(points, false));
                }
            }, observer.OnError);

            var centroidSubscription = centroids.Subscribe(c =>
            {
                lock (gate)
                {
                    if (current == null) return;
                    if (Stopwatch.GetTimestamp() - stepStart < settleTicks) return;
                    if (float.IsNaN(c.X) || float.IsNaN(c.Y) || float.IsInfinity(c.X) || float.IsInfinity(c.Y)) return;
                    sumX += c.X;
                    sumY += c.Y;
                    sumSq += (double)c.X * c.X + (double)c.Y * c.Y;
                    count++;
                }
            }, observer.OnError);

            return new CompositeDisposable(stepSubscription, centroidSubscription);
        });
    }

    AVA_LEDPoint MakePoint(int index)
    {
        int cols = Math.Max(1, Columns);
        int rows = Math.Max(1, Rows);
        int row = index / cols;
        int col = index % cols;
        if (Serpentine && row % 2 == 1)
            col = cols - 1 - col;

        return new AVA_LEDPoint
        {
            Index = index,
            Row = row,
            Column = col,
            PhysicalXMm = (col - (cols - 1) / 2.0) * SpacingXMm,
            PhysicalYMm = ((rows - 1) / 2.0 - row) * SpacingYMm,
            ResidualMm = double.NaN
        };
    }

    AVA_LEDMap BuildMap(List<AVA_LEDPoint> points, bool complete)
    {
        var map = new AVA_LEDMap
        {
            IsComplete = complete,
            Timestamp = DateTime.Now,
            Columns = Columns,
            Rows = Rows,
            SpacingXMm = SpacingXMm,
            SpacingYMm = SpacingYMm,
            Points = new List<AVA_LEDPoint>(points)
        };
        if (!complete) return map;

        var pixel = new List<double[]>();
        var physical = new List<double[]>();
        foreach (var p in points)
        {
            if (!p.Detected) continue;
            pixel.Add(new[] { p.PixelX, p.PixelY });
            physical.Add(new[] { p.PhysicalXMm, p.PhysicalYMm });
        }
        if (pixel.Count < 4) return map;

        var h = AVA_Homography.Fit(pixel, physical);
        if (h == null) return map;
        map.PixelToMmHomography = h;
        map.MmToPixelHomography = AVA_Homography.Invert(h);

        double sumSq = 0;
        foreach (var p in map.Points)
        {
            if (!p.Detected) continue;
            var mm = AVA_Homography.Apply(h, new Point2f((float)p.PixelX, (float)p.PixelY));
            double dx = mm.X - p.PhysicalXMm, dy = mm.Y - p.PhysicalYMm;
            p.ResidualMm = Math.Sqrt(dx * dx + dy * dy);
            sumSq += dx * dx + dy * dy;
        }
        map.RmsErrorMm = Math.Sqrt(sumSq / pixel.Count);
        map.MeanMmPerPixel = MeanScale(map.Points);
        return map;
    }

    // Mean of (mm distance / pixel distance) over all detected neighbouring pairs.
    static double MeanScale(List<AVA_LEDPoint> points)
    {
        var byCell = new Dictionary<long, AVA_LEDPoint>();
        foreach (var p in points)
            if (p.Detected) byCell[((long)p.Row << 32) | (uint)p.Column] = p;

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
