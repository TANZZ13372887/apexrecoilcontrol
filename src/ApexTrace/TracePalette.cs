using System.Globalization;
using System.IO;
using System.Windows.Media;

namespace ApexTrace;

public static class TracePalette
{
    public const string DefaultTrajectory = "#6DE7C8";
    public const string DefaultGuide = "#6DE7C8";

    public static bool TryNormalize(string? value, out string hex)
    {
        string text = (value ?? "").Trim();
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length == 6 && text.All(Uri.IsHexDigit))
        {
            hex = "#" + text.ToUpperInvariant();
            return true;
        }
        hex = "";
        return false;
    }

    public static string Normalize(string? value) => TryNormalize(value, out string hex)
        ? hex : throw new InvalidDataException("颜色须为六位十六进制值，例如 #6DE7C8。");

    public static SolidColorBrush Brush(string hex, byte alpha = 255)
    {
        hex = Normalize(hex);
        var brush = new SolidColorBrush(Color.FromArgb(alpha,
            byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber),
            byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber),
            byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber)));
        brush.Freeze();
        return brush;
    }
}
