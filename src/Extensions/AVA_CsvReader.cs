// AVA_CsvReader.cs
// Reads a CSV file with two modes:
//
//   1. Load-all (generic trigger):  any non-int input triggers a full load
//      and returns all rows as object[][].  Prints a summary to console.
//
//   2. Single-row (int input):  returns the columns for a 1-based row
//      number.  Lazy-loads the file on first call.
//
// ScanPattern controls field parsing:
//   %s → string (default)    %f → double    %d → int
//   Single specifier applies to all columns.
//   Mixed pattern (e.g. %s%f%d) applies per column, cycling.
//   Fields that fail to parse fall back to string.
//
// Properties mirror the native io:CsvReader (FilePath, Separator,
// ScanPattern, SkipRows) so AVA_CsvReader is a drop-in replacement
// that also logs to console.
//
// Wiring examples:
//   Load-all:   trigger → AVA_CsvReader → BehaviorSubject("TrialArray")
//   Single-row: TrialNumber (int) → AVA_CsvReader → process columns
//
// @hamid

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reactive.Linq;
using Bonsai;

[Description("Reads a CSV file. Trigger with any input to load all rows (object[][]), or pass an int to get a single 1-based row (object[]). ScanPattern controls field types: %s (string), %f (double), %d (int).")]
public class AVA_CsvReader : Combinator<object[][]>
{
    private object[][] _rows;
    private bool _loaded;
    private string _filePath;
    private string _separator;
    private string _scanPattern;
    private int _skipRows;

    [Description("Path to the CSV file (relative to Bonsai working directory).")]
    public string FilePath
    {
        get { return _filePath; }
        set { _filePath = value; }
    }

    [Description("Column delimiter character. Default is comma.")]
    public string Separator
    {
        get { return _separator; }
        set { _separator = value; }
    }

    [Description("Field type pattern. %s = string, %f = double, %d = int. Single specifier applies to all columns; mixed (e.g. %s%f%d) applies per column, cycling.")]
    public string ScanPattern
    {
        get { return _scanPattern; }
        set { _scanPattern = value; }
    }

    [Description("Number of rows to skip from the top of the file (e.g. 1 to skip a header row).")]
    public int SkipRows
    {
        get { return _skipRows; }
        set { _skipRows = value; }
    }

    public AVA_CsvReader()
    {
        _filePath = "";
        _separator = ",";
        _scanPattern = "%s";
        _skipRows = 0;
        _loaded = false;
    }

    private void Load()
    {
        _loaded = false;

        if (!File.Exists(_filePath))
        {
            Console.WriteLine(String.Format(
                "CsvReader: File not found: '{0}'", _filePath));
            _rows = new object[0][];
            _loaded = true;
            return;
        }

        char[] typeSpec = ParseScanPattern(_scanPattern);
        string[] lines = File.ReadAllLines(_filePath);
        List<object[]> dataRows = new List<object[]>();
        int skipped = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0) continue;

            if (skipped < _skipRows)
            {
                skipped++;
                continue;
            }

            string[] columns = SplitCsvLine(line, _separator);
            object[] parsed = new object[columns.Length];
            for (int c = 0; c < columns.Length; c++)
            {
                parsed[c] = ConvertField(columns[c], typeSpec[c % typeSpec.Length]);
            }
            dataRows.Add(parsed);
        }

        _rows = dataRows.ToArray();
        _loaded = true;

        int numColumns = _rows.Length > 0 ? _rows[0].Length : 0;

        Console.WriteLine(String.Format(
            "CsvReader: Loaded {0} rows from '{1}' ({2} columns)",
            _rows.Length, _filePath, numColumns));
    }

    private void EnsureLoaded()
    {
        if (!_loaded) Load();
    }

    // ── Load-all mode: any input triggers a fresh read, returns all rows ──
    public override IObservable<object[][]> Process<TSource>(IObservable<TSource> source)
    {
        return source.Select(_ =>
        {
            Load();
            return _rows;
        });
    }

    // ── Single-row mode: 1-based row number, lazy-loads on first call ──
    public IObservable<object[]> Process(IObservable<int> source)
    {
        return source.Select(trialNumber =>
        {
            EnsureLoaded();

            int index = trialNumber - 1;
            if (index < 0 || index >= _rows.Length)
            {
                Console.WriteLine(String.Format(
                    "CsvReader: Row {0} out of range (1-{1})",
                    trialNumber, _rows.Length));
                return new object[0];
            }

            return _rows[index];
        });
    }

    // ── Scan Pattern ──

    private static char[] ParseScanPattern(string pattern)
    {
        List<char> types = new List<char>();
        if (pattern != null)
        {
            for (int i = 0; i < pattern.Length - 1; i++)
            {
                if (pattern[i] == '%')
                {
                    types.Add(pattern[i + 1]);
                    i++;
                }
            }
        }
        if (types.Count == 0)
        {
            types.Add('s');
        }
        return types.ToArray();
    }

    private static object ConvertField(string value, char type)
    {
        switch (type)
        {
            case 'f':
                double d;
                if (double.TryParse(value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out d))
                {
                    return d;
                }
                return value;
            case 'd':
                int n;
                if (int.TryParse(value, out n))
                {
                    return n;
                }
                return value;
            default:
                return value;
        }
    }

    // ── CSV Parsing ──

    private static string[] SplitCsvLine(string line, string separator)
    {
        char sep = (separator != null && separator.Length > 0) ? separator[0] : ',';

        List<string> fields = new List<string>();
        bool inQuotes = false;
        int fieldStart = 0;

        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (line[i] == sep && !inQuotes)
            {
                fields.Add(StripQuotes(line.Substring(fieldStart, i - fieldStart).Trim()));
                fieldStart = i + 1;
            }
        }

        fields.Add(StripQuotes(line.Substring(fieldStart).Trim()));
        return fields.ToArray();
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
        {
            return value.Substring(1, value.Length - 2);
        }
        return value;
    }
}
