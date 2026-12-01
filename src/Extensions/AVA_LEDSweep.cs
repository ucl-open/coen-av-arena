// AVA_LEDSweep.cs
// On each trigger (e.g. a KeyDown), lights the LEDs one at a time, one every DelayMs,
// and then blacks everything out.
//
// This node is the ONLY place that decides which LED is on and when. Everything
// downstream (the serial port and AVA_LEDMapper) reads the same AVA_LEDStep stream,
// so they can never drift out of sync the way two separate timers can.
//
// Workflow wiring:
//   KeyDown (U) → AVA_LEDSweep ─┬→ Command (MemberSelector) → SerialWriteLine (ArduinoPort)
//                               └→ AVA_LEDMapper (Source1)
//
// Each step's Command uses the firmware's staged commands so the previous LED
// goes off and the next one comes on in the same show() — no flicker, no frame
// where two LEDs are lit:
//   "C\nS,<id>,r,g,b\nT"   clear buffer, stage one LED, show
// SerialWriteLine adds the final newline, and the Arduino splits on '\n', so this
// arrives as three separate ASCII commands.

using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Threading;
using Bonsai;

public class AVA_LEDStep
{
    [Description("Index of the LED that is lit in this step, or -1 for the final all-off step.")]
    public int Index { get; set; }

    [Description("Total number of LEDs in this sweep.")]
    public int Total { get; set; }

    [Description("True on the final all-off step that ends the sweep.")]
    public bool IsFinal { get; set; }

    [Description("ASCII command(s) to send to the Arduino with SerialWriteLine.")]
    public string Command { get; set; }

    public override string ToString()
    {
        return IsFinal
            ? string.Format("Sweep done ({0} LEDs)", Total)
            : string.Format("LED {0}/{1}", Index, Total);
    }
}

[Description("On each trigger, lights LEDs 0..LedCount-1 one at a time (DelayMs apart), then turns all off. Outputs an AVA_LEDStep per LED; send its Command to SerialWriteLine and feed the steps into AVA_LEDMapper.")]
public class AVA_LEDSweep : Combinator<AVA_LEDStep>
{
    [Description("Number of LEDs to sweep through, starting at LED 0.")]
    public int LedCount { get; set; }

    [Description("Time each LED stays on, in milliseconds. Must be longer than AVA_LEDMapper.SettleMs.")]
    public int DelayMs { get; set; }

    [Description("Red value of the lit LED, 0-255.")]
    public int ColourR { get; set; }

    [Description("Green value of the lit LED, 0-255.")]
    public int ColourG { get; set; }

    [Description("Blue value of the lit LED, 0-255.")]
    public int ColourB { get; set; }

    public AVA_LEDSweep()
    {
        LedCount = 16;
        DelayMs = 1000;
        ColourR = 255;
        ColourG = 255;
        ColourB = 255;
    }

    public override IObservable<AVA_LEDStep> Process<TSource>(IObservable<TSource> source)
    {
        return Observable.Defer(() =>
        {
            // Ignore extra key presses while a sweep is already running.
            int running = 0;
            return source
                .Where(_ => Interlocked.CompareExchange(ref running, 1, 0) == 0)
                .SelectMany(_ => Sweep().Finally(() => Interlocked.Exchange(ref running, 0)));
        });
    }

    IObservable<AVA_LEDStep> Sweep()
    {
        // Read the properties once, so editing them mid-sweep can't break the sequence.
        int total = LedCount;
        int r = ColourR, g = ColourG, b = ColourB;
        TimeSpan period = TimeSpan.FromMilliseconds(DelayMs);

        // Tick 0 fires immediately (LED 0), tick N is the final all-off step.
        return Observable.Timer(TimeSpan.Zero, period)
            .Take(total + 1)
            .Select(tick =>
            {
                int i = (int)tick;
                if (i < total)
                {
                    return new AVA_LEDStep
                    {
                        Index = i,
                        Total = total,
                        IsFinal = false,
                        Command = string.Format("C\nS,{0},{1},{2},{3}\nT", i, r, g, b)
                    };
                }
                return new AVA_LEDStep
                {
                    Index = -1,
                    Total = total,
                    IsFinal = true,
                    Command = "X"
                };
            });
    }
}
