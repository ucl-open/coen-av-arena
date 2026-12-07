// AVA_LEDPicker.cs
// Opens a window with a schematic of the LEDs in led_map.json. It starts on an
// overview of every tile; click a tile to see its LEDs (one dot per LED), click
// dots to select them, then press a colour key to light them in that colour.
//
// Tiles are counted along the chain: every tile has LedsPerTile LEDs, so tile 1
// is LEDs 0 to LedsPerTile-1, tile 2 the next LedsPerTile, and so on.
//
// Controls (the picker window must have focus):
//   Overview of all tiles:
//     Click tile       show that tile's LEDs
//   One tile's LEDs:
//     Click dot        select / deselect that LED
//     Backspace        back to the overview (or the Back button)
//   Both:
//     R G U W          light the selected LEDs red / green / blue (U, as in blUe) / white;
//                      an LED that is already that colour turns off instead (toggle)
//     K                turn the selected LEDs off
//     A                select all (every LED in the overview, the tile's LEDs in a tile)
//     C                clear the selection
//     X or Escape      blackout: all LEDs off and selection cleared
//
// Colouring only changes the selected LEDs; every other LED keeps its colour, so
// you can build up a mixed pattern (e.g. select 0-3, R; select 4-7, U), across
// tiles too. The selection clears after each colour key, ready for the next group.
//
// Dot colours:  dark = off,  filled = lit in that colour,  gold ring = selected.
// A tile with a gold border has selected LEDs.
//
// Output: a full-frame packet (byte[]) for the firmware's immediate full-frame
// mode: header 0xFF + R,G,B for every LED (LED 0 first). One packet sets every
// LED in a single show(), so there is no flicker. At 400 LEDs it is 1201 bytes;
// the firmware reads it byte by byte as it arrives. Send it with SerialWrite (not
// SerialWriteLine).
//
// LEDs the camera did not see during mapping have no position and get no dot.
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

[Description("Opens a clickable schematic of the LEDs in an LED map JSON: an overview of the tiles first, then one tile's LEDs. Click dots to select, R/G/U/W to light them red/green/blue/white, K = off, Backspace = back to tiles, X/Esc = blackout. Outputs full-frame packets for SerialWrite.")]
public class AVA_LEDPicker : Source<byte[]>
{
    [Description("Path to the LED map saved by AVA_LEDMapper. Relative paths are from the workflow's folder.")]
    [Editor("Bonsai.Design.OpenFileNameEditor, Bonsai.Design", "System.Drawing.Design.UITypeEditor, System.Drawing, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
    public string MapPath { get; set; }

    [Description("Must equal NUM_LEDS in AVA_Controller.ino; sets the full-frame packet length.")]
    public int FirmwareLedCount { get; set; }

    [Description("Number of LEDs on one tile. Tiles are counted along the chain: tile 1 is LEDs 0 to LedsPerTile-1, and so on. Read when the window opens.")]
    public int LedsPerTile { get; set; }

    [Description("True: lay dots out by physical position (mm, as seen from above). False: by camera pixel position.")]
    public bool UsePhysicalLayout { get; set; }

    [Description("Brightness of the colour keys, 0-255 (255 = full). Read when the window opens.")]
    public int Brightness { get; set; }

    public AVA_LEDPicker()
    {
        MapPath = "led_map.json";
        FirmwareLedCount = 16;
        LedsPerTile = 16;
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
        int ledsPerTile = LedsPerTile;
        string mapName = Path.GetFileName(MapPath);

        PickerForm form = null;
        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            form = new PickerForm(map, physical, level, ledsPerTile, mapName);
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
        const float MaxDotRadius = 22f;
        const float MinDotRadius = 3f;
        const float Pad = 40f;
        const int Overview = -1;

        readonly AVA_LEDMap map;
        readonly bool physical;
        readonly int ledsPerTile;
        readonly Dictionary<Keys, Color> colourKeys;
        readonly Dictionary<Keys, string> colourNames;
        readonly SortedSet<int> selected = new SortedSet<int>();
        readonly SortedDictionary<int, Color> lit = new SortedDictionary<int, Color>();
        readonly SortedDictionary<int, List<AVA_LEDPoint>> tiles = new SortedDictionary<int, List<AVA_LEDPoint>>();
        readonly Dictionary<int, PointF> screen = new Dictionary<int, PointF>();
        readonly Dictionary<int, RectangleF> tileRects = new Dictionary<int, RectangleF>();
        readonly Label status;
        readonly Label title;
        readonly Button back;
        int currentTile = Overview;
        float dotRadius = MaxDotRadius;

        // Called with the full set of lit LEDs and a line for the console.
        public Action<IDictionary<int, Color>, string> Send;

        public PickerForm(AVA_LEDMap map, bool physical, int level, int ledsPerTile, string mapName)
        {
            this.map = map;
            this.physical = physical;
            this.ledsPerTile = Math.Max(1, ledsPerTile);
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

            // Every tile the chain reaches, even one whose LEDs were all missed.
            int ledCount = map.LedCount;
            foreach (var p in map.Points) ledCount = Math.Max(ledCount, p.Index + 1);
            for (int t = 0; t * this.ledsPerTile < ledCount; t++) tiles[t] = new List<AVA_LEDPoint>();
            foreach (var p in map.Points)
                if (p.Index >= 0) tiles[p.Index / this.ledsPerTile].Add(p);

            Text = "AVA LED Picker - " + mapName;
            ClientSize = new Size(640, 640);
            MinimumSize = new Size(320, 360);
            BackColor = Color.FromArgb(30, 30, 34);
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.CenterScreen;

            var top = new Panel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = Color.FromArgb(45, 45, 50),
                Padding = new Padding(6, 5, 6, 5)
            };
            back = new Button
            {
                Text = "< Back",
                Dock = DockStyle.Left,
                Width = 80,
                TabStop = false,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.Gainsboro,
                BackColor = Color.FromArgb(60, 60, 66)
            };
            back.Click += (s, e) => { ShowTile(Overview); Focus(); };
            title = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(10, 0, 0, 0)
            };
            top.Controls.Add(title);
            top.Controls.Add(back);
            Controls.Add(top);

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

            Resize += (s, e) => { LayoutView(); Invalidate(); };
            MouseDown += OnClick;
            KeyDown += OnKey;
            ShowTile(Overview);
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

        void ShowTile(int tile)
        {
            currentTile = tile;
            back.Enabled = tile != Overview;
            if (tile == Overview)
            {
                var empty = new List<string>();
                foreach (var kv in tiles)
                    if (!HasPosition(kv.Value)) empty.Add((kv.Key + 1).ToString());
                title.Text = string.Format("All {0} tiles - click a tile to pick its LEDs{1}",
                    tiles.Count, empty.Count > 0 ? "   (no LEDs seen on tile " + string.Join(", ", empty) + ")" : "");
            }
            else
            {
                int first = tile * ledsPerTile;
                title.Text = string.Format("Tile {0}  (LEDs {1}-{2})", tile + 1, first, first + ledsPerTile - 1);
            }
            LayoutView();
            UpdateStatus();
            Invalidate();
        }

        // The LEDs on screen now: all of them in the overview, else the tile's.
        IEnumerable<AVA_LEDPoint> InView()
        {
            if (currentTile == Overview) return map.Points;
            List<AVA_LEDPoint> pts;
            return tiles.TryGetValue(currentTile, out pts) ? pts : new List<AVA_LEDPoint>();
        }

        bool HasPosition(AVA_LEDPoint p) { return IsFinite(X(p)) && IsFinite(Y(p)); }

        bool HasPosition(List<AVA_LEDPoint> pts)
        {
            foreach (var p in pts) if (HasPosition(p)) return true;
            return false;
        }

        void LayoutView()
        {
            screen.Clear();
            tileRects.Clear();

            // An LED the camera did not see has no position, so it gets no dot.
            var pts = new List<AVA_LEDPoint>();
            foreach (var p in InView())
                if (HasPosition(p)) pts.Add(p);
            if (pts.Count == 0) return;

            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            foreach (var p in pts)
            {
                double x = X(p), y = Y(p);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            float left = Pad, topEdge = title.Parent.Height + Pad;
            float w = ClientSize.Width - 2 * Pad;
            float h = ClientSize.Height - title.Parent.Height - status.Height - 2 * Pad;
            if (w < 1 || h < 1) return;
            double spanX = Math.Max(maxX - minX, 1e-6), spanY = Math.Max(maxY - minY, 1e-6);
            double scale = Math.Min(w / spanX, h / spanY);
            float offX = left + (float)(w - spanX * scale) / 2f;
            float offY = topEdge + (float)(h - spanY * scale) / 2f;
            foreach (var p in pts)
            {
                // Physical +Y points up (row 0 at top); pixel +Y points down.
                float sx = offX + (float)((X(p) - minX) * scale);
                float sy = physical
                    ? offY + (float)((maxY - Y(p)) * scale)
                    : offY + (float)((Y(p) - minY) * scale);
                screen[p.Index] = new PointF(sx, sy);
            }

            // Dots as big as they can be without touching their nearest neighbour.
            double nearest = double.MaxValue;
            var spots = new List<PointF>(screen.Values);
            for (int i = 0; i < spots.Count; i++)
                for (int j = i + 1; j < spots.Count; j++)
                {
                    double dx = spots[i].X - spots[j].X, dy = spots[i].Y - spots[j].Y;
                    nearest = Math.Min(nearest, dx * dx + dy * dy);
                }
            float pitch = spots.Count < 2 ? 4 * MaxDotRadius : (float)Math.Sqrt(nearest);
            // The overview only needs to show which LEDs are lit: small dots, so the
            // tile numbers on top stay readable.
            dotRadius = currentTile == Overview
                ? Math.Max(2f, Math.Min(8f, 0.22f * pitch))
                : Math.Max(MinDotRadius, Math.Min(MaxDotRadius, 0.4f * pitch));

            if (currentTile != Overview) return;
            foreach (var kv in tiles)
            {
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                foreach (var p in kv.Value)
                {
                    PointF c;
                    if (!screen.TryGetValue(p.Index, out c)) continue;
                    x0 = Math.Min(x0, c.X); y0 = Math.Min(y0, c.Y);
                    x1 = Math.Max(x1, c.X); y1 = Math.Max(y1, c.Y);
                }
                if (x0 > x1) continue; // no LED of this tile was seen
                // Just under half an LED spacing: tiles that touch get boxes that don't overlap.
                float margin = Math.Min(0.45f * pitch, 30f);
                tileRects[kv.Key] = RectangleF.FromLTRB(x0 - margin, y0 - margin, x1 + margin, y1 + margin);
            }
        }

        double X(AVA_LEDPoint p) { return physical ? p.PhysicalXMm : p.PixelX; }
        double Y(AVA_LEDPoint p) { return physical ? p.PhysicalYMm : p.PixelY; }
        static bool IsFinite(double d) { return !double.IsNaN(d) && !double.IsInfinity(d); }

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

            if (currentTile == Overview)
            {
                using (var tileBrush = new SolidBrush(Color.FromArgb(42, 42, 48)))
                using (var tilePen = new Pen(Color.FromArgb(110, 110, 120), 2f))
                using (var tileSelPen = new Pen(Color.Gold, 3f))
                {
                    foreach (var kv in tileRects)
                    {
                        bool anySelected = false;
                        foreach (var p in tiles[kv.Key]) if (selected.Contains(p.Index)) { anySelected = true; break; }
                        gfx.FillRectangle(tileBrush, kv.Value);
                        var r = kv.Value;
                        gfx.DrawRectangle(anySelected ? tileSelPen : tilePen, r.X, r.Y, r.Width, r.Height);
                    }
                }
            }

            DrawDots(gfx);
            if (currentTile == Overview) DrawTileNumbers(gfx);
        }

        // Each tile's number, centred on the tile over a dark backing.
        void DrawTileNumbers(Graphics gfx)
        {
            using (var backing = new SolidBrush(Color.FromArgb(190, 25, 25, 30)))
            using (var text = new SolidBrush(Color.White))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                foreach (var kv in tileRects)
                {
                    var r = kv.Value;
                    float size = Math.Max(8f, Math.Min(28f, Math.Min(r.Width, r.Height) * 0.28f));
                    using (var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
                    {
                        string label = (kv.Key + 1).ToString();
                        var extent = gfx.MeasureString(label, font);
                        var centre = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
                        gfx.FillRectangle(backing, centre.X - extent.Width / 2 - 4, centre.Y - extent.Height / 2, extent.Width + 8, extent.Height);
                        gfx.DrawString(label, font, text, centre, fmt);
                    }
                }
            }
        }

        void DrawDots(Graphics gfx)
        {
            bool labels = currentTile != Overview && dotRadius >= 9f;
            using (var idlePen = new Pen(Color.FromArgb(120, 120, 130), Math.Max(1f, dotRadius / 11f)))
            using (var selPen = new Pen(Color.Gold, Math.Max(2f, dotRadius / 5.5f)))
            using (var offBrush = new SolidBrush(Color.FromArgb(55, 55, 62)))
            using (var font = new Font("Segoe UI", Math.Max(6f, dotRadius * 0.45f), FontStyle.Bold))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                foreach (var p in InView())
                {
                    PointF c;
                    if (!screen.TryGetValue(p.Index, out c)) continue;
                    var rect = new RectangleF(c.X - dotRadius, c.Y - dotRadius, 2 * dotRadius, 2 * dotRadius);

                    Color ledColour;
                    bool isLit = lit.TryGetValue(p.Index, out ledColour);
                    Color fill = isLit ? ScreenColour(ledColour) : offBrush.Color;
                    using (var fillBrush = new SolidBrush(fill))
                        gfx.FillEllipse(fillBrush, rect);
                    gfx.DrawEllipse(idlePen, rect);
                    if (selected.Contains(p.Index))
                        gfx.DrawEllipse(selPen, RectangleF.Inflate(rect, dotRadius / 4.4f, dotRadius / 4.4f));

                    if (!labels) continue;
                    // Dark label on a bright dot (white, green), light label otherwise.
                    var textColour = isLit && fill.GetBrightness() > 0.45f && fill.G > 128 ? Color.Black : Color.White;
                    using (var textBrush = new SolidBrush(p.Detected ? textColour : Color.OrangeRed))
                        gfx.DrawString(p.Index.ToString(), font, textBrush, c, fmt);
                }
            }
        }

        void OnClick(object sender, MouseEventArgs e)
        {
            if (currentTile == Overview)
            {
                foreach (var kv in tileRects)
                {
                    if (kv.Value.Contains(e.Location))
                    {
                        ShowTile(kv.Key);
                        return;
                    }
                }
                return;
            }

            foreach (var kv in screen)
            {
                float dx = e.X - kv.Value.X, dy = e.Y - kv.Value.Y;
                if (dx * dx + dy * dy <= dotRadius * dotRadius * 1.3f)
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
                        foreach (var p in InView()) selected.Add(p.Index);
                        break;
                    case Keys.C:
                        selected.Clear();
                        break;
                    case Keys.Back:
                        if (currentTile == Overview) return;
                        ShowTile(Overview);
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
            var selText = new List<string>();
            foreach (int i in selected) selText.Add(i.ToString());
            string keys = currentTile == Overview
                ? "[click] open tile   [A] select all   [R/G/U/W] colour   [K] off   [C] clear   [X/Esc] blackout"
                : "[click] select   [R/G/U/W] red/green/blue/white   [K] off   [A] all   [C] clear   [Bksp] tiles   [X/Esc] blackout";
            status.Text = string.Format("Selected: {0}     Lit: {1}\n{2}", Summary(selText), Summary(litText), keys);
        }

        // A short list in full; a long one as a count, so the line stays readable.
        static string Summary(List<string> items)
        {
            if (items.Count == 0) return "none";
            if (items.Count <= 12) return string.Join(", ", items);
            return items.Count + " LEDs";
        }

        string NameOf(Color c)
        {
            foreach (var kv in colourKeys)
                if (kv.Value == c) return colourNames[kv.Key].Substring(0, 1).ToUpperInvariant();
            return "?";
        }
    }
}
