using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Dependency-free tabular IO for import/export: CSV (comma or semicolon,
/// quoted fields, BOM) and XLSX (Office Open XML is a zip of XML parts, so
/// System.IO.Compression + LINQ-to-XML cover read/write without adding a
/// spreadsheet package). Rows are returned as raw strings; typing/validation
/// lives in DataExchangeService so error messages stay in Vietnamese.
/// </summary>
public static class TabularData
{
    public sealed record Table(IReadOnlyList<string> Headers, IReadOnlyList<string[]> Rows);

    public static bool IsXlsx(string fileName, string? contentType) =>
        fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
        (contentType?.Contains("spreadsheetml", StringComparison.OrdinalIgnoreCase) ?? false);

    public static Table Parse(byte[] bytes, string fileName, string? contentType) =>
        IsXlsx(fileName, contentType) ? ParseXlsx(bytes) : ParseCsv(bytes);

    // ── CSV ──────────────────────────────────────────────────────────────────

    public static Table ParseCsv(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("File trống — hãy tải file mẫu, điền dữ liệu rồi nhập lại.");
        // Vietnamese Excel exports semicolon-delimited CSV; sniff the header line.
        string firstLine = text.Split('\n', 2)[0];
        char delimiter = firstLine.Count(c => c == ';') > firstLine.Count(c => c == ',') ? ';' : ',';
        List<string[]> rows = SplitCsv(text, delimiter)
            .Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c))).ToList();
        if (rows.Count == 0)
            throw new FormatException("File không có dòng dữ liệu nào.");
        return new Table(rows[0].Select(h => h.Trim()).ToList(), rows.Skip(1).ToList());
    }

    private static List<string[]> SplitCsv(string text, char delimiter)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == delimiter) { row.Add(cell.ToString()); cell.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString()); cell.Clear();
                rows.Add(row.ToArray()); row = [];
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }

    /// <summary>CSV with UTF-8 BOM so Excel shows Vietnamese correctly.
    /// Cells starting with = + - @ are prefixed with ' (formula injection).</summary>
    public static byte[] WriteCsv(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(EscapeCsv)));
        foreach (IReadOnlyList<string> row in rows)
            sb.AppendLine(string.Join(",", row.Select(EscapeCsv)));
        return [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static string EscapeCsv(string? value)
    {
        string v = value ?? "";
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return v.Contains('"') || v.Contains(',') || v.Contains('\n') || v.Contains(';')
            ? "\"" + v.Replace("\"", "\"\"") + "\""
            : v;
    }

    // ── XLSX read ────────────────────────────────────────────────────────────

    public static Table ParseXlsx(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var shared = new List<string>();
        ZipArchiveEntry? sharedEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
        {
            XDocument doc = LoadXml(sharedEntry);
            shared = doc.Root!.Elements().Select(si =>
                string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value))).ToList();
        }
        ZipArchiveEntry sheetEntry = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? throw new FormatException("File Excel không có sheet dữ liệu nào. Hãy dùng file .xlsx tải từ Excel/Google Sheets.");
        XDocument sheet = LoadXml(sheetEntry);
        var rows = new List<string[]>();
        foreach (XElement rowEl in sheet.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new Dictionary<int, string>();
            int next = 0;
            foreach (XElement c in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
            {
                int col = ColumnIndex((string?)c.Attribute("r")) ?? next;
                next = col + 1;
                string type = (string?)c.Attribute("t") ?? "";
                string raw = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                cells[col] = type switch
                {
                    "s" => int.TryParse(raw, out int idx) && idx >= 0 && idx < shared.Count ? shared[idx] : "",
                    "inlineStr" => string.Concat(c.Descendants()
                        .Where(e => e.Name.LocalName == "t").Select(e => e.Value)),
                    "b" => raw == "1" ? "true" : "false",
                    _ => raw
                };
            }
            if (cells.Count == 0) continue;
            int width = cells.Keys.Max() + 1;
            rows.Add(Enumerable.Range(0, width)
                .Select(i => cells.TryGetValue(i, out string? v) ? v.Trim() : "").ToArray());
        }
        rows = rows.Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c))).ToList();
        if (rows.Count == 0)
            throw new FormatException("Sheet Excel trống — hãy tải file mẫu, điền dữ liệu rồi nhập lại.");
        return new Table(rows[0].Select(h => h.Trim()).ToList(), rows.Skip(1).ToList());
    }

    private static XDocument LoadXml(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        // DTDs are never legitimate in xlsx parts; prohibit to avoid XXE/billion-laughs.
        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit };
        using var reader = System.Xml.XmlReader.Create(stream, settings);
        return XDocument.Load(reader);
    }

    private static int? ColumnIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return null;
        int col = 0;
        foreach (char ch in cellRef)
        {
            if (!char.IsLetter(ch)) break;
            col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return col == 0 ? null : col - 1;
    }

    // ── XLSX write (minimal valid workbook, inline strings) ─────────────────

    public static byte[] WriteXlsx(string sheetName, IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<string>> rows)
    {
        var allRows = new List<IReadOnlyList<string>> { headers };
        allRows.AddRange(rows);
        var sheet = new StringBuilder();
        sheet.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sheet.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (int r = 0; r < allRows.Count; r++)
        {
            sheet.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < allRows[r].Count; c++)
            {
                string value = allRows[r][c] ?? "";
                string cellRef = $"{ColumnName(c)}{r + 1}";
                if (r > 0 && decimal.TryParse(value, NumberStyles.Any,
                        CultureInfo.InvariantCulture, out decimal number))
                    sheet.Append($"<c r=\"{cellRef}\"><v>{number.ToString(CultureInfo.InvariantCulture)}</v></c>");
                else
                    sheet.Append($"<c r=\"{cellRef}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{EscapeXml(value)}</t></is></c>");
            }
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddPart(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            AddPart(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            AddPart(zip, "xl/workbook.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                $"<sheets><sheet name=\"{EscapeXml(sheetName)}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            AddPart(zip, "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            AddPart(zip, "xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return ms.ToArray();
    }

    private static void AddPart(ZipArchive zip, string name, string content)
    {
        using Stream stream = zip.CreateEntry(name).Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string ColumnName(int index)
    {
        string name = "";
        for (int n = index + 1; n > 0; n = (n - 1) / 26)
            name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    private static string EscapeXml(string value) => value
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;");

    /// <summary>Parse a number the way Vietnamese users type it: "1.500.000",
    /// "1.500.000,50", "1500000", "99.5" (Excel raw) all work.</summary>
    public static bool TryParseNumber(string raw, out decimal value)
    {
        value = 0;
        string s = raw.Trim().Replace(" ", "").Replace("₫", "").Replace("đ", "");
        if (s.Length == 0) return false;
        bool hasDot = s.Contains('.'), hasComma = s.Contains(',');
        if (hasDot && hasComma) s = s.Replace(".", "").Replace(',', '.');
        else if (hasComma) s = s.Replace(',', '.');
        else if (hasDot)
        {
            string[] parts = s.Split('.');
            // 1.500 / 1.500.000 = thousand groups; 99.5 = decimal point.
            if (parts.Length > 1 && parts.Skip(1).All(p => p.Length == 3))
                s = string.Concat(parts);
        }
        return decimal.TryParse(s, NumberStyles.Number | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out value);
    }
}
