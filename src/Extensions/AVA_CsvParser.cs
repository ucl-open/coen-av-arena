// Extensions/AVA_CsvParser.cs
using System;
using System.ComponentModel;
using System.Reactive.Linq;
using Bonsai;

public enum AVA_CsvIndexMode
{
    ZeroBased,
    OneBased
}

// ── Shared extraction logic ────────────────────────────────────────
public static class ColumnExtractor
{
    public static string[] ExtractColumns(string[] row, AVA_CsvIndexMode indexMode, int startColumn, int endColumn)
    {
        if (row.Length == 0)
        {
            return new string[0];
        }

        int offset = indexMode == AVA_CsvIndexMode.OneBased ? 1 : 0;
        int start = startColumn - offset;
        int end = endColumn - offset;

        if (end >= row.Length)
        {
            Console.WriteLine("CsvParser: EndColumn {0} exceeds row length {1}, clamping",
                endColumn, row.Length);
            end = row.Length - 1;
        }

        int count = end - start + 1;
        string[] values = new string[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = row[start + i].Trim();
        }

        return values;
    }

    public static string[] ExtractColumns(object[] row, AVA_CsvIndexMode indexMode, int startColumn, int endColumn)
    {
        if (row.Length == 0)
        {
            return new string[0];
        }

        int offset = indexMode == AVA_CsvIndexMode.OneBased ? 1 : 0;
        int start = startColumn - offset;
        int end = endColumn - offset;

        if (end >= row.Length)
        {
            Console.WriteLine("CsvParser: EndColumn {0} exceeds row length {1}, clamping",
                endColumn, row.Length);
            end = row.Length - 1;
        }

        int count = end - start + 1;
        string[] values = new string[count];
        for (int i = 0; i < count; i++)
        {
            object val = row[start + i];
            values[i] = val != null ? val.ToString().Trim() : "";
        }

        return values;
    }
}

// ── String output ──────────────────────────────────────────────────
[Description("Extracts a range of columns from a row and outputs them as a comma-separated string. Accepts string[] or object[] input.")]
public class AVA_Csv2Str : Transform<string[], string>
{
    [Description("Whether StartColumn and EndColumn are 0-based or 1-based.")]
    public AVA_CsvIndexMode IndexMode { get; set; }

    [Description("Index of the first column to include (inclusive).")]
    public int StartColumn { get; set; }

    [Description("Index of the last column to include (inclusive).")]
    public int EndColumn { get; set; }

    public AVA_Csv2Str()
    {
        IndexMode = AVA_CsvIndexMode.ZeroBased;
        StartColumn = 3;
        EndColumn = 18;
    }

    public override IObservable<string> Process(IObservable<string[]> source)
    {
        return source.Select(row =>
        {
            string[] values = ColumnExtractor.ExtractColumns(row, IndexMode, StartColumn, EndColumn);
            return string.Join(",", values);
        });
    }

    public IObservable<string> Process(IObservable<object[]> source)
    {
        return source.Select(row =>
        {
            string[] values = ColumnExtractor.ExtractColumns(row, IndexMode, StartColumn, EndColumn);
            return string.Join(",", values);
        });
    }
}

// ── Byte output ────────────────────────────────────────────────────
[Description("Extracts a range of columns from a row and parses them into a byte[]. Accepts string[] or object[] input. Use with AVA_CsvReader to feed LED patterns into AVA_BitmaskMessage.")]
public class AVA_Csv2Byte : Transform<string[], byte[]>
{
    [Description("Whether StartColumn and EndColumn are 0-based or 1-based.")]
    public AVA_CsvIndexMode IndexMode { get; set; }

    [Description("Index of the first column to include (inclusive).")]
    public int StartColumn { get; set; }

    [Description("Index of the last column to include (inclusive).")]
    public int EndColumn { get; set; }

    public AVA_Csv2Byte()
    {
        IndexMode = AVA_CsvIndexMode.ZeroBased;
        StartColumn = 3;
        EndColumn = 18;
    }

    public override IObservable<byte[]> Process(IObservable<string[]> source)
    {
        return source.Select(row =>
        {
            string[] values = ColumnExtractor.ExtractColumns(row, IndexMode, StartColumn, EndColumn);
            byte[] result = new byte[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                result[i] = byte.Parse(values[i]);
            }
            return result;
        });
    }

    public IObservable<byte[]> Process(IObservable<object[]> source)
    {
        return source.Select(row =>
        {
            string[] values = ColumnExtractor.ExtractColumns(row, IndexMode, StartColumn, EndColumn);
            byte[] result = new byte[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                result[i] = byte.Parse(values[i]);
            }
            return result;
        });
    }
}

// ── Double output ──────────────────────────────────────────────────
[Description("Extracts a range of columns from a row and parses them into a double[]. Accepts string[] or object[] input.")]
public class AVA_Csv2Double : Transform<string[], double[]>
{
    [Description("Whether StartColumn and EndColumn are 0-based or 1-based.")]
    public AVA_CsvIndexMode IndexMode { get; set; }

    [Description("Index of the first column to include (inclusive).")]
    public int StartColumn { get; set; }

    [Description("Index of the last column to include (inclusive).")]
    public int EndColumn { get; set; }

    public AVA_Csv2Double()
    {
        IndexMode = AVA_CsvIndexMode.ZeroBased;
        StartColumn = 3;
        EndColumn = 18;
    }

    public override IObservable<double[]> Process(IObservable<string[]> source)
    {
        return source.Select(row =>
        {
            string[] values = ColumnExtractor.ExtractColumns(row, IndexMode, StartColumn, EndColumn);
            double[] result = new double[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                result[i] = double.Parse(values[i]);
            }
            return result;
        });
    }

    public IObservable<double[]> Process(IObservable<object[]> source)
    {
        return source.Select(row =>
        {
            string[] values = ColumnExtractor.ExtractColumns(row, IndexMode, StartColumn, EndColumn);
            double[] result = new double[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                result[i] = double.Parse(values[i]);
            }
            return result;
        });
    }
}
