using System;

namespace OsmoWin;

internal static class PreviewGeometry
{
    internal static (double X, double Y, double Width, double Height) Fit(double width, double height, int frameWidth, int frameHeight)
    {
        double scale = Math.Min(width / frameWidth, height / frameHeight);
        double w = frameWidth * scale, h = frameHeight * scale;
        return ((width - w) / 2, (height - h) / 2, w, h);
    }

    internal static double AimRate(double delta)
    {
        double strength = Math.Clamp((Math.Abs(delta) - 12) / 125, 0, 1);
        return Math.Sign(delta) * strength * strength * 32;
    }

    internal static double WrapYaw(double angle) => ((angle + 180) % 360 + 360) % 360 - 180;
}
