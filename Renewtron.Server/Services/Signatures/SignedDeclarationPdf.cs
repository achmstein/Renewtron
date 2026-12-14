using System.Globalization;
using Renewtron.Data;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Renewtron.Services;

/// <summary>
/// The signed declaration as a one-page A4 PDF: who signed, for which business names, the
/// declaration word for word as it was on screen, and their drawn signature. It's what goes to
/// ASIC with an ASIC key enquiry, so it holds nothing the client didn't see and sign.
/// </summary>
public static class SignedDeclarationPdf
{
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time");

    private const double Margin = 56;
    private const double Body = 10.5;
    private const double Leading = 15;

    public static string FileName(SignedDeclaration s)
    {
        var who = new string((s.FullName ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == ' ').ToArray()).Trim().Replace(' ', '-');
        return $"Letter-of-authority{(who.Length > 0 ? "-" + who : "")}.pdf";
    }

    public static byte[] Build(SignedDeclaration s)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        var page = builder.AddPage(PageSize.A4);
        var width = page.PageSize.Width - 2 * Margin;
        var y = page.PageSize.Height - Margin;

        // ---- title --------------------------------------------------------------------
        page.AddText("Letter of authority", 18, new PdfPoint(Margin, y - 4), bold);
        y -= 26;
        page.SetTextAndFillColor(90, 98, 112);
        page.AddText("From the business name holder, signed electronically, for ASIC", Body, new PdfPoint(Margin, y), font);
        page.ResetColor();
        y -= 16;
        Rule(page, y, width);
        y -= 26;

        // ---- who and what -------------------------------------------------------------
        var names = (s.BusinessNames ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rows = new List<(string Label, string Value)>
        {
            ("Name", Or(s.FullName)),
            ("Email", Or(s.Email)),
            ("ABN", FormatAbn(s.Abn)),
            (names.Length > 1 ? "Business names" : "Business name", names.Length == 0 ? "-" : string.Join("\n", names)),
        };
        const double labelWidth = 110;
        foreach (var (label, value) in rows)
        {
            page.SetTextAndFillColor(90, 98, 112);
            page.AddText(label, Body, new PdfPoint(Margin, y), font);
            page.ResetColor();
            foreach (var line in value.Split('\n'))
                foreach (var wrapped in Wrap(page, Latin(line), bold, Body, width - labelWidth))
                {
                    page.AddText(wrapped, Body, new PdfPoint(Margin + labelWidth, y), bold);
                    y -= Leading;
                }
            y -= 4;
        }
        y -= 14;

        // ---- the declaration, as it was on screen -------------------------------------
        page.AddText("By signing below I declare:", Body + 1, new PdfPoint(Margin, y), bold);
        y -= Leading + 6;
        var points = s.Declaration.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        const double indent = 22;
        for (var i = 0; i < points.Length; i++)
        {
            page.AddText($"{i + 1}.", Body, new PdfPoint(Margin + 4, y), font);
            foreach (var line in Wrap(page, Latin(points[i]), font, Body, width - indent))
            {
                page.AddText(line, Body, new PdfPoint(Margin + indent, y), font);
                y -= Leading;
            }
            y -= 8;
        }
        y -= 18;

        // ---- signature ----------------------------------------------------------------
        page.AddText("Signature", Body, new PdfPoint(Margin, y), bold);
        y -= 10;
        const double boxHeight = 120;
        var boxWidth = Math.Min(width, 360);
        var box = new PdfRectangle(Margin, y - boxHeight, Margin + boxWidth, y);
        page.SetStrokeColor(200, 205, 214);
        page.DrawRectangle(box.BottomLeft, box.Width, box.Height, 0.75);
        page.ResetColor();
        if (!PlaceSignature(page, s.SignaturePng, box))
        {
            page.SetTextAndFillColor(180, 40, 40);
            page.AddText("The signature image couldn't be read.", Body, new PdfPoint(box.Left + 12, box.Bottom + box.Height / 2), font);
            page.ResetColor();
        }
        y -= boxHeight + 20;

        var signedAt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(s.SignedAt, DateTimeKind.Utc), Sydney);
        var zone = Sydney.IsDaylightSavingTime(signedAt) ? "AEDT" : "AEST";
        rows =
        [
            ("Signed by", Or(s.FullName)),
            ("Date", signedAt.ToString("d MMMM yyyy, h:mm tt", CultureInfo.GetCultureInfo("en-AU")).Replace("AM", "am").Replace("PM", "pm") + " " + zone),
        ];
        foreach (var (label, value) in rows)
        {
            page.SetTextAndFillColor(90, 98, 112);
            page.AddText(label, Body, new PdfPoint(Margin, y), font);
            page.ResetColor();
            page.AddText(Latin(value), Body, new PdfPoint(Margin + labelWidth, y), bold);
            y -= Leading + 2;
        }

        // ---- footer: how it was signed ------------------------------------------------
        var how = (s.Source switch
                  {
                      "Ontraport" => "Signed on screen after paying (Ontraport order form)",
                      "Link" => "Signed on screen from the client's own signing link (sent to their email)",
                      _ => "Signed on screen after paying (online checkout)",
                  })
                  + (string.IsNullOrWhiteSpace(s.IpAddress) ? "" : $", from IP {s.IpAddress}")
                  + $". Reference {s.Id:D}.";
        var footY = Margin;
        Rule(page, footY + 14, width);
        page.SetTextAndFillColor(120, 128, 140);
        foreach (var line in Wrap(page, Latin(how), font, 8, width).Reverse())
        {
            page.AddText(line, 8, new PdfPoint(Margin, footY), font);
            footY += 10;
        }
        page.ResetColor();

        return builder.Build();
    }

    /// <summary>The drawing scaled to fit the box, centred, keeping its shape. False when the image won't read.</summary>
    private static bool PlaceSignature(PdfPageBuilder page, byte[] png, PdfRectangle box)
    {
        if (png.Length < 24) return false;
        // A PNG's width and height are big-endian ints at bytes 16 and 20 (the IHDR chunk).
        var w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        if (w <= 0 || h <= 0) return false;
        const double pad = 8;
        var scale = Math.Min((box.Width - 2 * pad) / w, (box.Height - 2 * pad) / h);
        var dw = w * scale;
        var dh = h * scale;
        var x = box.Left + (box.Width - dw) / 2;
        var y = box.Bottom + (box.Height - dh) / 2;
        try
        {
            page.AddPng(png, new PdfRectangle(x, y, x + dw, y + dh));
            return true;
        }
        catch (Exception)
        {
            // Only the magic bytes are checked when it's signed; a broken image still gives the page.
            return false;
        }
    }

    private static void Rule(PdfPageBuilder page, double y, double width)
    {
        page.SetStrokeColor(225, 228, 234);
        page.DrawLine(new PdfPoint(Margin, y), new PdfPoint(Margin + width, y), 0.75);
        page.ResetColor();
    }

    /// <summary>Breaks text into lines no wider than the space, measured in the font itself.</summary>
    private static IEnumerable<string> Wrap(PdfPageBuilder page, string text, PdfDocumentBuilder.AddedFont font, double size, double maxWidth)
    {
        var line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && Width(page, candidate, font, size) > maxWidth)
            {
                yield return line;
                line = word;
            }
            else line = candidate;
        }
        if (line.Length > 0) yield return line;
    }

    private static double Width(PdfPageBuilder page, string text, PdfDocumentBuilder.AddedFont font, double size)
    {
        IReadOnlyList<Letter> letters = page.MeasureText(text, size, new PdfPoint(0, 0), font);
        return letters.Count == 0 ? 0 : letters[^1].EndBaseLine.X - letters[0].StartBaseLine.X;
    }

    private static string FormatAbn(string? abn)
    {
        var d = new string((abn ?? "").Where(char.IsAsciiDigit).ToArray());
        return d.Length == 11 ? $"{d[..2]} {d[2..5]} {d[5..8]} {d[8..]}" : Or(abn);
    }

    private static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "-" : s.Trim();

    /// <summary>The standard PDF fonts can't show characters outside their encoding; swap the common ones, drop the rest.</summary>
    private static string Latin(string? s) =>
        new((s ?? "")
            .Replace('’', '\'').Replace('‘', '\'').Replace('“', '"').Replace('”', '"')
            .Replace('–', '-').Replace('—', '-')
            .Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
}
