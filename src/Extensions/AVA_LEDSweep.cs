// AVA_LEDSweep.cs
// On each trigger (e.g. a KeyDown), lights the LEDs one at a time and watches the
// camera to see whether each one appears. It needs no LED count: it keeps going
// until StopAfterMisses LEDs in a row are not seen (the end of the chain), or
// MaxLeds is reached, and then blacks everything out.
//
// This node is the ONLY place that decides which LED is on and when, and it also
// measures where the camera saw each LED, so the LED and its measurement can never
// drift out of sync the way two separate timers can.
//
// Before the sweep it checks the camera with every LED off. If something bright is
// already in view (a lamp, a reflection), every LED would look "detected" and the
// sweep would never stop, so it refuses to start and says so.
//
// Inputs (two edges into this node):
//   Source1: the trigger (e.g. KeyDown L)
//   Source2: Point2f centroid stream from the camera (Centroid node)
//
// Workflow wiring:
//   KeyDown (L) → AVA_LEDSweep ─┬→ Command (MemberSelector) → SerialWriteLine (ArduinoPort)
//   Centroid ───→ (Source2)     └→ AVA_LEDMapper
//
// Each step's Command uses the firmware's staged commands so the previous LED
// goes off and the next one comes on in the same show() — no flicker, no frame
// where two LEDs are lit:
//   "C\nS,<id>,r,g,b\nT"   clear buffer, stage one LED, show
// SerialWriteLine adds the final newline, and the Arduino splits on '\n', so this
// arrives as three separate ASCII commands.
//
// MaxLeds must not be more than NUM_LEDS in AVA_Controller.ino: the firmware
// ignores LED numbers it doesn't have, and the sweep would read them as missing.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using Bonsai;
using OpenCV.Net;

public class AVA_LEDStep
{
    [Description("Index of the LED this step lights, or -1 for the first (all-off check) and final steps.")]
    public int Index { get; set; }

    [Description("True on the final all-off step that ends the sweep.")]
    public bool IsFinal { get; set; }

    [Description("ASCII command(s) to send to the Arduino with SerialWriteLine.")]
    public string Command { get; set; }

    [Description("The measurement of the LED lit in the previous step, or null if there was none.")]
    public AVA_LEDPoint Previous { get; set; }

    [Description("On the final step: number of LEDs found, counting from LED 0 to the last one seen. Trailing LEDs that were not seen are left out.")]
    public int LedCount { get; set; }

    [Description("On the final step: why the sweep ended.")]
    public string Status { get; set; }

    public override string ToString()
    {
        if (IsFinal) return Status;
        if (Index < 0) return "Checking camera with all LEDs off";
        return string.Format("LED {0}", Index);
    }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Combinator)]
[Description("On each trigger, lights LEDs 0, 1, 2... one at a time and measures each one's camera centroid, until StopAfterMisses in a row are not seen. Source1 = trigger, Source2 = centroid (Point2f). Send each step's Command to SerialWriteLine and feed the steps into AVA_LEDMapper.")]
public class AVA_LEDSweep
{
    [Description("Most LEDs to try. Must not be more than NUM_LEDS in AVA_Controller.ino.")]
    public int MaxLeds { get; set; }

    [Description("Stop after this many LEDs in a row are not seen. Raise it if the chain has dead or hidden LEDs next to each other.")]
    public int StopAfterMisses { get; set; }

    [Description("Time each LED stays on, in milliseconds. Must be longer than SettleMs.")]
    public int DelayMs { get; set; }

    [Description("Time to wait after each LED turns on before using centroids, in ms. Covers serial, LED and camera latency. Must be shorter than DelayMs.")]
    public int SettleMs { get; set; }

    [Description("Minimum number of valid centroid frames needed to count an LED as seen.")]
    public int MinSamples { get; set; }

    [Description("Red value of the lit LED, 0-255.")]
    public int ColourR { get; set; }

    [Description("Green value of the lit LED, 0-255.")]
    public int ColourG { get; set; }

    [Description("Blue value of the lit LED, 0-255.")]
    public int ColourB { get; set; }

    public AVA_LEDSweep()
    {
        MaxLeds = 400;
        StopAfterMisses = 3;
        DelayMs = 1000;
        SettleMs = 300;
        MinSamples = 3;
        ColourR = 255;
        ColourG = 255;
        ColourB = 255;
    }

    // Collects the valid centroids that arrive while a measurement window is open.
    class Window
    {
        public bool Open;
        public int Count;
        public double SumX, SumY, SumSq;

        public void Reset()
        {
            Open = false;
            Count = 0;
            SumX = SumY = SumSq = 0;
        }
    }

    public IObservable<AVA_LEDStep> Process<TSource>(IObservable<TSource> trigger, IObservable<Point2f> centroids)
    {
        return Observable.Create<AVA_LEDStep>(rawObserver =>
        {
            var observer = Observer.Synchronize(rawObserver);
            var gate = new object();
            var window = new Window();
            var cancel = new CancellationTokenSource();
            int running = 0;

            var centroidSubscription = centroids.Subscribe(c =>
            {
                if (float.IsNaN(c.X) || float.IsNaN(c.Y) || float.IsInfinity(c.X) || float.IsInfinity(c.Y)) return;
                lock (gate)
                {
                    if (!window.Open) return;
                    window.SumX += c.X;
                    window.SumY += c.Y;
                    window.SumSq += (double)c.X * c.X + (double)c.Y * c.Y;
                    window.Count++;
                }
            }, observer.OnError);

            var triggerSubscription = trigger.Subscribe(_ =>
            {
                // Ignore extra key presses while a sweep is already running.
                if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
                var thread = new Thread(() =>
                {
                    try { Sweep(observer, gate, window, cancel.Token); }
                    catch (Exception ex) { observer.OnError(ex); }
                    finally { Interlocked.Exchange(ref running, 0); }
                });
                thread.IsBackground = true;
                thread.Name = "AVA_LEDSweep";
                thread.Start();
            }, observer.OnError);

            return new CompositeDisposable(
                triggerSubscription,
                centroidSubscription,
                Disposable.Create(cancel.Cancel));
        });
    }

    void Sweep(IObserver<AVA_LEDStep> observer, object gate, Window window, CancellationToken cancel)
    {
        // Read the properties once, so editing them mid-sweep can't break the sequence.
        int maxLeds = Math.Max(1, MaxLeds);
        int stopAfter = Math.Max(1, StopAfterMisses);
        int delay = Math.Max(1, DelayMs);
        int settle = Math.Max(0, Math.Min(SettleMs, delay - 1));
        int minSamples = Math.Max(1, MinSamples);
        int r = ColourR, g = ColourG, b = ColourB;

        // All off, then look: nothing should be seen.
        observer.OnNext(new AVA_LEDStep { Index = -1, Command = "X" });
        var dark = Measure(-1, gate, window, settle, delay, minSamples, cancel);
        if (dark == null) return;
        if (dark.Detected)
        {
            observer.OnNext(new AVA_LEDStep
            {
                Index = -1,
                IsFinal = true,
                Command = "X",
                LedCount = 0,
                Status = string.Format(
                    "Sweep NOT run: the camera sees something bright at ({0:F0},{1:F0}) px with every LED off. Remove it or raise the threshold, then try again.",
                    dark.PixelX, dark.PixelY)
            });
            return;
        }

        AVA_LEDPoint previous = null;
        int misses = 0;
        int lastSeen = -1;
        string status = null;
        for (int i = 0; i < maxLeds; i++)
        {
            observer.OnNext(new AVA_LEDStep
            {
                Index = i,
                Previous = previous,
                Command = string.Format("C\nS,{0},{1},{2},{3}\nT", i, r, g, b)
            });

            previous = Measure(i, gate, window, settle, delay, minSamples, cancel);
            if (previous == null) return; // workflow stopped

            if (previous.Detected)
            {
                lastSeen = i;
                misses = 0;
            }
            else if (++misses >= stopAfter)
            {
                status = string.Format("Sweep done: {0} LEDs found, stopped after {1} in a row were not seen.", lastSeen + 1, misses);
                break;
            }
        }
        if (status == null)
            status = string.Format("Sweep done: reached MaxLeds ({0}); there may be more LEDs.", maxLeds);
        if (lastSeen < 0)
            status = "Sweep done: no LEDs were seen. Check the camera, the threshold and the serial port.";

        observer.OnNext(new AVA_LEDStep
        {
            Index = -1,
            IsFinal = true,
            Command = "X",
            Previous = previous,
            LedCount = lastSeen + 1,
            Status = status
        });
        Console.WriteLine("AVA_LEDSweep: " + status);
    }

    // Waits settle ms, then averages the centroids until delay ms. Null if cancelled.
    static AVA_LEDPoint Measure(int index, object gate, Window window, int settle, int delay, int minSamples, CancellationToken cancel)
    {
        lock (gate) window.Reset();
        if (cancel.WaitHandle.WaitOne(settle)) return null;
        lock (gate) window.Open = true;
        if (cancel.WaitHandle.WaitOne(delay - settle)) return null;

        var point = new AVA_LEDPoint { Index = index, Row = -1, Column = -1, ResidualMm = double.NaN, PhysicalXMm = double.NaN, PhysicalYMm = double.NaN };
        lock (gate)
        {
            window.Open = false;
            point.Samples = window.Count;
            point.Detected = window.Count >= minSamples;
            if (window.Count > 0)
            {
                point.PixelX = window.SumX / window.Count;
                point.PixelY = window.SumY / window.Count;
                double variance = window.SumSq / window.Count - (point.PixelX * point.PixelX + point.PixelY * point.PixelY);
                point.PixelStd = Math.Sqrt(Math.Max(0, variance));
            }
            else
            {
                point.PixelX = point.PixelY = point.PixelStd = double.NaN;
            }
        }
        return point;
    }
}
