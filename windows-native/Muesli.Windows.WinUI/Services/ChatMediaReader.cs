using System.Runtime.InteropServices.WindowsRuntime;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// Images, PDF pages and text recognition for chat attachments, using what Windows ships. Everything
/// happens on this PC and in memory; nothing extracted from a file is written to disk.
/// </summary>
public sealed class ChatMediaReader : IChatMediaReader
{
    private const long MaximumPixels = 100_000_000;

    public async Task<byte[]> ReadImageAsync(string path, int maximumPixels, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        try
        {
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
            if ((long)decoder.PixelWidth * decoder.PixelHeight > MaximumPixels) throw ChatFileException.TooLarge();
            var scale = Math.Min(1, (double)maximumPixels / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                InterpolationMode = BitmapInterpolationMode.Fant,
                ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale))
            };
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken);
            return await JpegAsync(bitmap, 0.7f, cancellationToken);
        }
        // Not an image, a damaged one, or a format (such as HEIC) whose Windows extension is missing.
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or NotSupportedException or InvalidCastException)
        {
            throw ChatFileException.UnreadableImage();
        }
    }

    public async Task<IChatPdf> OpenPdfAsync(string path, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var stream = new MemoryStream(bytes).AsRandomAccessStream();
        try
        {
            var document = await PdfDocument.LoadFromStreamAsync(stream).AsTask(cancellationToken);
            if (document.PageCount > 0) return new Pdf(stream, document, PdfTextReader.TryOpen(bytes));
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) { }
        stream.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        throw ChatFileException.UnreadablePdf();
    }

    /// <summary>JPEG has no transparency, so a clear background becomes white rather than black.</summary>
    private static async Task<byte[]> JpegAsync(SoftwareBitmap bitmap, float quality, CancellationToken cancellationToken)
    {
        var pixels = new byte[4 * bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        for (var index = 0; index < pixels.Length; index += 4)
        {
            var white = 255 - pixels[index + 3];
            if (white == 0) continue;
            pixels[index] = (byte)Math.Min(255, pixels[index] + white);
            pixels[index + 1] = (byte)Math.Min(255, pixels[index + 1] + white);
            pixels[index + 2] = (byte)Math.Min(255, pixels[index + 2] + white);
            pixels[index + 3] = 255;
        }
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output,
            new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, global::Windows.Foundation.PropertyType.Single) }).AsTask(cancellationToken);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync().AsTask(cancellationToken);
        var result = new byte[output.Size];
        await output.AsStreamForRead().ReadExactlyAsync(result, cancellationToken);
        return result;
    }

    private sealed class Pdf(IRandomAccessStream stream, PdfDocument document, PdfTextReader? text) : IChatPdf
    {
        private const string NoRecognition = "[This page has no selectable text, and Windows text recognition is not installed on this PC.]";

        public int PageCount => (int)document.PageCount;

        public string SelectableText(int page) => text is not null && page <= text.PageCount ? text.Text(page) : "";

        public async Task<string> RecognizeTextAsync(int page, CancellationToken cancellationToken)
        {
            if (Engine() is not { } engine) return SelectableText(page).Length == 0 ? NoRecognition : "";
            using var bitmap = await DrawAsync(page, (int)Math.Min(2_400, OcrEngine.MaxImageDimension), cancellationToken);
            var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken);
            return string.Join('\n', result.Lines.Select(line => line.Text));
        }

        public async Task<byte[]> RenderAsync(int page, int maximumPixels, CancellationToken cancellationToken)
        {
            using var bitmap = await DrawAsync(page, maximumPixels, cancellationToken);
            return await JpegAsync(bitmap, 0.65f, cancellationToken);
        }

        private async Task<SoftwareBitmap> DrawAsync(int number, int maximumPixels, CancellationToken cancellationToken)
        {
            using var page = document.GetPage((uint)number - 1);
            var scale = maximumPixels / Math.Max(page.Size.Width, page.Size.Height);
            using var drawn = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(drawn, new PdfPageRenderOptions
            {
                DestinationWidth = Math.Max(1, (uint)(page.Size.Width * scale)),
                DestinationHeight = Math.Max(1, (uint)(page.Size.Height * scale)),
                BitmapEncoderId = BitmapEncoder.BmpEncoderId
            }).AsTask(cancellationToken);
            var decoder = await BitmapDecoder.CreateAsync(drawn).AsTask(cancellationToken);
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(cancellationToken);
        }

        /// <summary>The user's own languages first, then any other recognizer Windows has installed.</summary>
        private static OcrEngine? Engine() => OcrEngine.TryCreateFromUserProfileLanguages()
            ?? OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(engine => engine is not null);

        public void Dispose() { text?.Dispose(); stream.Dispose(); }
    }
}
