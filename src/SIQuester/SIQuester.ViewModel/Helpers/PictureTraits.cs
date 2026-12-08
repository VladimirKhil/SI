namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// What kind of picture it is, as far as compression is concerned.
/// </summary>
/// <param name="IsGraphics">
/// Text, screenshot, diagram, drawing: large flat areas and sharp edges that JPEG blurs and surrounds with halos.
/// </param>
/// <param name="IsDark">Mostly dark picture: smooth dark areas show JPEG banding and blocks earlier.</param>
public sealed record PictureTraits(bool IsGraphics, bool IsDark)
{
    /// <summary>
    /// Share of neighboring pixels with (almost) the same color above which the picture is graphics.
    /// </summary>
    /// <remarks>
    /// Unlike the number of colors, this works both for grayscale photos (few colors, but no flat areas: grain and
    /// texture everywhere) and for screenshots saved as JPEG (thousands of colors from compression noise and
    /// antialiased text, but mostly flat background).
    /// </remarks>
    public const double GraphicsFlatShare = 0.5;

    /// <summary>
    /// Maximum channel difference of neighbors that still counts as "flat" (tolerates JPEG noise).
    /// </summary>
    public const int FlatTolerance = 3;

    /// <summary>
    /// Minimum share of neighboring pixels with a sharp edge between them for the picture to be graphics.
    /// </summary>
    /// <remarks>
    /// A smooth photo downscaled to screen size also has many "flat" neighbors (its grain averages out),
    /// but no sharp edges: they come from text, lines and UI elements.
    /// </remarks>
    public const double GraphicsSharpShare = 0.005;

    /// <summary>
    /// Minimum channel difference of neighbors that counts as a sharp edge.
    /// </summary>
    public const int SharpEdge = 64;

    /// <summary>
    /// Average brightness (0…255) below which the picture is dark.
    /// </summary>
    public const int DarkLuminance = 60;

    /// <summary>
    /// Analyzes BGRA pixels (fully transparent pixels are skipped).
    /// </summary>
    public static PictureTraits Analyze(byte[] bgra, int width, int height)
    {
        long pairs = 0, flatPairs = 0, sharpPairs = 0;
        long visible = 0;
        double luminance = 0;

        for (var y = 0; y < height; y++)
        {
            var row = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var i = row + x * 4;

                if (bgra[i + 3] == 0)
                {
                    continue;
                }

                visible++;
                luminance += 0.114 * bgra[i] + 0.587 * bgra[i + 1] + 0.299 * bgra[i + 2];

                if (x + 1 < width && bgra[i + 7] != 0)
                {
                    pairs++;

                    var difference = Math.Max(
                        Math.Abs(bgra[i] - bgra[i + 4]),
                        Math.Max(Math.Abs(bgra[i + 1] - bgra[i + 5]), Math.Abs(bgra[i + 2] - bgra[i + 6])));

                    if (difference <= FlatTolerance)
                    {
                        flatPairs++;
                    }
                    else if (difference >= SharpEdge)
                    {
                        sharpPairs++;
                    }
                }
            }
        }

        if (visible == 0)
        {
            return new PictureTraits(true, false);
        }

        return new PictureTraits(
            pairs > 0 && (double)flatPairs / pairs >= GraphicsFlatShare && (double)sharpPairs / pairs >= GraphicsSharpShare,
            luminance / visible < DarkLuminance);
    }
}
