using System.Globalization;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace TmsBackend.Reports;

public sealed class TooManyRowsException(string message = "report exceeds the maximum number of rows") : Exception(message);

public sealed record ReportResult(int Rows, int Pages);

/// <summary>
/// Draws the temperature Report as an A4 PDF with the layout of
/// internal/reports/pdf.go. Measurements are in millimetres, as there.
/// </summary>
public static class ReportPdf
{
    private const string Title = "รายงานการบันทึกค่าอุณหภูมิ";
    private const string FooterTitle = "Temperature Monitoring System";
    private const string EmptyText = "ไม่พบข้อมูลในช่วงเวลาที่เลือก";

    private const double PageWidth = 210, PageHeight = 297, Margin = 15, BottomMargin = 18;
    private const double RowHeight = 6.5, CellMargin = 1, LogoSize = 21, LogoGap = 3.5;
    private const double Usable = PageWidth - 2 * Margin;
    private const double PointsPerMm = 72 / 25.4;

    // IP 20%, Prob No. 10%, name 25%, temp 15%, time 30%.
    private static readonly double[] Widths = [Usable * 0.20, Usable * 0.10, Usable * 0.25, Usable * 0.15, Usable * 0.30];
    private static readonly char[] Aligns = ['L', 'C', 'L', 'C', 'C'];
    private static readonly string[] Heads = ["IP", "Prob No.", "ชื่อเครื่อง", "อุณหภูมิ (°C)", "เวลา"];

    /// <param name="next">Returns the next row, or null when there are no more.</param>
    /// <param name="maxRows">Zero or negative means no limit.</param>
    public static ReportResult Write(Stream output, string startDate, string endDate, Func<ReportRow?> next, int maxRows, byte[]? logo)
    {
        ReportAssets.RegisterFonts();
        using var document = new PdfDocument();
        using var image = ReportAssets.TryDecode(logo);

        var body = Font(9.5);
        var head = Font(10, bold: true);
        var fill = new XSolidBrush(XColor.FromArgb(250, 250, 250));
        var headFill = new XSolidBrush(XColor.FromArgb(240, 240, 240));
        var rule = new XPen(XColor.FromArgb(204, 204, 204), 0.2 * PointsPerMm);
        var headRule = new XPen(XColors.Black, 0.2 * PointsPerMm);

        XGraphics? g = null;
        var y = 0.0;

        void NewPage()
        {
            g?.Dispose();
            var page = document.AddPage();
            page.Size = PageSize.A4;
            g = XGraphics.FromPdfPage(page);
            y = Margin;
            if (document.PageCount == 1)
                y = DrawTitleBlock(g, image, $"ตั้งแต่วันที่ {FormatDate(startDate)} - {FormatDate(endDate)}");
            var x = Margin;
            for (var i = 0; i < Heads.Length; i++)
            {
                g.DrawRectangle(headFill, Rect(x, y, Widths[i], RowHeight + 1));
                Line(g, headRule, x, y, Widths[i]);
                Line(g, headRule, x, y + RowHeight + 1, Widths[i]);
                Cell(g, head, XBrushes.Black, x, y, Widths[i], RowHeight + 1, Heads[i], Aligns[i]);
                x += Widths[i];
            }
            y += RowHeight + 1;
        }

        try
        {
            NewPage();
            var n = 0;
            while (next() is { } row)
            {
                if (maxRows > 0 && n >= maxRows)
                    throw new TooManyRowsException();
                if (y + RowHeight > PageHeight - BottomMargin)
                    NewPage();

                string[] cells =
                [
                    row.Ip,
                    row.ProbeNo.ToString(CultureInfo.InvariantCulture),
                    row.MachineName == "" ? "-" : row.MachineName,
                    row.Temp?.ToString("F2", CultureInfo.InvariantCulture) ?? "-",
                    row.Time.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
                ];
                var x = Margin;
                for (var i = 0; i < cells.Length; i++)
                {
                    if (n % 2 == 0)
                        g!.DrawRectangle(fill, Rect(x, y, Widths[i], RowHeight));
                    Line(g!, rule, x, y + RowHeight, Widths[i]);
                    Cell(g!, body, XBrushes.Black, x, y, Widths[i], RowHeight, cells[i], Aligns[i]);
                    x += Widths[i];
                }
                y += RowHeight;
                n++;
            }

            if (n == 0)
                Cell(g!, body, XBrushes.Black, Margin, y + 2, Usable, 12, EmptyText, 'C');

            g!.Dispose();
            g = null;
            DrawFooters(document);
            var pages = document.PageCount;
            document.Save(output, closeStream: false);
            return new ReportResult(n, pages);
        }
        finally
        {
            g?.Dispose();
        }
    }

    // Done last, when the total page count is known.
    private static void DrawFooters(PdfDocument document)
    {
        var font = Font(9);
        var grey = new XSolidBrush(XColor.FromArgb(102, 102, 102));
        var total = document.PageCount;
        for (var i = 0; i < total; i++)
        {
            using var g = XGraphics.FromPdfPage(document.Pages[i], XGraphicsPdfPageOptions.Append);
            Cell(g, font, grey, Margin, PageHeight - 13, Usable, 6, FooterTitle, 'L');
            Cell(g, font, grey, Margin, PageHeight - 13, Usable, 6, $"หน้า {i + 1} / {total}", 'R');
        }
    }

    /// <summary>Logo on the left, title and date range beside it, the group centred. Returns the y below it.</summary>
    private static double DrawTitleBlock(XGraphics g, XImage? logo, string range)
    {
        var titleFont = Font(18, bold: true);
        var rangeFont = Font(12);
        var titleWidth = Width(g, titleFont, Title);
        var rangeWidth = Width(g, rangeFont, range);
        var textWidth = Math.Max(titleWidth, rangeWidth);
        var groupWidth = textWidth + (logo != null ? LogoSize + LogoGap : 0);
        var x = (PageWidth - groupWidth) / 2;

        if (logo != null)
        {
            g.DrawImage(logo, Rect(x, Margin, LogoSize, LogoSize));
            x += LogoSize + LogoGap;
        }

        const double blockHeight = 9.0 + 6.5;
        var top = Margin + (LogoSize - blockHeight) / 2;
        // Widened by the cell margin on both sides so the text starts exactly where intended.
        Cell(g, titleFont, XBrushes.Black, x + (textWidth - titleWidth) / 2 - CellMargin, top, titleWidth + 2 * CellMargin, 9, Title, 'L');
        Cell(g, rangeFont, XBrushes.Black, x + (textWidth - rangeWidth) / 2 - CellMargin, top + 9, rangeWidth + 2 * CellMargin, 6.5, range, 'L');
        return Margin + LogoSize + 5;
    }

    private static XFont Font(double points, bool bold = false) =>
        new(ReportAssets.FontFamily, points, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);

    private static XRect Rect(double x, double y, double w, double h) =>
        new(x * PointsPerMm, y * PointsPerMm, w * PointsPerMm, h * PointsPerMm);

    private static void Line(XGraphics g, XPen pen, double x, double y, double w) =>
        g.DrawLine(pen, x * PointsPerMm, y * PointsPerMm, (x + w) * PointsPerMm, y * PointsPerMm);

    private static double Width(XGraphics g, XFont font, string text) => g.MeasureString(text, font).Width / PointsPerMm;

    /// <summary>One line of text in a cell, with stacked Thai tone marks lifted.</summary>
    private static void Cell(XGraphics g, XFont font, XBrush brush, double x, double y, double w, double h, string text, char align)
    {
        var (stripped, marks) = ThaiText.SplitStackedMarks(text);
        var size = font.Size / PointsPerMm;
        var baseline = y + h / 2 + 0.3 * size;
        var start = align switch
        {
            'R' => x + w - CellMargin - Width(g, font, stripped),
            'C' => x + (w - Width(g, font, stripped)) / 2,
            _ => x + CellMargin,
        };
        g.DrawString(stripped, font, brush, start * PointsPerMm, baseline * PointsPerMm);
        foreach (var m in marks)
        {
            g.DrawString(m.Mark.ToString(), font, brush,
                (start + Width(g, font, m.Before)) * PointsPerMm, (baseline - ThaiText.LiftEm * size) * PointsPerMm);
        }
    }

    private static string FormatDate(string s) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
            : s;
}
