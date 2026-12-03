using System.Globalization;
using System.Text.Json.Nodes;
using Hearth.Domain;

namespace Hearth.Infrastructure.Hue;

/// <summary>
/// The panel's colours (<c>#rrggbb</c>, kelvin) to and from what the Hue API takes (CIE xy, mirek),
/// using the wide-gamut sRGB conversion Signify documents for Hue. The bridge fits an xy outside a
/// light's gamut to the nearest colour the light can make, so no gamut is applied here.
/// </summary>
internal static class HueColor
{
    /// <summary>The bridge's mirek range for white: 153 (about 6500 K) to 500 (2000 K).</summary>
    public const int MinMirek = 153;
    public const int MaxMirek = 500;

    /// <summary>D65, the white point, for black (which has no chromaticity).</summary>
    private static readonly (double X, double Y) White = (0.3127, 0.3290);

    public static int ToMirek(int kelvin) =>
        Math.Clamp((int)Math.Round(1_000_000.0 / Light.NormalizeColorTemp(kelvin)), MinMirek, MaxMirek);

    public static int ToKelvin(double mirek) => (int)Math.Round(1_000_000 / mirek);

    /// <summary>A <c>#rrggbb</c> colour as Hue xy, to four places as the bridge takes it.</summary>
    public static (double X, double Y) ToXy(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        var r = Linear(Channel(hex, 1));
        var g = Linear(Channel(hex, 3));
        var b = Linear(Channel(hex, 5));

        var x = (r * 0.664511) + (g * 0.154324) + (b * 0.162028);
        var y = (r * 0.283881) + (g * 0.668433) + (b * 0.047685);
        var z = (r * 0.000088) + (g * 0.072310) + (b * 0.986039);
        var sum = x + y + z;
        return sum == 0 ? White : (Math.Round(x / sum, 4), Math.Round(y / sum, 4));
    }

    /// <summary>Hue xy as <c>#rrggbb</c> at full brightness: the colour itself, however dim the light is.</summary>
    public static string ToHex(double x, double y)
    {
        if (y <= 0)
        {
            return "#ffffff";
        }

        var bigX = x / y;
        var bigZ = (1 - x - y) / y;
        double[] rgb =
        [
            (bigX * 1.656492) - 0.354851 - (bigZ * 0.255038),
            (-bigX * 0.707196) + 1.655397 + (bigZ * 0.036152),
            (bigX * 0.051713) - 0.121364 + (bigZ * 1.011530),
        ];

        // Out of gamut comes back negative; then scale so the brightest channel is full.
        rgb = [.. rgb.Select(c => Math.Max(0, c))];
        var max = rgb.Max();
        if (max > 0)
        {
            rgb = [.. rgb.Select(c => c / max)];
        }

        return "#" + string.Concat(rgb.Select(c => ((int)Math.Round(Gamma(c) * 255)).ToString("x2", CultureInfo.InvariantCulture)));
    }

    /// <summary>The <c>color</c> object of a light or grouped-light PUT.</summary>
    public static JsonObject ColorBody(string hex)
    {
        var (x, y) = ToXy(hex);
        return new JsonObject { ["xy"] = new JsonObject { ["x"] = x, ["y"] = y } };
    }

    public static JsonObject TemperatureBody(int kelvin) => new() { ["mirek"] = ToMirek(kelvin) };

    private static double Channel(string hex, int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;

    private static double Linear(double c) => c > 0.04045 ? Math.Pow((c + 0.055) / 1.055, 2.4) : c / 12.92;

    private static double Gamma(double c) => Math.Clamp(c <= 0.0031308 ? 12.92 * c : (1.055 * Math.Pow(c, 1 / 2.4)) - 0.055, 0, 1);
}
