using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Muesli.Windows.Services;

/// <summary>
/// The selectable text of a PDF. Windows can draw PDF pages but has no way to read their text.
/// Pages are 1-based and read only when asked for.
/// </summary>
public sealed class PdfTextReader : IDisposable
{
    private readonly PdfDocument _document;

    private PdfTextReader(PdfDocument document) => _document = document;

    /// <summary>Null when the file is locked with a password or is not a PDF this reader understands.</summary>
    public static PdfTextReader? TryOpen(byte[] pdf)
    {
        try { return new PdfTextReader(PdfDocument.Open(pdf)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return null; }
    }

    public int PageCount => _document.NumberOfPages;

    /// <summary>Text in reading order, or empty for a scanned page or one whose text cannot be decoded.</summary>
    public string Text(int page)
    {
        try { return ContentOrderTextExtractor.GetText(_document.GetPage(page), addDoubleNewline: true).Replace("\r\n", "\n").Trim(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return ""; }
    }

    public void Dispose() => _document.Dispose();
}
