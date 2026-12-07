using System.Globalization;
using System.Text;
using LegoList.Blazor.Services;

namespace LegoList.Services;

public record ExportSet(string SetNumber, string Name, string Theme, int Quantity, int? PieceCount)
{
    public long TotalPieces => (PieceCount ?? 0) * (long)Quantity;
}

public record ExportList(string Name, IReadOnlyList<ExportSet> Sets)
{
    public int SetCount => Sets.Sum(s => s.Quantity);
    public long PieceCount => Sets.Sum(s => s.TotalPieces);
}

/// <summary>Turns lists into a CSV or PDF file.</summary>
public static class ListExportService
{
    /// <summary>Orders sets by theme (A–Z, no theme last), then by set number within each theme.</summary>
    public static IReadOnlyList<ExportSet> InExportOrder(IEnumerable<ExportSet> sets) =>
        SetGrouping.Group(sets, s => s.Theme, s => s.SetNumber).SelectMany(g => g.Sets).ToList();

    // ── CSV ──────────────────────────────────────────────────────────────────

    public static byte[] ToCsv(IReadOnlyList<ExportList> lists)
    {
        var sb = new StringBuilder();
        sb.Append("List,Set number,Name,Theme,Quantity,Pieces per set,Total pieces\r\n");
        foreach (var list in lists)
        {
            foreach (var set in list.Sets)
            {
                sb.Append(string.Join(',',
                    CsvText(list.Name),
                    CsvText(set.SetNumber),
                    CsvText(set.Name),
                    CsvText(set.Theme),
                    set.Quantity.ToString(CultureInfo.InvariantCulture),
                    set.PieceCount?.ToString(CultureInfo.InvariantCulture) ?? "",
                    set.PieceCount is null ? "" : set.TotalPieces.ToString(CultureInfo.InvariantCulture)));
                sb.Append("\r\n");
            }
        }

        // A byte-order mark makes Excel read the file as UTF-8.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        return [.. utf8.GetPreamble(), .. utf8.GetBytes(sb.ToString())];
    }

    private static string CsvText(string value)
    {
        // A cell starting with = + - @ can run as a formula when opened in a spreadsheet.
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    // ── PDF ──────────────────────────────────────────────────────────────────

    // Built for printing and for people who don't know LEGO: big black type, sets grouped under a
    // shaded theme heading, names that wrap instead of being cut off, and a rule under every row.
    private const double Margin = 40;
    private const double BodySize = 12;
    private const double BodyLeading = 14;
    private const double RowPadding = 5;
    private const int MaxNameLines = 2;

    private const double NumberX = Margin;
    private const double NameX = 115;
    private const double QtyRight = 505;
    private const double PiecesRight = SimplePdfWriter.PageWidth - Margin;
    private const double NameWidth = QtyRight - 30 - NameX; // room for a two-digit quantity, plus a gutter

    private const SimplePdfWriter.Font Regular = SimplePdfWriter.Font.Helvetica;
    private const SimplePdfWriter.Font Bold = SimplePdfWriter.Font.HelveticaBold;

    public static byte[] ToPdf(IReadOnlyList<ExportList> lists, DateTime generatedAtUtc)
    {
        var pdf = new SimplePdfWriter();
        var y = 0.0;
        var pageNumber = 0;

        void NewPage()
        {
            pdf.AddPage();
            pageNumber++;
            y = SimplePdfWriter.PageHeight - Margin;
            pdf.Text(Regular, 9, Margin, 20, $"LegoList export, {generatedAtUtc:yyyy-MM-dd}");
            var page = $"Page {pageNumber}";
            pdf.Text(Regular, 9, SimplePdfWriter.PageWidth - Margin - SimplePdfWriter.TextWidth(Regular, 9, page), 20, page);
        }

        void RightAligned(SimplePdfWriter.Font font, double size, double right, double baseline, string text) =>
            pdf.Text(font, size, right - SimplePdfWriter.TextWidth(font, size, text), baseline, text);

        void TableHeader()
        {
            pdf.Text(Bold, 10, NumberX, y - 10, "SET #");
            pdf.Text(Bold, 10, NameX, y - 10, "NAME");
            RightAligned(Bold, 10, QtyRight, y - 10, "QTY");
            RightAligned(Bold, 10, PiecesRight, y - 10, "PIECES");
            y -= 16;
            pdf.HLine(Margin, PiecesRight, y, 1.5, 0);
            y -= 2;
        }

        void ThemeBand(string theme)
        {
            const double height = 22;
            pdf.FillRect(Margin, y - height, PiecesRight - Margin, height, 0.85);
            pdf.Text(Bold, 13, NumberX + 6, y - 16, theme);
            y -= height;
        }

        NewPage();
        if (lists.Count == 0)
            pdf.Text(Regular, 14, Margin, y - 14, "No lists to export.");

        for (var i = 0; i < lists.Count; i++)
        {
            var list = lists[i];

            // Start each list with room for its title, header, a theme band and a couple of rows; otherwise on a fresh page.
            if (i > 0 && y < Margin + 150) NewPage();
            else if (i > 0) y -= 24;

            pdf.Text(Bold, 22, Margin, y - 20, ShortenToWidth(Bold, 22, list.Name, PiecesRight - Margin));
            y -= 28;
            pdf.Text(Regular, 12, Margin, y - 12,
                string.Create(CultureInfo.InvariantCulture,
                    $"{list.SetCount:N0} {(list.SetCount == 1 ? "set" : "sets")}, {list.PieceCount:N0} pieces"));
            y -= 24;
            TableHeader();

            if (list.Sets.Count == 0)
                pdf.Text(Regular, BodySize, Margin, y - 16, "(no sets)");

            string? currentTheme = null;
            foreach (var set in list.Sets)
            {
                var theme = string.IsNullOrWhiteSpace(set.Theme) ? "Other" : set.Theme.Trim();
                var nameLines = WrapName(set.Name);
                var rowHeight = nameLines.Count * BodyLeading + RowPadding * 2;
                var needsBand = theme != currentTheme;

                // Keep a theme heading together with the first row under it.
                var needed = rowHeight + (needsBand ? 22 : 0);
                if (y - needed < Margin + 16)
                {
                    NewPage();
                    pdf.Text(Bold, 14, Margin, y - 14, ShortenToWidth(Bold, 14, list.Name + " (continued)", PiecesRight - Margin));
                    y -= 26;
                    TableHeader();
                    needsBand = true;
                }

                if (needsBand)
                {
                    ThemeBand(ShortenToWidth(Bold, 13, theme, PiecesRight - Margin - 12));
                    currentTheme = theme;
                }

                var baseline = y - RowPadding - 10;
                pdf.Text(Bold, BodySize, NumberX + 6, baseline, ShortenToWidth(Bold, BodySize, set.SetNumber, NameX - NumberX - 12));
                for (var l = 0; l < nameLines.Count; l++)
                    pdf.Text(Bold, BodySize, NameX, baseline - l * BodyLeading, nameLines[l]);
                RightAligned(Regular, BodySize, QtyRight, baseline, set.Quantity.ToString(CultureInfo.InvariantCulture));
                if (set.PieceCount is not null)
                    RightAligned(Regular, BodySize, PiecesRight - 6, baseline, set.TotalPieces.ToString("N0", CultureInfo.InvariantCulture));

                y -= rowHeight;
                pdf.HLine(Margin, PiecesRight, y, 0.5, 0.55);
            }
        }

        return pdf.Build();
    }

    // Wraps a set name onto at most two lines; anything beyond that is cut with "...".
    private static List<string> WrapName(string name)
    {
        var lines = new List<string>();
        var current = "";
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = 0;

        while (index < words.Length && lines.Count < MaxNameLines)
        {
            var word = words[index];
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (Width(candidate) <= NameWidth)
            {
                current = candidate;
                index++;
            }
            else if (current.Length > 0)
            {
                lines.Add(current);
                current = "";
            }
            else
            {
                // A single word wider than the column: break it where it runs out of room.
                var cut = word.Length;
                while (cut > 1 && Width(word[..cut]) > NameWidth) cut--;
                lines.Add(word[..cut]);
                words[index] = word[cut..];
            }
        }

        if (current.Length > 0 && lines.Count < MaxNameLines) lines.Add(current);

        if (index < words.Length && lines.Count > 0)
            lines[^1] = ShortenToWidth(Bold, BodySize, lines[^1] + " " + string.Join(' ', words[index..]), NameWidth);

        if (lines.Count == 0) lines.Add("");
        return lines;

        static double Width(string text) => SimplePdfWriter.TextWidth(Bold, BodySize, text);
    }

    private static string ShortenToWidth(SimplePdfWriter.Font font, double size, string text, double maxWidth)
    {
        if (SimplePdfWriter.TextWidth(font, size, text) <= maxWidth) return text;
        var cut = text.Length;
        while (cut > 0 && SimplePdfWriter.TextWidth(font, size, text[..cut] + "...") > maxWidth) cut--;
        return text[..cut].TrimEnd() + "...";
    }
}
