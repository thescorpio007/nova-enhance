namespace NovaEnhance;

/// <summary>
/// ✂ Pull the exact pages out of a PDF into a new, small PDF — the real page (text and vectors kept), not a picture. Used to
/// gather the governing pages (spec clause, IFC / ID sheet) beside a review so the links open from the same folder without the
/// VPN. Read-only on the source. Falls back to a page image when a PDF can't be copied page-for-page. Designed by A.HAMROUNI
/// </summary>
static class PdfExtract
{
    /// <summary>Copy one page of a PDF into a new one-page PDF. True on success.</summary>
    public static bool Page(string src, int page, string outPath) => Pages(src, new[] { page }, outPath);

    /// <summary>Copy the given 1-based pages of a PDF into a new PDF, in order. True on success.</summary>
    public static bool Pages(string src, int[] pages, string outPath)
    {
        try
        {
            using var s = PdfSharp.Pdf.IO.PdfReader.Open(LongPath.Usable(src), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            using var d = new PdfSharp.Pdf.PdfDocument();
            bool any = false;
            foreach (var p in pages)
                if (p >= 1 && p <= s.PageCount) { d.AddPage(s.Pages[p - 1]); any = true; }
            if (!any) return false;
            d.Save(outPath);
            return true;
        }
        catch (Exception e) { Log.Warn("pdf extract", $"{System.IO.Path.GetFileName(src)}: {e.Message}"); return false; }
    }

    /// <summary>A page saved as a PNG picture, when the PDF can't be copied (encrypted / odd). "" on failure.</summary>
    public static string PageImage(string src, int page, string outPath)
    {
        try
        {
            var pic = Ocr.Picture(LongPath.Usable(src), page);
            if (pic.Data == null || pic.Data.Length == 0) return "";
            System.IO.File.WriteAllBytes(outPath, pic.Data);
            return outPath;
        }
        catch (Exception e) { Log.Warn("pdf extract", "image: " + e.Message); return ""; }
    }
}
