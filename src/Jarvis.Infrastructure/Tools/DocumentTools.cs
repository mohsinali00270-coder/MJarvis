using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using UglyToad.PdfPig;
using W = DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;

namespace Jarvis.Infrastructure.Tools;

public sealed class DocReadTool(WorkspaceGuard guard) : ITool
{
    public string Name => "doc_read";
    public string Description => "Extract text from a PDF (with page markers), DOCX, XLSX (rows as | separated cells), PPTX or any text file.";
    public JsonObject InputSchema => S.Obj(["path"],
        ("path", S.Str("Document to read.")),
        ("maxChars", S.Int("Maximum characters to return (default 30000).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Read document {guard.Display(guard.Resolve(input.Required("path")))}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        if (!File.Exists(path)) throw new ToolException($"File not found: {guard.Display(path)}");
        var max = input.Int("maxChars", 30_000, 500, 500_000);
        var text = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pdf" => ReadPdf(path, max),
            ".docx" => ReadDocx(path),
            ".xlsx" => ReadXlsx(path, max),
            ".pptx" => ReadPptx(path),
            _ when !TextFiles.LooksBinary(path) => await File.ReadAllTextAsync(path, ct),
            var ext => throw new ToolException($"Unsupported document type '{ext}'."),
        };
        return ToolResult.Ok(ToolInput.Truncate(text.Trim(), max), untrusted: true);
    }

    internal static string ReadPdf(string path, int max)
    {
        var sb = new StringBuilder();
        try
        {
            using var pdf = PdfDocument.Open(path);
            foreach (var page in pdf.GetPages())
            {
                sb.Append($"\n--- page {page.Number} ---\n");
                sb.AppendLine(string.Join(" ", page.GetWords().Select(w => w.Text)));
                if (sb.Length > max) break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ToolException($"Could not read the PDF: {ex.Message}");
        }
        var s = sb.ToString();
        return s.Replace("--- page", "").Trim().Length == 0 ? "(No text layer found. Scanned PDFs need OCR, which comes in a later phase.)" : s;
    }

    internal static string ReadDocx(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return "";
        var sb = new StringBuilder();
        foreach (var el in body.Elements())
        {
            switch (el)
            {
                case W.Paragraph p:
                    var style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
                    var prefix = style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && int.TryParse(style[7..], out var lvl) ? new string('#', Math.Clamp(lvl, 1, 6)) + " " : "";
                    sb.AppendLine(prefix + p.InnerText);
                    break;
                case W.Table t:
                    foreach (var row in t.Elements<W.TableRow>())
                        sb.AppendLine("| " + string.Join(" | ", row.Elements<W.TableCell>().Select(c => c.InnerText.Trim())) + " |");
                    sb.AppendLine();
                    break;
            }
        }
        return sb.ToString();
    }

    internal static string ReadXlsx(string path, int max)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        var wb = doc.WorkbookPart ?? throw new ToolException("Workbook has no content.");
        var shared = wb.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(i => i.InnerText).ToArray() ?? [];
        var sb = new StringBuilder();
        foreach (var sheet in wb.Workbook?.Sheets?.Elements<Sheet>() ?? [])
        {
            if (sheet.Id?.Value is not { } id || wb.GetPartById(id) is not WorksheetPart part) continue;
            sb.AppendLine($"## Sheet: {sheet.Name}");
            int rows = 0;
            foreach (var row in part.Worksheet?.Descendants<Row>() ?? [])
            {
                sb.AppendLine("| " + string.Join(" | ", row.Elements<Cell>().Select(c => CellText(c, shared))) + " |");
                if (++rows >= 5000 || sb.Length > max) { sb.AppendLine("… (more rows)"); break; }
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string CellText(Cell c, string[] shared)
    {
        var v = c.CellValue?.Text ?? c.InlineString?.InnerText ?? "";
        if (c.DataType?.Value == CellValues.SharedString && int.TryParse(v, out var i) && i >= 0 && i < shared.Length) return shared[i];
        if (c.DataType?.Value == CellValues.Boolean) return v == "1" ? "TRUE" : "FALSE";
        return v;
    }

    internal static string ReadPptx(string path)
    {
        using var doc = PresentationDocument.Open(path, false);
        var pres = doc.PresentationPart ?? throw new ToolException("Presentation has no content.");
        var sb = new StringBuilder();
        var n = 0;
        foreach (var slideId in pres.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>() ?? [])
        {
            if (slideId.RelationshipId?.Value is not { } rid || pres.GetPartById(rid) is not SlidePart slide) continue;
            sb.AppendLine($"## Slide {++n}");
            foreach (var para in slide.Slide?.Descendants<A.Paragraph>() ?? [])
            {
                var t = string.Concat(para.Descendants<A.Text>().Select(x => x.Text));
                if (t.Trim().Length > 0) sb.AppendLine(t);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

public sealed class DocCreateTool(WorkspaceGuard guard) : ITool
{
    public string Name => "doc_create";
    public string Description =>
        "Create a document. DOCX from Markdown content (headings, lists, tables, code, **bold**, *italic*); " +
        "XLSX or CSV from rows (first row = header); MD or TXT from content. Format comes from the file extension.";
    public JsonObject InputSchema => S.Obj(["path"],
        ("path", S.Str("Output file, e.g. reports/summary.docx (.docx, .xlsx, .csv, .md, .txt).")),
        ("content", S.Str("Markdown or text content (for .docx, .md, .txt).")),
        ("rows", S.Array("Table rows for .xlsx/.csv: an array of arrays of cell values.", new JsonObject { ["type"] = "array" })),
        ("sheetName", S.Str("Worksheet name for .xlsx.")),
        ("overwrite", S.Bool("Replace the file if it already exists.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public RiskLevel AssessRisk(JsonObject input)
    {
        try { return File.Exists(guard.Resolve(input.Str("path"))) ? RiskLevel.High : RiskLevel.Low; }
        catch (ToolException) { return RiskLevel.Medium; }
    }

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        var head = File.Exists(path) ? "REPLACE existing document" : "Create document";
        var body = input["rows"] is JsonArray rows ? $"{rows.Count} rows" : ToolInput.Truncate(input.Str("content") ?? "", 1200);
        return Task.FromResult($"{head}: {guard.Display(path)}\n\n{body}");
    }

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        if (File.Exists(path) && !input.Bool("overwrite"))
            throw new ToolException($"{guard.Display(path)} already exists. Set overwrite=true to replace it.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var content = input.Str("content") ?? "";
        var rows = ParseRows(input["rows"]);

        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".docx":
                WriteDocx(path, content);
                break;
            case ".xlsx":
                WriteXlsx(path, rows.Count > 0 ? rows : MarkdownTableRows(content), input.Str("sheetName") ?? "Sheet1");
                break;
            case ".csv":
                File.WriteAllText(path, ToCsv(rows.Count > 0 ? rows : MarkdownTableRows(content)), new UTF8Encoding(true));
                break;
            case ".md" or ".txt" or ".markdown":
                File.WriteAllText(path, content);
                break;
            case var ext:
                throw new ToolException($"doc_create cannot write '{ext}' files. Supported: .docx .xlsx .csv .md .txt. PDF and PPTX output come in a later phase.");
        }
        return Task.FromResult(ToolResult.Ok($"Created {guard.Display(path)} ({TextFiles.Size(new FileInfo(path).Length)})."));
    }

    private static List<List<string>> ParseRows(JsonNode? node) =>
        node is JsonArray arr
            ? arr.Select(r => r is JsonArray cells ? cells.Select(c => c?.ToString() ?? "").ToList() : [r?.ToString() ?? ""]).ToList()
            : [];

    internal static List<List<string>> MarkdownTableRows(string md) =>
        md.Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith('|') && !Regex.IsMatch(l, @"^\|[\s:\-|]+\|?$"))
            .Select(l => l.Trim('|').Split('|').Select(c => c.Trim()).ToList())
            .ToList();

    internal static string ToCsv(List<List<string>> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
            sb.AppendLine(string.Join(",", r.Select(c => c.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{c.Replace("\"", "\"\"")}\"" : c)));
        return sb.ToString();
    }

    internal static void WriteXlsx(string path, List<List<string>> rows, string sheetName)
    {
        using var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wb = doc.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var styles = wb.AddNewPart<WorkbookStylesPart>();
        styles.Stylesheet = new Stylesheet(
            new Fonts(new Font(), new Font(new Bold())) { Count = 2 },
            new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })) { Count = 2 },
            new Borders(new Border()) { Count = 1 },
            new CellFormats(new CellFormat(), new CellFormat { FontId = 1, ApplyFont = true }) { Count = 2 });

        var ws = wb.AddNewPart<WorksheetPart>();
        var data = new SheetData();
        for (var r = 0; r < rows.Count; r++)
        {
            var row = new Row { RowIndex = (uint)(r + 1) };
            foreach (var value in rows[r])
            {
                // Keep codes with leading zeros (007, 0300-123) as text; 0 and 0.5 are numbers.
                var isNumber = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                               && !(value.Length > 1 && value[0] == '0' && value[1] != '.');
                var cell = isNumber
                    ? new Cell { CellValue = new CellValue(value), DataType = CellValues.Number }
                    : new Cell { InlineString = new InlineString(new Text(value)), DataType = CellValues.InlineString };
                if (r == 0) cell.StyleIndex = 1; // bold header
                row.Append(cell);
            }
            data.Append(row);
        }
        ws.Worksheet = new Worksheet(data);
        var name = Regex.Replace(sheetName, @"[\[\]\*\?/\\:]", "").Trim();
        wb.Workbook.AppendChild(new Sheets(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = name.Length == 0 ? "Sheet1" : name[..Math.Min(31, name.Length)] }));
        wb.Workbook.Save();
    }

    /// <summary>A small Markdown → DOCX converter: headings, paragraphs, bullets, numbered items, tables, code blocks, bold, italic, inline code.</summary>
    internal static void WriteDocx(string path, string markdown)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new W.Document(new W.Body());
        AddStyles(main);
        var body = main.Document.Body!;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```"))
            {
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith("```"); i++) code.Add(lines[i]);
                foreach (var c in code.DefaultIfEmpty(""))
                    body.Append(new W.Paragraph(new W.ParagraphProperties(new W.ParagraphStyleId { Val = "Code" }), Run(c, mono: true)));
                continue;
            }
            if (line.TrimStart().StartsWith('|'))
            {
                var block = new List<string>();
                for (; i < lines.Length && lines[i].TrimStart().StartsWith('|'); i++) block.Add(lines[i]);
                i--;
                body.Append(Table(MarkdownTableRows(string.Join('\n', block))));
                continue;
            }
            var h = Regex.Match(line, @"^(#{1,6})\s+(.*)$");
            if (h.Success)
            {
                body.Append(Para(h.Groups[2].Value, $"Heading{Math.Min(h.Groups[1].Length, 3)}"));
                continue;
            }
            var bullet = Regex.Match(line, @"^(\s*)[-*+]\s+(.*)$");
            if (bullet.Success)
            {
                body.Append(Para("• " + bullet.Groups[2].Value, "ListParagraph", indent: 360 + bullet.Groups[1].Length * 180));
                continue;
            }
            var numbered = Regex.Match(line, @"^(\s*)(\d+)[.)]\s+(.*)$");
            if (numbered.Success)
            {
                body.Append(Para($"{numbered.Groups[2].Value}. {numbered.Groups[3].Value}", "ListParagraph", indent: 360 + numbered.Groups[1].Length * 180));
                continue;
            }
            if (line.Trim().Length == 0) continue;
            body.Append(Para(line, null));
        }
        main.Document.Save();
    }

    private static W.Paragraph Para(string text, string? style, int indent = 0)
    {
        var p = new W.Paragraph();
        var props = new W.ParagraphProperties();
        if (style is not null) props.Append(new W.ParagraphStyleId { Val = style });
        if (indent > 0) props.Append(new W.Indentation { Left = indent.ToString() });
        p.Append(props);
        foreach (var run in InlineRuns(text)) p.Append(run);
        return p;
    }

    /// <summary>Splits **bold**, *italic* and `code` spans into runs.</summary>
    private static IEnumerable<W.Run> InlineRuns(string text)
    {
        var pos = 0;
        foreach (Match m in Regex.Matches(text, @"\*\*(.+?)\*\*|(?<![*\w])\*(?!\s)(.+?)(?<!\s)\*(?!\*)|`([^`]+)`"))
        {
            if (m.Index > pos) yield return Run(text[pos..m.Index]);
            if (m.Groups[1].Success) yield return Run(m.Groups[1].Value, bold: true);
            else if (m.Groups[2].Success) yield return Run(m.Groups[2].Value, italic: true);
            else yield return Run(m.Groups[3].Value, mono: true);
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) yield return Run(text[pos..]);
    }

    private static W.Run Run(string text, bool bold = false, bool italic = false, bool mono = false)
    {
        var run = new W.Run();
        var rp = new W.RunProperties();
        if (bold) rp.Append(new W.Bold());
        if (italic) rp.Append(new W.Italic());
        if (mono) rp.Append(new W.RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" });
        if (rp.HasChildren) run.Append(rp);
        run.Append(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    private static W.Table Table(List<List<string>> rows)
    {
        var border = new W.TableBorders(
            new W.TopBorder { Val = W.BorderValues.Single, Size = 4 }, new W.BottomBorder { Val = W.BorderValues.Single, Size = 4 },
            new W.LeftBorder { Val = W.BorderValues.Single, Size = 4 }, new W.RightBorder { Val = W.BorderValues.Single, Size = 4 },
            new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4 }, new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4 });
        var table = new W.Table(new W.TableProperties(border, new W.TableWidth { Type = W.TableWidthUnitValues.Pct, Width = "5000" }));
        for (var r = 0; r < rows.Count; r++)
        {
            var tr = new W.TableRow();
            foreach (var cell in rows[r])
                tr.Append(new W.TableCell(new W.Paragraph(Run(cell, bold: r == 0))));
            table.Append(tr);
        }
        return table;
    }

    private static void AddStyles(MainDocumentPart main)
    {
        var part = main.AddNewPart<StyleDefinitionsPart>();
        W.Style Heading(int level, int size) => new(
            new W.StyleName { Val = $"heading {level}" }, new W.BasedOn { Val = "Normal" }, new W.NextParagraphStyle { Val = "Normal" },
            new W.StyleParagraphProperties(new W.KeepNext(), new W.SpacingBetweenLines { Before = "240", After = "120" }, new W.OutlineLevel { Val = level - 1 }),
            new W.StyleRunProperties(new W.Bold(), new W.FontSize { Val = size.ToString() }))
        { Type = W.StyleValues.Paragraph, StyleId = $"Heading{level}" };

        part.Styles = new W.Styles(
            new W.Style(new W.StyleName { Val = "Normal" },
                new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "120" }),
                new W.StyleRunProperties(new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" }, new W.FontSize { Val = "22" }))
            { Type = W.StyleValues.Paragraph, StyleId = "Normal", Default = true },
            Heading(1, 32), Heading(2, 28), Heading(3, 24),
            new W.Style(new W.StyleName { Val = "List Paragraph" }, new W.BasedOn { Val = "Normal" },
                new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "60" }))
            { Type = W.StyleValues.Paragraph, StyleId = "ListParagraph" },
            new W.Style(new W.StyleName { Val = "Code" }, new W.BasedOn { Val = "Normal" },
                new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "0" }),
                new W.StyleRunProperties(new W.RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" }, new W.FontSize { Val = "20" }))
            { Type = W.StyleValues.Paragraph, StyleId = "Code" });
        part.Styles.Save();
    }
}
