// Extensions/AVA_ZoneManager.cs
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using OpenCV.Net;
using Bonsai;

// ── 1. Zone type enum ──────────────────────────────────────────────
public enum AVA_ZoneType
{
    TriggerZone,
    RewardZone,
    Custom
}

// ── 2. Static registry ─────────────────────────────────────────────
public static class AVA_ZoneManager
{
    private static Dictionary<string, IplImage> _zones = new Dictionary<string, IplImage>();
    private static Subject<string> _zoneChanged = new Subject<string>();

    public static IObservable<string> ZoneChanged
    {
        get { return _zoneChanged.AsObservable(); }
    }

    public static void Register(string name, IplImage mask)
    {
        // Clone the mask so we own the memory
        IplImage stored = new IplImage(mask.Size, IplDepth.U8, 1);
        CV.Copy(mask, stored);

        if (_zones.ContainsKey(name))
        {
            _zones[name].Dispose();
            _zones[name] = stored;
            Console.WriteLine("ZoneManager: Updated zone '{0}' ({1}x{2})",
                name, mask.Width, mask.Height);
        }
        else
        {
            _zones.Add(name, stored);
            Console.WriteLine("ZoneManager: Registered zone '{0}' ({1}x{2})",
                name, mask.Width, mask.Height);
        }
        _zoneChanged.OnNext(name);
    }

    public static void Remove(string name)
    {
        if (_zones.ContainsKey(name))
        {
            _zones[name].Dispose();
            _zones.Remove(name);
            Console.WriteLine("ZoneManager: Removed zone '{0}'", name);
            _zoneChanged.OnNext(name);
        }
    }

    public static IplImage GetMask(string name)
    {
        if (_zones.ContainsKey(name))
        {
            return _zones[name];
        }
        return null;
    }

    public static bool Contains(string name, int x, int y)
    {
        if (!_zones.ContainsKey(name)) return false;
        IplImage mask = _zones[name];
        if (x < 0 || x >= mask.Width || y < 0 || y >= mask.Height) return false;

        byte pixelValue = Marshal.ReadByte(mask.ImageData, y * mask.WidthStep + x);
        return pixelValue > 0;
    }

    public static List<string> GetZoneNames()
    {
        return new List<string>(_zones.Keys);
    }

    public static string ResolveName(AVA_ZoneType zoneType, string customName)
    {
        if (zoneType == AVA_ZoneType.Custom)
        {
            return customName;
        }
        return zoneType.ToString();
    }

    public static void Clear()
    {
        foreach (KeyValuePair<string, IplImage> kvp in _zones)
        {
            kvp.Value.Dispose();
        }
        _zones.Clear();
        Console.WriteLine("ZoneManager: Cleared all zones");
    }
}

// ── 3. AVA_ZoneCapture ─────────────────────────────────────────────
// Takes a camera frame, thresholds it, and registers the result as a
// named zone. Gate the input (e.g. Sample with a keypress) so it only
// fires when the LEDs for that zone are lit.
[Description("Captures a camera frame, thresholds it to create a binary zone mask, and registers it with the ZoneManager.")]
public class AVA_ZoneCapture : Transform<IplImage, IplImage>
{
    [Description("Type of zone to register.")]
    public AVA_ZoneType ZoneType { get; set; }

    [Description("Custom zone name. Used when ZoneType is set to Custom.")]
    public string CustomName { get; set; }

    [Description("Brightness threshold (0-255). Pixels brighter than this are considered part of the zone.")]
    public int Threshold { get; set; }

    public AVA_ZoneCapture()
    {
        ZoneType = AVA_ZoneType.TriggerZone;
        CustomName = "MyZone";
        Threshold = 128;
    }

    public override IObservable<IplImage> Process(IObservable<IplImage> source)
    {
        return source.Select(frame =>
        {
            string name = AVA_ZoneManager.ResolveName(ZoneType, CustomName);

            // Convert to grayscale if needed
            IplImage gray;
            bool createdGray = false;
            if (frame.Channels == 1)
            {
                gray = frame;
            }
            else
            {
                gray = new IplImage(frame.Size, IplDepth.U8, 1);
                CV.CvtColor(frame, gray, ColorConversion.Bgr2Gray);
                createdGray = true;
            }

            // Threshold to create binary mask
            IplImage mask = new IplImage(frame.Size, IplDepth.U8, 1);
            CV.Threshold(gray, mask, Threshold, 255, ThresholdTypes.Binary);

            // Register with ZoneManager
            AVA_ZoneManager.Register(name, mask);

            // Clean up temporary grayscale if we created one
            if (createdGray)
            {
                gray.Dispose();
            }

            // Count non-zero pixels for logging
            int pixelCount = CV.CountNonZero(mask);
            Console.WriteLine("ZoneCapture: '{0}' captured ({1} pixels in zone)",
                name, pixelCount);

            return mask;
        });
    }
}

// ── 4. AVA_ZoneSource ───────────────────────────────────────────────
// Emits the mask image for a named zone whenever it is registered or
// updated. Wire into AVA_HUD as a colored overlay, or into native
// Bonsai nodes like FindContours.
[Description("Emits the mask image for a named zone. Re-emits when the zone is registered or updated.")]
public class AVA_ZoneSource : Source<IplImage>
{
    [Description("Type of zone to emit.")]
    public AVA_ZoneType ZoneType { get; set; }

    [Description("Custom zone name. Used when ZoneType is set to Custom.")]
    public string CustomName { get; set; }

    public AVA_ZoneSource()
    {
        ZoneType = AVA_ZoneType.TriggerZone;
        CustomName = "MyZone";
    }

    public override IObservable<IplImage> Generate()
    {
        string name = AVA_ZoneManager.ResolveName(ZoneType, CustomName);

        return AVA_ZoneManager.ZoneChanged
            .Where(changedName => changedName == name)
            .Select(changedName => AVA_ZoneManager.GetMask(changedName))
            .Where(mask => mask != null);
    }
}

// ── 5. AVA_ZoneDetector ─────────────────────────────────────────────
// Takes a centroid point (from tracking) and checks whether it falls
// inside a named zone. Outputs true/false on each input.
[Description("Checks whether a point is inside a named zone. Outputs true if inside, false if outside or zone not registered.")]
public class AVA_ZoneDetector : Transform<Point, bool>
{
    [Description("Type of zone to check.")]
    public AVA_ZoneType ZoneType { get; set; }

    [Description("Custom zone name. Used when ZoneType is set to Custom.")]
    public string CustomName { get; set; }

    public AVA_ZoneDetector()
    {
        ZoneType = AVA_ZoneType.TriggerZone;
        CustomName = "MyZone";
    }

    public override IObservable<bool> Process(IObservable<Point> source)
    {
        return source.Select(point =>
        {
            string name = AVA_ZoneManager.ResolveName(ZoneType, CustomName);
            return AVA_ZoneManager.Contains(name, point.X, point.Y);
        });
    }
}

// ── 6. AVA_ZoneLoader ───────────────────────────────────────────────
// Reads a zones CSV and calibrates each zone by lighting its LEDs,
// capturing a camera frame, thresholding, and registering the mask.
// Input: camera stream. Output: bitmask packets (wire to serial).
//
// CSV format:
//   ZoneName,ZoneType,Pattern
//   FrontLeft,TriggerZone,"0,0,0,1,1,1,0,0,0,0,0,0,0,0,0,0"
//   BackRight,RewardZone,"0,0,0,0,0,0,0,0,0,0,0,0,1,1,1,0"
//
// Wiring:
//   CameraStream → AVA_ZoneLoader → SerialWrite
//
// On subscription it loads the CSV, then sequences through each zone:
// send pattern → wait for LEDs to settle → capture → threshold →
// register → blackout → next zone. Goes silent when done.
[Description("Loads zones from a CSV file. For each zone: lights its LEDs, captures from camera, thresholds, and registers the mask. Output goes to serial.")]
public class AVA_ZoneLoader : Transform<IplImage, byte[]>
{
    // States
    private const int STATE_SEND_PATTERN = 0;
    private const int STATE_SETTLING = 1;
    private const int STATE_CAPTURING = 2;
    private const int STATE_CLEARING = 3;
    private const int STATE_DONE = 4;

    [Description("Path to the zones CSV file.")]
    public string FilePath { get; set; }

    [Description("Brightness threshold (0-255) for zone detection.")]
    public int Threshold { get; set; }

    [Description("Number of camera frames to wait after lighting LEDs before capturing.")]
    public int SettleFrames { get; set; }

    [Description("LED color as r,g,b used during calibration.")]
    public string CalibrationColor { get; set; }

    public AVA_ZoneLoader()
    {
        FilePath = "zones.csv";
        Threshold = 128;
        SettleFrames = 5;
        CalibrationColor = "255,255,255";
    }

    public override IObservable<byte[]> Process(IObservable<IplImage> source)
    {
        return Observable.Defer(() =>
        {
            // Load the CSV
            List<string> zoneNames = new List<string>();
            List<byte[]> zonePatterns = new List<byte[]>();
            LoadCSV(zoneNames, zonePatterns);

            if (zoneNames.Count == 0)
            {
                Console.WriteLine("ZoneLoader: No zones found in '{0}'", FilePath);
                return Observable.Empty<byte[]>();
            }

            Console.WriteLine("ZoneLoader: Loaded {0} zones from '{1}'", zoneNames.Count, FilePath);

            int currentIndex = 0;
            int state = STATE_SEND_PATTERN;
            int frameCount = 0;

            return source.SelectMany(frame =>
            {
                if (state == STATE_DONE)
                {
                    return Observable.Empty<byte[]>();
                }

                if (state == STATE_SEND_PATTERN)
                {
                    // Build and emit bitmask packet for current zone
                    byte[] packet = BuildBitmaskPacket(zonePatterns[currentIndex]);
                    frameCount = 0;
                    state = STATE_SETTLING;

                    // Debug: hex dump of packet bytes
                    string hex = "";
                    for (int b = 0; b < packet.Length; b++)
                    {
                        if (b > 0) hex += " ";
                        hex += packet[b].ToString("X2");
                    }
                    Console.WriteLine("ZoneLoader: Lighting zone '{0}' ({1}/{2})",
                        zoneNames[currentIndex], currentIndex + 1, zoneNames.Count);
                    Console.WriteLine("ZoneLoader PACKET [{0} bytes]: {1}", packet.Length, hex);
                    return Observable.Return(packet);
                }

                if (state == STATE_SETTLING)
                {
                    frameCount++;
                    if (frameCount >= SettleFrames)
                    {
                        state = STATE_CAPTURING;
                    }
                    return Observable.Empty<byte[]>();
                }

                if (state == STATE_CAPTURING)
                {
                    // Threshold the current frame and register the zone
                    CaptureZone(frame, zoneNames[currentIndex]);

                    // Build blackout packet (all LEDs off)
                    byte[] blackout = BuildBlackoutPacket(zonePatterns[currentIndex].Length);
                    frameCount = 0;
                    state = STATE_CLEARING;
                    return Observable.Return(blackout);
                }

                if (state == STATE_CLEARING)
                {
                    frameCount++;
                    if (frameCount >= SettleFrames)
                    {
                        currentIndex++;
                        if (currentIndex < zoneNames.Count)
                        {
                            state = STATE_SEND_PATTERN;
                        }
                        else
                        {
                            state = STATE_DONE;
                            Console.WriteLine("ZoneLoader: All {0} zones calibrated", zoneNames.Count);
                        }
                    }
                    return Observable.Empty<byte[]>();
                }

                return Observable.Empty<byte[]>();
            });
        });
    }

    private void CaptureZone(IplImage frame, string zoneName)
    {
        // Convert to grayscale if needed
        IplImage gray;
        bool createdGray = false;
        if (frame.Channels == 1)
        {
            gray = frame;
        }
        else
        {
            gray = new IplImage(frame.Size, IplDepth.U8, 1);
            CV.CvtColor(frame, gray, ColorConversion.Bgr2Gray);
            createdGray = true;
        }

        // Threshold to create binary mask
        IplImage mask = new IplImage(frame.Size, IplDepth.U8, 1);
        CV.Threshold(gray, mask, Threshold, 255, ThresholdTypes.Binary);

        // Register with ZoneManager
        AVA_ZoneManager.Register(zoneName, mask);

        int pixelCount = CV.CountNonZero(mask);
        Console.WriteLine("ZoneLoader: '{0}' captured ({1} pixels in zone)", zoneName, pixelCount);

        if (createdGray) gray.Dispose();
        mask.Dispose();
    }

    private byte[] BuildBitmaskPacket(byte[] pattern)
    {
        int[] rgb = ParseInts(CalibrationColor);
        int numLeds = pattern.Length;
        int maskBytes = (numLeds + 7) / 8;
        byte[] packet = new byte[1 + maskBytes + 3];

        // Header: immediate bitmask
        packet[0] = 0xFE;

        for (int i = 0; i < numLeds; i++)
        {
            if (pattern[i] == 1)
            {
                packet[1 + i / 8] |= (byte)(1 << (i % 8));
            }
        }

        packet[1 + maskBytes] = (byte)rgb[0];
        packet[1 + maskBytes + 1] = (byte)rgb[1];
        packet[1 + maskBytes + 2] = (byte)rgb[2];

        return packet;
    }

    private byte[] BuildBlackoutPacket(int numLeds)
    {
        int maskBytes = (numLeds + 7) / 8;
        byte[] packet = new byte[1 + maskBytes + 3];
        // Header: immediate bitmask, all mask bits 0, color 0,0,0
        packet[0] = 0xFE;
        return packet;
    }

    private void LoadCSV(List<string> names, List<byte[]> patterns)
    {
        if (!File.Exists(FilePath))
        {
            Console.WriteLine("ZoneLoader: File not found: '{0}'", FilePath);
            return;
        }

        string[] lines = File.ReadAllLines(FilePath);

        for (int lineNum = 0; lineNum < lines.Length; lineNum++)
        {
            string line = lines[lineNum].Trim();
            if (line.Length == 0) continue;

            // Skip header row
            if (lineNum == 0 && line.StartsWith("ZoneName", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Parse: ZoneName,ZoneType,"0,1,0,1,..."
            // Find first comma (after ZoneName)
            int firstComma = line.IndexOf(',');
            if (firstComma < 0) continue;

            string zoneName = line.Substring(0, firstComma).Trim();

            // Find second comma (after ZoneType)
            int secondComma = line.IndexOf(',', firstComma + 1);
            if (secondComma < 0) continue;

            // Everything after the second comma is the pattern (may be quoted)
            string patternStr = line.Substring(secondComma + 1).Trim();

            // Strip surrounding quotes if present
            if (patternStr.Length >= 2 && patternStr[0] == '"' && patternStr[patternStr.Length - 1] == '"')
            {
                patternStr = patternStr.Substring(1, patternStr.Length - 2);
            }

            string[] parts = patternStr.Split(',');
            byte[] pattern = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                pattern[i] = byte.Parse(parts[i].Trim());
            }

            names.Add(zoneName);
            patterns.Add(pattern);
        }
    }

    private int[] ParseInts(string csv)
    {
        string[] parts = csv.Split(',');
        int[] values = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            values[i] = int.Parse(parts[i].Trim());
        return values;
    }
}
