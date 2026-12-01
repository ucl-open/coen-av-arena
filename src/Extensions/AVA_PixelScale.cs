// Extensions/AVA_PixelScale.cs
using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Collections.Generic;
using Bonsai;
using OpenCV.Net;

[Description("Receives 4 corner LED pixel positions in FIXED ORDER: LED0 (top-left), LED3 (top-right), LED12 (bottom-left), LED15 (bottom-right). Calculates pixels-per-mm scale factor from a known physical distance.")]
public class AVA_PixelScale : Transform<Point2f, AVA_PixelScaleResult>
{
    [Description("Physical distance between adjacent corner LEDs in mm. Default is 70mm (7cm).")]
    public float PhysicalDistanceMm { get; set; }

    public AVA_PixelScale()
    {
        PhysicalDistanceMm = 70f;
    }

    public override IObservable<AVA_PixelScaleResult> Process(IObservable<Point2f> source)
    {
        return Observable.Create<AVA_PixelScaleResult>(observer =>
        {
            // Buffer to collect the 4 corner points one by one as you press W
            var buffer = new List<Point2f>();

            return source.Subscribe(point =>
            {
                buffer.Add(point);

                if (buffer.Count == 4)
                {
                    // Fixed order - press W in this order:
                    // 1st W press = LED 0  = top-left
                    // 2nd W press = LED 3  = top-right
                    // 3rd W press = LED 12 = bottom-left
                    // 4th W press = LED 15 = bottom-right
                    Point2f tl = buffer[0];
                    Point2f tr = buffer[1];
                    Point2f bl = buffer[2];
                    Point2f br = buffer[3];

                    // Edge distances using Pythagoras
                    float topEdge    = Distance(tl, tr);
                    float bottomEdge = Distance(bl, br);
                    float leftEdge   = Distance(tl, bl);
                    float rightEdge  = Distance(tr, br);

                    float meanEdge    = (topEdge + bottomEdge + leftEdge + rightEdge) / 4f;
                    float pixelsPerMm = meanEdge / PhysicalDistanceMm;

                    observer.OnNext(new AVA_PixelScaleResult
                    {
                        TopEdgePx    = topEdge,
                        BottomEdgePx = bottomEdge,
                        LeftEdgePx   = leftEdge,
                        RightEdgePx  = rightEdge,
                        MeanEdgePx   = meanEdge,
                        PixelsPerMm  = pixelsPerMm,
                        MmPerPixel   = 1f / pixelsPerMm,
                        TopLeftPx     = tl,
                        TopRightPx    = tr,
                        BottomLeftPx  = bl,
                        BottomRightPx = br
                    });

                    buffer.Clear();
                }
            },
            observer.OnError,
            observer.OnCompleted);
        });
    }

    private float Distance(Point2f a, Point2f b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }
}

public class AVA_PixelScaleResult
{
    public float   TopEdgePx     { get; set; }
    public float   BottomEdgePx  { get; set; }
    public float   LeftEdgePx    { get; set; }
    public float   RightEdgePx   { get; set; }
    public float   MeanEdgePx    { get; set; }
    public float   PixelsPerMm   { get; set; }
    public float   MmPerPixel    { get; set; }
    public Point2f TopLeftPx     { get; set; }
    public Point2f TopRightPx    { get; set; }
    public Point2f BottomLeftPx  { get; set; }
    public Point2f BottomRightPx { get; set; }

    public override string ToString()
    {
        return string.Format(
            "Top edge: {0:F2} px  Bottom edge: {1:F2} px  " +
            "Left edge: {2:F2} px  Right edge: {3:F2} px  " +
            "Mean edge: {4:F2} px  Pixels/mm: {5:F4}  mm/pixel: {6:F4}  " +
            "TL:({7:F1},{8:F1})  TR:({9:F1},{10:F1})  " +
            "BL:({11:F1},{12:F1})  BR:({13:F1},{14:F1})",
            TopEdgePx, BottomEdgePx, LeftEdgePx, RightEdgePx,
            MeanEdgePx, PixelsPerMm, MmPerPixel,
            TopLeftPx.X,     TopLeftPx.Y,
            TopRightPx.X,    TopRightPx.Y,
            BottomLeftPx.X,  BottomLeftPx.Y,
            BottomRightPx.X, BottomRightPx.Y);
    }
}