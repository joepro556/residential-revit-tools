// =============================================================================
// CTR.App — Ribbon Icon Loader
// =============================================================================
// Single owner of the convention for loading button icons:
//
//   Resources/Icons/{baseName}_{size}.png
//
// Where size is 32 (LargeImage), 16 (Image), or 96 (ToolTipImage).
//
// Every icon is rebased to 96 DPI on load. Revit's ribbon computes layout in
// WPF DIPs (`pixels × 96 / fileDPI`); a PNG saved at 72 DPI would otherwise be
// laid out as 33% larger and clipped to the button slot. Rebasing here means
// any PNG from any source (icons8, hand-exported, designer tools) renders
// correctly without per-file DPI fixups.
// =============================================================================

using System;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CTR.App.UI;

public static class RibbonIcons
{
    public const int LargeImageSize = 32;
    public const int ImageSize      = 16;

    /// <summary>
    /// Load the 32×32 LargeImage and 16×16 Image variants for a given icon
    /// base name as a tuple. Either may be null if the file is missing.
    /// </summary>
    public static (ImageSource? Large, ImageSource? Small) LoadButtonImages(string baseName)
        => (Load(baseName, LargeImageSize), Load(baseName, ImageSize));

    /// <summary>
    /// Load a pre-sized PNG icon from Resources\Icons. Filename:
    /// "{baseName}_{size}.png". Returns null if missing or undecodable.
    /// </summary>
    public static ImageSource? Load(string baseName, int size)
    {
        try
        {
            string path = ResolveIconPath(baseName, size);
            if (!File.Exists(path))
                return null;

            BitmapFrame frame;
            using (var stream = new MemoryStream(File.ReadAllBytes(path)))
            {
                frame = BitmapFrame.Create(
                    stream,
                    BitmapCreateOptions.None,
                    BitmapCacheOption.OnLoad);
            }

            // Copy raw pixels and rebuild the bitmap with explicit 96 DPI
            // metadata. This is the fix for ribbon icons appearing clipped
            // when the source PNG was exported at 72 DPI.
            int stride = (frame.PixelWidth * frame.Format.BitsPerPixel + 7) / 8;
            byte[] pixels = new byte[frame.PixelHeight * stride];
            frame.CopyPixels(pixels, stride, 0);

            var rebased = BitmapSource.Create(
                frame.PixelWidth, frame.PixelHeight,
                96, 96,
                frame.Format, frame.Palette,
                pixels, stride);

            if (rebased.CanFreeze) rebased.Freeze();
            return rebased;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveIconPath(string baseName, int size)
    {
        string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        return Path.Combine(assemblyDir, "Resources", "Icons", $"{baseName}_{size}.png");
    }
}
