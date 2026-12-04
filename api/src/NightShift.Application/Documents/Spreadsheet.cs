using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NightShift.Application.Documents;

public sealed record Sheet(string Name, IReadOnlyList<IReadOnlyList<string>> Rows, bool Cut);

/// <summary>
/// Reads Excel (.xlsx) and CSV files into plain tables of text. Only stored values are read: formulas and
/// macros are never run, and a workbook that carries macros is refused. Everything is bounded, because the
/// file is from a stranger.
/// </summary>
public static class Spreadsheet
{
    public const int MostSheets = 10, MostRows = 2000, MostColumns = 50, MostCell = 500;
    private const long MostUnpacked = 20 * 1024 * 1024;

    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>The sheets of an Excel workbook, or null when these bytes are not one we read.</summary>
    public static IReadOnlyList<Sheet>? ReadXlsx(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes.ToArray(), writable: false), ZipArchiveMode.Read);
            if (zip.GetEntry("xl/workbook.xml") is null || zip.GetEntry("xl/vbaProject.bin") is not null) return null;
            long budget = MostUnpacked;
            XDocument? Part(string path)
            {
                if (zip.GetEntry(path) is not { } entry) return null;
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                var chunk = new byte[64 * 1024];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    // Counted as it unpacks: the size a zip claims is not to be believed.
                    if ((budget -= read) < 0) throw new InvalidDataException("Too large.");
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
                using var reader = XmlReader.Create(buffer, settings);
                return XDocument.Load(reader);
            }

            var workbook = Part("xl/workbook.xml")!;
            var targets = Part("xl/_rels/workbook.xml.rels")?.Root?.Elements(PackageRel + "Relationship")
                .ToDictionary(r => (string)r.Attribute("Id")!, r => (string)r.Attribute("Target")!) ?? [];
            var shared = Part("xl/sharedStrings.xml")?.Root?.Elements(Main + "si")
                .Select(si => string.Concat(si.Descendants(Main + "t").Select(t => t.Value))).ToList() ?? [];
            var dates = DateStyles(Part("xl/styles.xml"));

            var sheets = new List<Sheet>();
            foreach (var sheet in workbook.Root!.Element(Main + "sheets")?.Elements(Main + "sheet").Take(MostSheets) ?? [])
            {
                if (!targets.TryGetValue((string?)sheet.Attribute(Rel + "id") ?? "", out var target)) continue;
                var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
                if (Part(path) is { } content)
                    sheets.Add(ReadSheet((string?)sheet.Attribute("name") ?? "", content, shared, dates));
            }
            return sheets.Count == 0 ? null : sheets;
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or InvalidOperationException
                                       or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>A text table, or null when the bytes are not text.</summary>
    public static IReadOnlyList<Sheet>? ReadCsv(ReadOnlyMemory<byte> bytes)
    {
        var span = bytes.Span;
        if (span.IsEmpty || span.Contains((byte)0)) return null;
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(span);
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.Latin1.GetString(span); // what German Excel writes by default is close to this
        }
        text = text.TrimStart('﻿');
        var firstLine = text.AsSpan(0, text.IndexOf('\n') is var end and >= 0 ? end : text.Length).ToString();
        var delimiter = new[] { ';', '\t', ',' }.OrderByDescending(d => firstLine.Count(c => c == d)).First();

        var rows = new List<IReadOnlyList<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var cut = false;
        void EndCell()
        {
            if (row.Count < MostColumns) row.Add(Short(cell.ToString()));
            else cut = true;
            cell.Clear();
        }
        void EndRow()
        {
            EndCell();
            if (row.Any(c => c.Length > 0)) rows.Add(row);
            row = [];
        }
        for (var i = 0; i < text.Length; i++)
        {
            if (rows.Count >= MostRows) { cut = true; break; }
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == delimiter) EndCell();
            else if (c == '\n') EndRow();
            else if (c != '\r') cell.Append(c);
        }
        if (!cut && (cell.Length > 0 || row.Count > 0)) EndRow();
        return rows.Count == 0 ? null : [new Sheet("", rows, cut)];
    }

    /// <summary>The tables of a stored spreadsheet, or null for any other kind of document.</summary>
    public static IReadOnlyList<Sheet>? Read(string contentType, ReadOnlyMemory<byte> bytes) =>
        contentType == Domain.Documents.FileType.Xlsx.ContentType ? ReadXlsx(bytes)
        : contentType == Domain.Documents.FileType.Csv.ContentType ? ReadCsv(bytes)
        : null;

    /// <summary>The tables as text, for a reader that takes only text. Cells are separated by tabs.</summary>
    public static string AsText(IReadOnlyList<Sheet> sheets, int most = 200_000)
    {
        var text = new StringBuilder();
        foreach (var sheet in sheets)
        {
            if (sheet.Name.Length > 0) text.Append("Sheet: ").Append(sheet.Name).Append('\n');
            foreach (var row in sheet.Rows)
            {
                text.AppendJoin('\t', row.Select(c => c.Replace('\t', ' ').Replace('\n', ' '))).Append('\n');
                if (text.Length >= most) return text.ToString(0, most);
            }
        }
        return text.ToString();
    }

    private static Sheet ReadSheet(string name, XDocument content, List<string> shared, HashSet<int> dates)
    {
        var rows = new List<IReadOnlyList<string>>();
        var cut = false;
        foreach (var row in content.Root!.Element(Main + "sheetData")?.Elements(Main + "row") ?? [])
        {
            if (rows.Count >= MostRows) { cut = true; break; }
            var cells = new List<string>();
            foreach (var c in row.Elements(Main + "c"))
            {
                // "C7": empty cells are left out of the file, so the column comes from the reference.
                var column = Column((string?)c.Attribute("r")) ?? cells.Count;
                if (column >= MostColumns) { cut = true; continue; }
                while (cells.Count < column) cells.Add("");
                var value = c.Element(Main + "v")?.Value ?? "";
                var text = (string?)c.Attribute("t") switch
                {
                    "s" => int.TryParse(value, out var i) && i >= 0 && i < shared.Count ? shared[i] : "",
                    "inlineStr" => string.Concat(c.Descendants(Main + "t").Select(t => t.Value)),
                    "b" => value == "1" ? "TRUE" : "FALSE",
                    "str" or "e" => value,
                    _ => Number(value, int.TryParse((string?)c.Attribute("s"), out var style) && dates.Contains(style)),
                };
                if (column < cells.Count) cells[column] = Short(text);
                else cells.Add(Short(text));
            }
            if (cells.Any(c => c.Length > 0)) rows.Add(cells);
        }
        return new Sheet(name.Length <= 100 ? name : name[..100], rows, cut);
    }

    /// <summary>Which cell styles show a number as a date.</summary>
    private static HashSet<int> DateStyles(XDocument? styles)
    {
        var found = new HashSet<int>();
        if (styles?.Root is not { } root) return found;
        var custom = root.Element(Main + "numFmts")?.Elements(Main + "numFmt")
            .Where(f => IsDateFormat((string?)f.Attribute("formatCode") ?? ""))
            .Select(f => (int?)f.Attribute("numFmtId") ?? -1).ToHashSet() ?? [];
        var index = 0;
        foreach (var xf in root.Element(Main + "cellXfs")?.Elements(Main + "xf") ?? [])
        {
            var format = (int?)xf.Attribute("numFmtId") ?? 0;
            if (format is >= 14 and <= 17 or 22 || custom.Contains(format)) found.Add(index);
            index++;
        }
        return found;
    }

    private static bool IsDateFormat(string code)
    {
        // Text in quotes and in brackets is not part of the date pattern.
        var bare = System.Text.RegularExpressions.Regex.Replace(code, "\"[^\"]*\"|\\[[^\\]]*\\]", "");
        return bare.Contains('y', StringComparison.OrdinalIgnoreCase) || bare.Contains('d', StringComparison.OrdinalIgnoreCase);
    }

    private static string Number(string value, bool isDate)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return value;
        if (isDate && number is > 0 and < 100_000)
            return DateTime.FromOADate(number).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Stored numbers carry binary noise such as 19.000000000000004.
        return Math.Abs(number) < 1e15 ? ((decimal)Math.Round(number, 6)).ToString("0.######", CultureInfo.InvariantCulture) : value;
    }

    private static int? Column(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var column = 0;
        foreach (var c in reference)
        {
            if (c is < 'A' or > 'Z') break;
            column = column * 26 + (c - 'A' + 1);
            if (column > 20_000) break;
        }
        return column == 0 ? null : column - 1;
    }

    private static string Short(string text)
    {
        var clean = text.Trim();
        return clean.Length <= MostCell ? clean : clean[..MostCell];
    }
}
