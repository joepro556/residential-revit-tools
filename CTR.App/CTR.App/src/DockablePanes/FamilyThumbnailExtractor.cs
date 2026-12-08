// =============================================================================
// CTR.App — RFA Thumbnail Extractor
// =============================================================================
// Returns the preview PNG that Revit embedded in an .rfa (the same image
// Windows Explorer shows) using three sources, in order of preference:
//
//   1. Sidecar override — a "<family>_thumb.png" next to the .rfa. Used for
//      manual custom thumbnails AND any future API-generated previews.
//   2. The "RevitPreview4.0" stream, read out of the .rfa's OLE/Compound-File
//      structured storage (see CompoundFile.cs). This is the authoritative
//      preview and is read deterministically from its own stream.
//   3. Legacy fallback: byte-scan the first few MB for the first PNG signature.
//      Kept only for files where (2) can't be read.
//
// Source (3) — the original pyRevit approach — grabs whatever PNG appears first
// physically, which for some families is a material texture / cached element
// image rather than the preview, so it never worked for all families. Reading
// stream (2) directly fixes that.
// =============================================================================

using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CTR.App.DockablePanes;

public static class FamilyThumbnailExtractor
{
    private const int ScanBytes = 5 * 1024 * 1024;   // 5 MB
    private const int DecodeWidth = 128;

    /// <summary>OLE stream inside the .rfa that holds the embedded preview PNG.</summary>
    private const string PreviewStreamName = "RevitPreview4.0";

    /// <summary>PNG file signature: \x89 P N G \r \n \x1A \n</summary>
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>End-of-PNG marker: I E N D \xAE B ` \x82</summary>
    private static readonly byte[] PngEndMarker = { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    /// <summary>Sidecar PNG path next to the .rfa, e.g. MyFam_thumb.png.</summary>
    public static string SidecarThumbnailPath(string rfaPath)
        => Path.Combine(
            Path.GetDirectoryName(rfaPath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(rfaPath) + "_thumb.png");

    /// <summary>
    /// Returns the thumbnail for an .rfa, preferring a sidecar override.
    /// Returns null when no thumbnail can be extracted.
    /// </summary>
    public static ImageSource? Extract(string rfaPath)
    {
        if (string.IsNullOrEmpty(rfaPath) || !File.Exists(rfaPath))
            return null;

        // 1. Sidecar override (manual custom thumbnail OR API-generated preview).
        var sidecar = SidecarThumbnailPath(rfaPath);
        if (File.Exists(sidecar))
        {
            var fromSidecar = LoadFromFile(sidecar);
            if (fromSidecar != null) return fromSidecar;
        }

        // 2. Authoritative preview from the RevitPreview4.0 stream.
        var fromStream = ExtractFromPreviewStream(rfaPath);
        if (fromStream != null) return fromStream;

        // 3. Legacy fallback: first PNG anywhere in the first few MB.
        return ExtractByScan(rfaPath);
    }

    /// <summary>
    /// Reads the preview PNG out of the .rfa's "RevitPreview4.0" OLE stream. The
    /// stream begins with a short Revit header before the PNG, so we still locate
    /// the PNG signature within it — but only within THIS stream, so other
    /// embedded PNGs (textures, cached element images) can't be mistaken for it.
    /// </summary>
    private static ImageSource? ExtractFromPreviewStream(string rfaPath)
    {
        try
        {
            byte[]? stream = CompoundFile.ReadNamedStream(rfaPath, PreviewStreamName);
            if (stream == null) return null;

            int pngStart = IndexOf(stream, PngSignature, 0);
            if (pngStart < 0) return null;

            int endIdx = IndexOf(stream, PngEndMarker, pngStart);
            int sliceEnd = endIdx >= 0 ? endIdx + PngEndMarker.Length : stream.Length;

            int length = sliceEnd - pngStart;
            if (length <= 0) return null;

            byte[] png = new byte[length];
            Buffer.BlockCopy(stream, pngStart, png, 0, length);
            return DecodePng(png);
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? ExtractByScan(string rfaPath)
    {
        try
        {
            byte[] head = ReadFirstBytes(rfaPath, ScanBytes);
            int pngStart = IndexOf(head, PngSignature, 0);
            if (pngStart < 0) return null;

            int endIdx = IndexOf(head, PngEndMarker, pngStart);
            int sliceEnd = endIdx >= 0
                ? endIdx + PngEndMarker.Length
                : Math.Min(head.Length, pngStart + 500_000);

            int length = sliceEnd - pngStart;
            if (length <= 0) return null;

            byte[] png = new byte[length];
            Buffer.BlockCopy(head, pngStart, png, 0, length);
            return DecodePng(png);
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static byte[] ReadFirstBytes(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int toRead = (int)Math.Min(fs.Length, maxBytes);
        byte[] buffer = new byte[toRead];
        int read = 0;
        while (read < toRead)
        {
            int n = fs.Read(buffer, read, toRead - read);
            if (n <= 0) break;
            read += n;
        }
        if (read == toRead) return buffer;
        var trimmed = new byte[read];
        Buffer.BlockCopy(buffer, 0, trimmed, 0, read);
        return trimmed;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int startIndex)
    {
        if (needle.Length == 0) return startIndex;
        int max = haystack.Length - needle.Length;
        for (int i = startIndex; i <= max; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private static BitmapImage? DecodePng(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption       = BitmapCacheOption.OnLoad;
            bmp.StreamSource      = ms;
            bmp.DecodePixelWidth  = DecodeWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? LoadFromFile(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return DecodePng(bytes);
        }
        catch
        {
            return null;
        }
    }
}
