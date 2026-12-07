// AVA_LEDPicker.cs
// Opens a window with a schematic of the LEDs in led_map.json (one dot per LED).
// Click dots to select them, then press a colour key to light them in that colour.
//
// Controls (the picker window must have focus):
//   Click dot        select / deselect that LED
//   R G U W          light the selected LEDs red / green / blue (U, as in blUe) / white;
//                    an LED that is already that colour turns off instead (toggle)
//   K                turn the selected LEDs off
//   A                select all
//   C                clear the selection
//   X or Escape      blackout: all LEDs off and selection cleared
//
// Colouring only changes the selected LEDs; every other LED keeps its colour, so
// you can build up a mixed pattern (e.g. select 0-3, R; select 4-7, U). The
// selection clears after each colour key, ready for the next group.
//
// Dot colours:  dark = off,  filled = lit in that colour,  gold ring = selected.
//
// Output: a full-frame packet (byte[]) for the firmware's immediate full-frame
// mode: header 0xFF + R,G,B for every LED (LED 0 first). One packet sets every
// LED in a single show(), so there is no flicker. At 16 LEDs it is 49 bytes,
// inside the Arduino's 64-byte serial buffer. Send it with SerialWrite (not
// SerialWriteLine).
//
// Workflow wiring:
//   CreateSerialPort (ArduinoPort)
//   KeyDown (R) → AVA_LEDPicker → SerialWrite (ArduinoPort)
//
// With an input, each trigger opens the window, or brings it to the front if it
// is already open. The map file is re-read every time the window opens, so a new
// LED mapping is picked up without restarting. Without an input, the window opens
// as soon as the workflow starts. You can close the window and trigger it again;
// stopping the workflow closes it.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Windows.Forms;
using Bonsai;
using Newtonsoft.Json;

[Description("Opens a clickable schematic of the LEDs in an LED map JSON. Click dots to select, R/G/U/W to light them red/green/blue/white, K = off, X/Esc = blackout. Outputs full-frame packets for SerialWrite.")]
public class AVA_LEDPicker : Source<byte[]>
{
    [Description("Path to the LED map saved by AVA_LEDMapper. Relative paths are from the workflow's folder.")]
    [Editor("Bonsai.Design.OpenFileNameEditor, Bonsai.Design", "System.Drawing.Design.UITypeEditor, System.Drawing, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
    public string MapPath { get; set; }

    [Description("Must equal NUM_LEDS in AVA_Controller.ino; sets the full-frame packet length.")]
    public int FirmwareLedCount { get; set; }

    [Description("True: lay dots out by physical position (mm, as seen from above). False: by camera pixel position.")]
    public bool UsePhysicalLayout { get; set; }

    [Description("Brightness of the colour keys, 0-255 (255 = full). Read when the window opens.")]
    public int Brightness { get; set; }

    public AVA_LEDPicker()
    {
        MapPath = "led_map.json";
        FirmwareLedCount = 16;
        UsePhysicalLayout = true;
        Brightness = 255;
    }

    // No input: open the window as soon as the workflow starts.
    public override IObservable<byte[]> Generate()
    {
        return Generate(Observable.Return(0));
    }

    // With an input (e.g. KeyDown R): open the window on each trigger,
    // or bring it to the front if it is already open.
    public IObservable<byte[]> Generate<TSource>(IObservable<TSource> source)
    {
        return Observable.Create<byte[]>(observer =>
        {
            var gate = new object();
            PickerForm current = null;
            bool disposed = false;

            var subscription = source.Subscribe(_ =>
            {
                lock (gate)
                {
                    if (disposed) return;
                    if (current != null && !current.IsDisposed)
                    {
                        Invoke(current, current.BringUp);
                        return;
                    }
                    current = OpenWindow(observer);
                }
            }, observer.OnError);

            return Disposable.Create(() =>
            {
                subscription.Dispose();
                lock (gate)
                {
                    disposed = true;
                    if (current != null && !current.IsDisposed)
                        Invoke(current, current.Close);
                }
            });
        });
    }

    static void Invoke(Form form, Action action)
    {
        try { form.BeginInvoke(action); }
        catch (InvalidOperationException) { } // window is closing or already gone
    }

    // Loads the map and shows the window on its own UI thread. Returns null if the
    // map can't be loaded; the error is printed and the workflow keeps running.
    PickerForm OpenWindow(IObserver<byte[]> observer)
    {
        AVA_LEDMap map;
        try
        {
            map = JsonConvert.DeserializeObject<AVA_LEDMap>(File.ReadAllText(MapPath));
            if (map == null || map.Points == null || map.Points.Count == 0)
                throw new InvalidDataException("the map has no LED points");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("AVA_LEDPicker: could not load LED map '{0}': {1}", MapPath, ex.Message);
            return null;
        }

        int ledCount = FirmwareLedCount;
        int level = Math.Max(0, Math.Min(255, Brightness));
        bool physical = UsePhysicalLayout;
        string mapName = Path.GetFileName(MapPath);

        PickerForm form = null;
        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            form = new PickerForm(map, physical, level, mapName);
            form.Send = (lit, description) =>
            {
                Console.WriteLine("AVA_LEDPicker: " + description);
                observer.OnNext(BuildFullFrame(lit, ledCount));
            };
            form.Shown += (s, e) => ready.Set();
            Application.Run(form);
            ready.Set();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "AVA_LEDPicker";
        thread.Start();
        ready.Wait();
        return form;
    }

    // Same layout as AVA_FullframeMessage: 0xFF, then R,G,B for LED 0, LED 1, ...
    // LEDs not in 'lit' are off.
    static byte[] BuildFullFrame(IDictionary<int, Color> lit, int ledCount)
    {
        var packet = new byte[1 + ledCount * 3];
        packet[0] = 0xFF;
        foreach (var kv in lit)
        {
            int i = kv.Key;
            if (i < 0 || i >= ledCount) continue;
            packet[1 + i * 3] = kv.Value.R;
            packet[2 + i * 3] = kv.Value.G;
            packet[3 + i * 3] = kv.Value.B;
        }
        return packet;
    }

    class PickerForm : Form
    {
        const float DotRadius = 22f;
        const float Pad = 50f;

        readonly AVA_LEDMap map;
        readonly bool physical;
        readonly Dictionary<Keys, Color> colourKeys;
        readonly Dictionary<Keys, string> colourNames;
        readonly SortedSet<int> selected = new SortedSet<int>();
        readonly SortedDictionary<int, Color> lit = new SortedDictionary<int, Color>();
        readonly Dictionary<int, PointF> screen = new Dictionary<int, PointF>();
        readonly Label status;

        // Called with the full set of lit LEDs and a line for the console.
        public Action<IDictionary<int, Color>, string> Send;

        public PickerForm(AVA_LEDMap map, bool physical, int level, string mapName)
        {
            this.map = map;
            this.physical = physical;
            colourKeys = new Dictionary<Keys, Color>
            {
                { Keys.R, Color.FromArgb(level, 0, 0) },
                { Keys.G, Color.FromArgb(0, level, 0) },
                { Keys.U, Color.FromArgb(0, 0, level) },
                { Keys.W, Color.FromArgb(level, level, level) }
            };
            colourNames = new Dictionary<Keys, string>
            {
                { Keys.R, "red" }, { Keys.G, "green" }, { Keys.U, "blue" }, { Keys.W, "white" }
            };

            Text = "AVA LED Picker - " + mapName;
            ClientSize = new Size(560, 600);
            MinimumSize = new Size(300, 320);
            BackColor = Color.FromArgb(30, 30, 34);
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.CenterScreen;

            status = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                ForeColor = Color.Gainsboro,
                BackColor = Color.FromArgb(45, 45, 50),
                Font = new Font("Segoe UI", 9f),
                Padding = new Padding(8, 4, 8, 4)
            };
            Controls.Add(status);

            Resize += (s, e) => { LayoutDots(); Invalidate(); };
            MouseDown += OnClick;
            KeyDown += OnKey;
            LayoutDots();
            UpdateStatus();
        }

        public void BringUp()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
        }

        void LayoutDots()
        {
            screen.Clear();
            var pts = map.Points;
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            foreach (var p in pts)
            {
                double x = X(p), y = Y(p);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            float w = ClientSize.Width - 2 * Pad;
            float h = ClientSize.Height - status.Height - 2 * Pad;
            double spanX = Math.Max(maxX - minX, 1e-6), spanY = Math.Max(maxY - minY, 1e-6);
            double scale = Math.Min(w / spanX, h / spanY);
            float offX = Pad + (float)(w - spanX * scale) / 2f;
            float offY = Pad + (float)(h - spanY * scale) / 2f;
            foreach (var p in pts)
            {
                // Physical +Y points up (row 0 at top); pixel +Y points down.
                float sx = offX + (float)((X(p) - minX) * scale);
                float sy = physical
                    ? offY + (float)((maxY - Y(p)) * scale)
                    : offY + (float)((Y(p) - minY) * scale);
                screen[p.Index] = new PointF(sx, sy);
            }
        }

        double X(AVA_LEDPoint p) { return physical ? p.PhysicalXMm : p.PixelX; }
        double Y(AVA_LEDPoint p) { return physical ? p.PhysicalYMm : p.PixelY; }

        // Lit dots are drawn at full saturation so dim brightness settings stay visible on screen.
        static Color ScreenColour(Color c)
        {
            int max = Math.Max(c.R, Math.Max(c.G, c.B));
            if (max == 0) return c;
            return Color.FromArgb(c.R * 255 / max, c.G * 255 / max, c.B * 255 / max);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var gfx = e.Graphics;
            gfx.SmoothingMode = SmoothingMode.AntiAlias;
            using (var idlePen = new Pen(Color.FromArgb(120, 120, 130), 2f))
            using (var selPen = new Pen(Color.Gold, 4f))
            using (var offBrush = new SolidBrush(Color.FromArgb(55, 55, 62)))
            using (var font = new Font("Segoe UI", 10f, FontStyle.Bold))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                foreach (var p in map.Points)
                {
                    PointF c;
                    if (!screen.TryGetValue(p.Index, out c)) continue;
                    var rect = new RectangleF(c.X - DotRadius, c.Y - DotRadius, 2 * DotRadius, 2 * DotRadius);

                    Color ledColour;
                    bool isLit = lit.TryGetValue(p.Index, out ledColour);
                    Color fill = isLit ? ScreenColour(ledColour) : offBrush.Color;
                    using (var fillBrush = new SolidBrush(fill))
                        gfx.FillEllipse(fillBrush, rect);
                    gfx.DrawEllipse(idlePen, rect);
                    if (selected.Contains(p.Index))
                        gfx.DrawEllipse(selPen, RectangleF.Inflate(rect, 5f, 5f));

                    // Dark label on a bright dot (white, green), light label otherwise.
                    var textColour = isLit && fill.GetBrightness() > 0.45f && fill.G > 128 ? Color.Black : Color.White;
                    using (var textBrush = new SolidBrush(p.Detected ? textColour : Color.OrangeRed))
                        gfx.DrawString(p.Index.ToString(), font, textBrush, c, fmt);
                }
            }
        }

        void OnClick(object sender, MouseEventArgs e)
        {
            foreach (var kv in screen)
            {
                float dx = e.X - kv.Value.X, dy = e.Y - kv.Value.Y;
                if (dx * dx + dy * dy <= DotRadius * DotRadius * 1.3f)
                {
                    if (!selected.Remove(kv.Key)) selected.Add(kv.Key);
                    UpdateStatus();
                    Invalidate();
                    return;
                }
            }
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            Color colour;
            if (colourKeys.TryGetValue(e.KeyCode, out colour))
            {
                if (selected.Count > 0)
                {
                    // Toggle per LED: already this colour -> off; otherwise -> this colour.
                    var turnedOn = new List<int>();
                    var turnedOff = new List<int>();
                    foreach (int i in selected)
                    {
                        Color current;
                        if (lit.TryGetValue(i, out current) && current == colour)
                        {
                            lit.Remove(i);
                            turnedOff.Add(i);
                        }
                        else
                        {
                            lit[i] = colour;
                            turnedOn.Add(i);
                        }
                    }
                    var parts = new List<string>();
                    if (turnedOn.Count > 0) parts.Add(string.Format("LEDs {0} {1}", string.Join(",", turnedOn), colourNames[e.KeyCode]));
                    if (turnedOff.Count > 0) parts.Add(string.Format("LEDs {0} off", string.Join(",", turnedOff)));
                    Send(lit, string.Join("; ", parts));
                    selected.Clear();
                }
            }
            else
            {
                switch (e.KeyCode)
                {
                    case Keys.K:
                        if (selected.Count > 0)
                        {
                            foreach (int i in selected) lit.Remove(i);
                            Send(lit, string.Format("LEDs {0} off", string.Join(",", selected)));
                            selected.Clear();
                        }
                        break;
                    case Keys.A:
                        foreach (var p in map.Points) selected.Add(p.Index);
                        break;
                    case Keys.C:
                        selected.Clear();
                        break;
                    case Keys.X:
                    case Keys.Escape:
                        selected.Clear();
                        lit.Clear();
                        Send(lit, "all LEDs off");
                        break;
                    default:
                        return;
                }
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
            UpdateStatus();
            Invalidate();
        }

        void UpdateStatus()
        {
            var litText = new List<string>();
            foreach (var kv in lit)
                litText.Add(kv.Key + NameOf(kv.Value));
            status.Text = string.Format(
                "Selected: {0}     Lit: {1}\n[click] select   [R/G/U/W] red/green/blue/white   [K] off   [A] all   [C] clear   [X/Esc] blackout",
                selected.Count == 0 ? "none" : string.Join(", ", selected),
                litText.Count == 0 ? "none" : string.Join(", ", litText));
        }

        string NameOf(Color c)
        {
            foreach (var kv in colourKeys)
                if (kv.Value == c) return colourNames[kv.Key].Substring(0, 1).ToUpperInvariant();
            return "?";
        }
    }
}
