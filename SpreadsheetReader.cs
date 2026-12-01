using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Kurisu.VoiceOverTools.Core
{
    /// <summary>One row read from a voice-over mapping spreadsheet (.xlsx or .csv).</summary>
    public sealed class SpreadsheetEntry
    {
        public int RowNumber;
        public string RawLocaId;
        public ulong? FragmentId;
        public string LocaIdProperty;
        public string PropertyColumn;
        public string AudioFilename;
        public string SpokenText;
        public string Speaker;

        /// <summary>Property named by LocaId when present, otherwise by the Property column (or null).</summary>
        public string EffectiveProperty => !string.IsNullOrEmpty(LocaIdProperty) ? LocaIdProperty : PropertyColumn;

        /// <summary>True when both LocaId and the Property column name a property and they disagree.</summary>
        public bool HasPropertyConflict =>
            !string.IsNullOrEmpty(LocaIdProperty)
            && !string.IsNullOrEmpty(PropertyColumn)
            && !string.Equals(LocaIdProperty, PropertyColumn, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parsed spreadsheet header metadata and data rows.</summary>
    public sealed class SpreadsheetDocument
    {
        public string SheetName;
        public string DetectedCulture;
        public string FilenameColumn;
        public List<SpreadsheetEntry> Entries = new List<SpreadsheetEntry>();
    }

    /// <summary>
    /// Reads Articy voice-over export spreadsheets (.xlsx and .csv) using only the .NET 8 BCL,
    /// so the plugin needs no third-party Excel libraries. Files are opened with FileShare.ReadWrite
    /// so Preview works even while the spreadsheet is open in Excel.
    /// </summary>
    public static class SpreadsheetReader
    {
        private static readonly XNamespace sMainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace sRelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace sPkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

        private static readonly Regex sCultureInHeader = new Regex(@"\(([A-Za-z]{2,3}(?:-[A-Za-z0-9]+)*)\)\s*$", RegexOptions.Compiled);

        private static readonly string[] sLocaIdHeaders = { "LocaId", "Loca Id", "Articy Id", "ArticyId" };
        private static readonly string[] sFilenameHeaders = { "Audio Filename (New)", "Audio Filename", "Filename", "File Name" };

        /// <summary>Reads an .xlsx or .csv mapping spreadsheet from disk.</summary>
        public static SpreadsheetDocument Read(string aPath)
        {
            if (string.IsNullOrWhiteSpace(aPath) || !File.Exists(aPath))
                throw new FileNotFoundException("The spreadsheet file does not exist.", aPath);

            var ext = Path.GetExtension(aPath);
            if (string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase))
                return ReadXlsx(aPath);
            if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
                return ReadCsv(aPath);

            throw new InvalidOperationException($"Unsupported spreadsheet format '{ext}'. Use .xlsx or .csv.");
        }

        /// <summary>Parses a LocaId such as "0x010000000000040F.Text" or bare "0x010000000000040F".</summary>
        public static (ulong? FragmentId, string Property) ParseLocaId(string aRaw)
        {
            if (string.IsNullOrWhiteSpace(aRaw))
                return (null, null);

            var trimmed = aRaw.Trim();
            string idPart = trimmed;
            string property = null;
            var dot = trimmed.IndexOf('.');
            if (dot >= 0)
            {
                idPart = trimmed.Substring(0, dot).Trim();
                property = trimmed.Substring(dot + 1).Trim();
                if (string.IsNullOrEmpty(property))
                    property = null;
            }

            if (!idPart.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return (null, property);

            var hex = idPart.Substring(2);
            if (string.IsNullOrEmpty(hex) || !ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id))
                return (null, property);

            return (id, property);
        }

        private static SpreadsheetDocument ReadXlsx(string aPath)
        {
            using var stream = new FileStream(aPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            var sharedStrings = ReadSharedStrings(archive);
            var sheets = ReadWorkbookSheets(archive);
            if (sheets.Count == 0)
                throw new InvalidOperationException("The workbook contains no worksheets.");

            // Prefer Articy's default "Voiceover Export" sheet, otherwise pick the first sheet carrying a LocaId column.
            var ordered = sheets
                .OrderByDescending(s => string.Equals(s.Name, "Voiceover Export", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Exception firstError = null;
            foreach (var (name, target) in ordered)
            {
                var rows = ReadWorksheetRows(archive, target, sharedStrings);
                if (rows.Count == 0) continue;
                try
                {
                    return ParseTable(name, rows);
                }
                catch (InvalidOperationException ex)
                {
                    firstError ??= ex;
                }
            }

            throw firstError ?? new InvalidOperationException("No worksheet with a LocaId column and an audio filename column was found.");
        }

        private static SpreadsheetDocument ReadCsv(string aPath)
        {
            string content;
            using (var stream = new FileStream(aPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                content = reader.ReadToEnd();

            var delimiter = DetectCsvDelimiter(content);
            var rows = ParseCsvRows(content, delimiter);
            if (rows.Count == 0)
                throw new InvalidOperationException("The CSV file is empty.");

            return ParseTable(Path.GetFileName(aPath), rows);
        }

        private static SpreadsheetDocument ParseTable(string aSheetName, List<(int RowNumber, List<string> Cells)> aRows)
        {
            var headerRow = aRows[0].Cells;
            int locaCol = FindColumn(headerRow, sLocaIdHeaders);
            if (locaCol < 0)
                throw new InvalidOperationException($"Sheet '{aSheetName}' has no LocaId column.");

            int fileCol = FindColumn(headerRow, sFilenameHeaders);
            if (fileCol < 0)
                throw new InvalidOperationException($"Sheet '{aSheetName}' has no audio filename column (expected 'Audio Filename (New)' or 'Audio Filename').");

            int propCol = FindColumn(headerRow, new[] { "Property" });
            int speakerCol = FindColumn(headerRow, new[] { "Speaker" });
            int textCol = FindSpokenTextColumn(headerRow, out var detectedCulture);

            var doc = new SpreadsheetDocument
            {
                SheetName = aSheetName,
                DetectedCulture = detectedCulture,
                FilenameColumn = NormalizeHeader(headerRow[fileCol]),
            };

            for (int i = 1; i < aRows.Count; i++)
            {
                var (rowNum, cells) = aRows[i];
                if (cells.All(string.IsNullOrWhiteSpace))
                    continue;

                var rawLoca = Cell(cells, locaCol).Trim();
                var rawFile = Cell(cells, fileCol).Trim();
                var propVal = propCol >= 0 ? Cell(cells, propCol).Trim() : null;
                var speaker = speakerCol >= 0 ? Cell(cells, speakerCol).Trim() : null;
                var text = textCol >= 0 ? Cell(cells, textCol) : null;

                var (fragId, locaProp) = ParseLocaId(rawLoca);
                doc.Entries.Add(new SpreadsheetEntry
                {
                    RowNumber = rowNum,
                    RawLocaId = rawLoca,
                    FragmentId = fragId,
                    LocaIdProperty = locaProp,
                    PropertyColumn = string.IsNullOrEmpty(propVal) ? null : propVal,
                    AudioFilename = rawFile,
                    SpokenText = text,
                    Speaker = speaker,
                });
            }

            return doc;
        }

        private static int FindColumn(List<string> aHeader, string[] aCandidates)
        {
            for (int c = 0; c < aCandidates.Length; c++)
            {
                var target = aCandidates[c];
                for (int i = 0; i < aHeader.Count; i++)
                {
                    if (string.Equals(NormalizeHeader(aHeader[i]), target, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
            return -1;
        }

        private static int FindSpokenTextColumn(List<string> aHeader, out string aCulture)
        {
            aCulture = null;
            for (int i = 0; i < aHeader.Count; i++)
            {
                var norm = NormalizeHeader(aHeader[i]);
                if (!norm.StartsWith("Spoken Text", StringComparison.OrdinalIgnoreCase))
                    continue;

                var match = sCultureInHeader.Match(norm);
                if (match.Success)
                    aCulture = match.Groups[1].Value;
                return i;
            }
            return -1;
        }

        private static string NormalizeHeader(string aHeader)
        {
            if (string.IsNullOrEmpty(aHeader)) return "";
            var sb = new StringBuilder(aHeader.Length);
            bool inSpace = false;
            foreach (var ch in aHeader.Trim())
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!inSpace) { sb.Append(' '); inSpace = true; }
                }
                else
                {
                    sb.Append(ch);
                    inSpace = false;
                }
            }
            return sb.ToString();
        }

        private static string Cell(List<string> aCells, int aIndex) =>
            aIndex >= 0 && aIndex < aCells.Count ? (aCells[aIndex] ?? "") : "";

        private static List<string> ReadSharedStrings(ZipArchive aArchive)
        {
            var list = new List<string>();
            var entry = GetZipEntry(aArchive, "xl/sharedStrings.xml");
            if (entry == null) return list;

            using var stream = entry.Open();
            var doc = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
            foreach (var si in doc.Descendants(sMainNs + "si"))
            {
                var sb = new StringBuilder();
                foreach (var t in si.Descendants(sMainNs + "t"))
                    sb.Append(t.Value);
                list.Add(sb.ToString());
            }
            return list;
        }

        private static List<(string Name, string Target)> ReadWorkbookSheets(ZipArchive aArchive)
        {
            var wbEntry = GetZipEntry(aArchive, "xl/workbook.xml")
                ?? throw new InvalidOperationException("Invalid .xlsx file: xl/workbook.xml is missing.");
            var relsEntry = GetZipEntry(aArchive, "xl/_rels/workbook.xml.rels")
                ?? throw new InvalidOperationException("Invalid .xlsx file: xl/_rels/workbook.xml.rels is missing.");

            Dictionary<string, string> relMap;
            using (var rs = relsEntry.Open())
            {
                var relDoc = XDocument.Load(rs);
                relMap = relDoc.Descendants(sPkgRelNs + "Relationship")
                    .Where(r => r.Attribute("Id") != null && r.Attribute("Target") != null)
                    .ToDictionary(r => r.Attribute("Id").Value, r => r.Attribute("Target").Value);
            }

            var result = new List<(string, string)>();
            using (var ws = wbEntry.Open())
            {
                var wbDoc = XDocument.Load(ws);
                foreach (var sh in wbDoc.Descendants(sMainNs + "sheet"))
                {
                    var name = sh.Attribute("name")?.Value;
                    var rid = sh.Attribute(sRelNs + "id")?.Value;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(rid) || !relMap.TryGetValue(rid, out var target))
                        continue;
                    result.Add((name, NormalizeZipTarget(target)));
                }
            }
            return result;
        }

        private static string NormalizeZipTarget(string aTarget)
        {
            var clean = (aTarget ?? "").Replace('\\', '/').TrimStart('/');
            while (clean.StartsWith("../", StringComparison.Ordinal))
                clean = clean.Substring(3);
            if (!clean.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                clean = "xl/" + clean;
            return clean;
        }

        private static ZipArchiveEntry GetZipEntry(ZipArchive aArchive, string aPath)
        {
            return aArchive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/'), aPath, StringComparison.OrdinalIgnoreCase));
        }

        private static List<(int RowNumber, List<string> Cells)> ReadWorksheetRows(
            ZipArchive aArchive, string aTarget, List<string> aSharedStrings)
        {
            var entry = GetZipEntry(aArchive, aTarget);
            if (entry == null) return new List<(int, List<string>)>();

            using var stream = entry.Open();
            var doc = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
            var sheetData = doc.Descendants(sMainNs + "sheetData").FirstOrDefault();
            if (sheetData == null) return new List<(int, List<string>)>();

            var rows = new List<(int, List<string>)>();
            int fallbackRow = 0;

            foreach (var rowEl in sheetData.Elements(sMainNs + "row"))
            {
                fallbackRow++;
                int rowNum = int.TryParse(rowEl.Attribute("r")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRow)
                    ? parsedRow
                    : fallbackRow;

                var map = new Dictionary<int, string>();
                int maxCol = -1;

                foreach (var c in rowEl.Elements(sMainNs + "c"))
                {
                    var cellRef = c.Attribute("r")?.Value;
                    int colIdx = !string.IsNullOrEmpty(cellRef) ? ColumnIndexFromRef(cellRef) : maxCol + 1;
                    if (colIdx > maxCol) maxCol = colIdx;

                    var type = c.Attribute("t")?.Value ?? "";
                    string val = "";
                    if (type == "s")
                    {
                        var v = c.Element(sMainNs + "v")?.Value;
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                            && idx >= 0 && idx < aSharedStrings.Count)
                            val = aSharedStrings[idx];
                    }
                    else if (type == "inlineStr")
                    {
                        var isEl = c.Element(sMainNs + "is");
                        if (isEl != null)
                            val = string.Concat(isEl.Descendants(sMainNs + "t").Select(t => t.Value));
                    }
                    else
                    {
                        val = c.Element(sMainNs + "v")?.Value ?? "";
                    }

                    map[colIdx] = val;
                }

                if (maxCol < 0) continue;
                var cells = new List<string>(maxCol + 1);
                for (int i = 0; i <= maxCol; i++)
                    cells.Add(map.TryGetValue(i, out var cellVal) ? cellVal : "");
                rows.Add((rowNum, cells));
            }

            return rows;
        }

        private static int ColumnIndexFromRef(string aCellRef)
        {
            int idx = 0;
            foreach (var ch in aCellRef)
            {
                if (ch >= 'A' && ch <= 'Z') idx = idx * 26 + (ch - 'A' + 1);
                else if (ch >= 'a' && ch <= 'z') idx = idx * 26 + (ch - 'a' + 1);
                else break;
            }
            return Math.Max(0, idx - 1);
        }

        private static char DetectCsvDelimiter(string aContent)
        {
            int commas = 0, semis = 0;
            bool inQuotes = false;
            foreach (var ch in aContent)
            {
                if (ch == '"') inQuotes = !inQuotes;
                else if (!inQuotes && (ch == '\r' || ch == '\n')) break;
                else if (!inQuotes && ch == ',') commas++;
                else if (!inQuotes && ch == ';') semis++;
            }
            return commas == 0 && semis > 0 ? ';' : ',';
        }

        private static List<(int RowNumber, List<string> Cells)> ParseCsvRows(string aContent, char aDelimiter)
        {
            var rows = new List<(int, List<string>)>();
            var currentRow = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false;
            int rowNumber = 1;

            for (int i = 0; i < aContent.Length; i++)
            {
                var ch = aContent[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < aContent.Length && aContent[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(ch);
                    }
                }
                else
                {
                    if (ch == '"' && field.Length == 0)
                    {
                        inQuotes = true;
                    }
                    else if (ch == aDelimiter)
                    {
                        currentRow.Add(field.ToString());
                        field.Clear();
                    }
                    else if (ch == '\r' || ch == '\n')
                    {
                        if (ch == '\r' && i + 1 < aContent.Length && aContent[i + 1] == '\n')
                            i++;
                        currentRow.Add(field.ToString());
                        field.Clear();
                        rows.Add((rowNumber++, currentRow));
                        currentRow = new List<string>();
                    }
                    else
                    {
                        field.Append(ch);
                    }
                }
            }

            if (field.Length > 0 || currentRow.Count > 0)
            {
                currentRow.Add(field.ToString());
                rows.Add((rowNumber, currentRow));
            }

            return rows;
        }
    }
}
