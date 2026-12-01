// Extensions/AVA_CsvReader.cs
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reactive.Linq;
using Bonsai;

[Description("Reads a CSV file and returns the column values for a given 1-based row number. Row 1 is the first data row (after the header, if present).")]
public class AVA_CsvReader : Transform<int, string[]>
{
    private string[][] _rows;
    private string[] _headers;
    private bool _loaded;

    [Description("Path to the CSV file.")]
    public string FilePath { get; set; }

    [Description("If true, the first row is treated as a header and skipped when indexing.")]
    public bool HasHeader { get; set; }

    public AVA_CsvReader()
    {
        FilePath = "";
        HasHeader = true;
        _loaded = false;
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;

        if (!File.Exists(FilePath))
        {
            Console.WriteLine("CsvReader: File not found: '{0}'", FilePath);
            _headers = new string[0];
            _rows = new string[0][];
            _loaded = true;
            return;
        }

        string[] lines = File.ReadAllLines(FilePath);
        List<string[]> dataRows = new List<string[]>();
        _headers = new string[0];

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0) continue;

            string[] columns = ParseCsvLine(line);

            if (i == 0 && HasHeader)
            {
                _headers = columns;
                continue;
            }

            dataRows.Add(columns);
        }

        _rows = dataRows.ToArray();
        _loaded = true;
        Console.WriteLine("CsvReader: Loaded {0} rows from '{1}' ({2} columns)",
            _rows.Length, FilePath, _headers.Length > 0 ? _headers.Length : (_rows.Length > 0 ? _rows[0].Length : 0));
    }

    public override IObservable<string[]> Process(IObservable<int> source)
    {
        return source.Select(trialNumber =>
        {
            EnsureLoaded();

            int index = trialNumber - 1;
            if (index < 0 || index >= _rows.Length)
            {
                Console.WriteLine("CsvReader: Row {0} out of range (1-{1})", trialNumber, _rows.Length);
                return new string[0];
            }

            return _rows[index];
        });
    }

    private static string[] ParseCsvLine(string line)
    {
        // Handles quoted fields containing commas
        List<string> fields = new List<string>();
        bool inQuotes = false;
        int fieldStart = 0;

        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (line[i] == ',' && !inQuotes)
            {
                fields.Add(StripQuotes(line.Substring(fieldStart, i - fieldStart).Trim()));
                fieldStart = i + 1;
            }
        }

        // Add the last field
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
