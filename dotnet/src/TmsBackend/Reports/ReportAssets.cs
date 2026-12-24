using System.Reflection;
using PdfSharp.Drawing;
using PdfSharp.Fonts;

namespace TmsBackend.Reports;

/// <summary>The embedded Sarabun fonts and built-in logo, plus the on-disk logo override (logo.go).</summary>
public static class ReportAssets
{
    public const string FontFamily = "Sarabun";

    public static byte[] DefaultLogo { get; } = Read("logo.png");

    private static readonly Lock FontLock = new();

    /// <summary>PDFsharp has one process-wide font resolver; call before creating any XFont.</summary>
    public static void RegisterFonts()
    {
        lock (FontLock)
            GlobalFontSettings.FontResolver ??= new Resolver();
    }

    /// <summary>Creates the logo file with the built-in logo if there is none. An existing file is never overwritten.</summary>
    public static void EnsureLogoFile(string path)
    {
        if (File.Exists(path))
            return;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, DefaultLogo);
    }

    /// <summary>Read fresh each time, so replacing the file needs no restart.</summary>
    public static byte[] LoadLogo(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 0)
                return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Missing or unreadable: use the built-in logo.
        }
        return DefaultLogo;
    }

    /// <summary>The logo as an image, or null unless it is a decodable PNG or JPEG.</summary>
    internal static XImage? TryDecode(byte[]? logo)
    {
        if (logo is null || logo.Length < 8)
            return null;
        var png = logo[0] == 0x89 && logo[1] == 'P' && logo[2] == 'N' && logo[3] == 'G';
        var jpeg = logo[0] == 0xFF && logo[1] == 0xD8;
        if (!png && !jpeg)
            return null;
        try
        {
            return XImage.FromStream(new MemoryStream(logo));
        }
        catch (Exception)
        {
            // PDFsharp's decoders throw assorted types on a corrupt file.
            return null;
        }
    }

    private static byte[] Read(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Reports." + name)
            ?? throw new InvalidOperationException($"missing embedded resource {name}");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private sealed class Resolver : IFontResolver
    {
        private const string Regular = "Sarabun-Regular.ttf";
        private const string Bold = "Sarabun-Bold.ttf";

        public byte[] GetFont(string faceName) => Read(faceName);

        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => new(bold ? Bold : Regular);
    }
}
