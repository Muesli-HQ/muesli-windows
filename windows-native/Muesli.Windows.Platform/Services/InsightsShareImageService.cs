using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace Muesli.Windows.Services;

public sealed record InsightsShareCardData(
    string RangeLabel,
    int DictationWords,
    int MeetingWords,
    int Meetings,
    int AverageWpm,
    int CurrentStreakDays,
    int LongestStreakDays);

/// <summary>Creates a transcript-free, deterministic 1200×630 activity card.</summary>
public static class InsightsShareImageService
{
    public const int Width = 1200;
    public const int Height = 630;

    private const int Margin = 54;
    private const int ContentWidth = Width - (2 * Margin);
    private const int PanelRadius = 14;
    private const int StatsTop = 407;
    private const int StatsHeight = 112;
    private const int FooterTop = 556;
    private const int LogoSize = 54;

    private static readonly Color Night = Color.FromArgb(9, 13, 17);
    private static readonly Color Pale = Color.FromArgb(232, 242, 250);
    private static readonly Color Muted = Color.FromArgb(156, 173, 189);
    private static readonly Color Cyan = Color.FromArgb(51, 199, 232);

    public static string DefaultAssetsDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "Assets");

    public static void SavePng(string path, InsightsShareCardData data, string? assetsDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(data);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + $".{Guid.NewGuid():N}.tmp";
        using var bitmap = Render(data, assetsDirectory ?? DefaultAssetsDirectory);
        bitmap.Save(temporary, ImageFormat.Png);
        File.Move(temporary, fullPath, true);
    }

    private static Bitmap Render(InsightsShareCardData data, string assets)
    {
        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using var canvas = Graphics.FromImage(bitmap);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
        canvas.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var fonts = new CardFonts(Path.Combine(assets, "fonts"));

        DrawBackground(canvas, Path.Combine(assets, "insights-share-background.png"));
        DrawBrand(canvas, fonts, Path.Combine(assets, "Square44x44Logo.targetsize-256.png"));
        Draw(canvas, data.RangeLabel.ToUpperInvariant(), fonts.SemiBold(14), WithOpacity(Pale, 0.82), Margin, Margin, 1.9f);
        Draw(canvas, data.DictationWords.ToString("N0"), fonts.Bold(108), Pale, Margin - 4, 167, -5);
        Draw(canvas, "WORDS DICTATED", fonts.Bold(18), Muted, Margin, 314, 2.8f);
        Draw(canvas, $"{data.MeetingWords:N0} words transcribed in meetings", fonts.Medium(18), Muted, Margin, 341);
        DrawStats(canvas, fonts,
        [
            (data.Meetings.ToString("N0"), "MEETINGS"),
            (data.AverageWpm.ToString("N0"), "DICTATION WPM"),
            (Days(data.CurrentStreakDays), "CURRENT STREAK"),
            (Days(data.LongestStreakDays), "LONGEST STREAK")
        ]);
        DrawFooter(canvas, fonts);
        return bitmap;
    }

    private static string Days(int count) => $"{count:N0} {(count == 1 ? "DAY" : "DAYS")}";

    private static void DrawBackground(Graphics canvas, string imagePath)
    {
        canvas.Clear(Color.FromArgb(14, 18, 23));
        if (File.Exists(imagePath))
        {
            using var image = Image.FromFile(imagePath);
            canvas.DrawImage(image, new Rectangle(0, 0, Width, Height));
        }

        using var shade = new SolidBrush(WithOpacity(Night, 0.10));
        canvas.FillRectangle(shade, 0, 0, Width, Height);
    }

    private static void DrawBrand(Graphics canvas, CardFonts fonts, string logoPath)
    {
        const string name = "muesli";
        const float tracking = -1.1f;
        var font = fonts.Bold(30);
        var hasLogo = File.Exists(logoPath);
        var logoWidth = hasLogo ? LogoSize + 11 : 0;
        var width = (int)Math.Ceiling(28 + logoWidth + Measure(canvas, name, font, tracking));
        var panel = new Rectangle(Width - Margin - width, Margin, width, LogoSize + 18);
        FillPanel(canvas, panel, 0.44, 0.12);
        if (hasLogo)
        {
            using var logo = Image.FromFile(logoPath);
            canvas.DrawImage(logo, new Rectangle(panel.X + 14, panel.Y + 9, LogoSize, LogoSize));
        }

        Draw(canvas, name, font, Pale, panel.X + 14 + logoWidth, panel.Y + ((panel.Height - font.GetHeight(canvas)) / 2), tracking);
    }

    private static void DrawStats(Graphics canvas, CardFonts fonts, IReadOnlyList<(string Value, string Label)> stats)
    {
        FillPanel(canvas, new Rectangle(Margin, StatsTop, ContentWidth, StatsHeight), 0.48, 0.16);
        using var divider = new SolidBrush(WithOpacity(Color.White, 0.11));
        var width = ContentWidth / (float)stats.Count;
        for (var index = 0; index < stats.Count; index++)
        {
            var left = Margin + (index * width);
            if (index > 0) canvas.FillRectangle(divider, left, StatsTop + ((StatsHeight - 58) / 2), 1, 58);
            Draw(canvas, stats[index].Value, fonts.SemiBold(30), Pale, left + 24, StatsTop + 24, -0.8f);
            Draw(canvas, stats[index].Label, fonts.Bold(12), Muted, left + 24, StatsTop + 72, 1.7f);
        }
    }

    private static void DrawFooter(Graphics canvas, CardFonts fonts)
    {
        const string site = "muesli.works";
        DrawShadowed(canvas, "Private by design. Made on this PC.", fonts.Medium(15), WithOpacity(Pale, 0.88), Margin);
        DrawShadowed(canvas, site, fonts.SemiBold(15), Cyan, Width - Margin - Measure(canvas, site, fonts.SemiBold(15), 0));
    }

    private static void DrawShadowed(Graphics canvas, string text, Font font, Color color, float x)
    {
        Draw(canvas, text, font, WithOpacity(Color.Black, 0.48), x, FooterTop + 1);
        Draw(canvas, text, font, color, x, FooterTop);
    }

    private static void FillPanel(Graphics canvas, Rectangle bounds, double fill, double border)
    {
        using var path = RoundedRectangle(bounds, PanelRadius);
        using var brush = new SolidBrush(WithOpacity(Night, fill));
        using var pen = new Pen(WithOpacity(Color.White, border));
        canvas.FillPath(brush, path);
        canvas.DrawPath(pen, path);
    }

    private static void Draw(Graphics canvas, string text, Font font, Color color, float x, float y, float tracking = 0)
    {
        using var brush = new SolidBrush(color);
        if (tracking == 0)
        {
            canvas.DrawString(text, font, brush, x, y, StringFormat.GenericTypographic);
            return;
        }

        foreach (var character in text)
        {
            canvas.DrawString(character.ToString(), font, brush, x, y, StringFormat.GenericTypographic);
            x += Advance(canvas, character.ToString(), font) + tracking;
        }
    }

    private static float Measure(Graphics canvas, string text, Font font, float tracking) =>
        tracking == 0 ? Advance(canvas, text, font) : text.Sum(character => Advance(canvas, character.ToString(), font) + tracking);

    private static float Advance(Graphics canvas, string text, Font font)
    {
        using var format = new StringFormat(StringFormat.GenericTypographic);
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        return canvas.MeasureString(text, font, PointF.Empty, format).Width;
    }

    private static Color WithOpacity(Color color, double opacity) =>
        Color.FromArgb((int)Math.Round(opacity * byte.MaxValue), color);

    private static GraphicsPath RoundedRectangle(Rectangle rectangle, int radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rectangle.Left, rectangle.Top, diameter, diameter, 180, 90);
        path.AddArc(rectangle.Right - diameter, rectangle.Top, diameter, diameter, 270, 90);
        path.AddArc(rectangle.Right - diameter, rectangle.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rectangle.Left, rectangle.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class CardFonts(string directory) : IDisposable
    {
        private const string Fallback = "Segoe UI";
        private readonly List<PrivateFontCollection> _collections = [];
        private readonly Dictionary<(string Face, float Size), Font> _fonts = [];

        public Font Medium(float size) => Get("Medium", size);
        public Font SemiBold(float size) => Get("SemiBold", size);
        public Font Bold(float size) => Get("Bold", size);

        private Font Get(string face, float size)
        {
            if (_fonts.TryGetValue((face, size), out var known)) return known;
            var family = Load(Path.Combine(directory, $"NunitoSans-{face}.ttf"));
            var style = family is null
                ? face == "Medium" ? FontStyle.Regular : FontStyle.Bold
                : family.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold;
            return _fonts[(face, size)] = family is null
                ? new Font(Fallback, size, style, GraphicsUnit.Pixel)
                : new Font(family, size, style, GraphicsUnit.Pixel);
        }

        private FontFamily? Load(string path)
        {
            if (!File.Exists(path)) return null;
            var collection = new PrivateFontCollection();
            _collections.Add(collection);
            collection.AddFontFile(path);
            return collection.Families.FirstOrDefault();
        }

        public void Dispose()
        {
            foreach (var font in _fonts.Values) font.Dispose();
            foreach (var collection in _collections) collection.Dispose();
        }
    }
}
