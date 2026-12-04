using System;
using System.Linq;

namespace OsmoWin;

internal enum ExposureAxis { Iso, Shutter, Aperture }
internal readonly record struct ExposureStep(ExposureAxis Axis, int Value);
internal sealed class ExposureFollowPlan
{
    internal static readonly int[] IsoValues = [100, 200, 400, 800, 1600, 3200];
    internal static readonly int[] ShutterValues = [30, 40, 50, 60, 80, 100, 160, 200, 320, 400, 500, 640, 800, 1000, 1250, 1600, 2000];
    internal static readonly int[] ApertureValues = [170, 200, 220, 250, 280, 320, 350, 400, 450, 500, 560, 630, 710, 800, 900, 1000, 1100, 1300, 1400, 1600];
    private readonly int[] _iso, _shutter, _aperture;
    public ExposureFollowPlan(int minIso, int maxIso, int slow, int fast, int open, int closed)
    {
        _iso = Range(IsoValues, minIso, maxIso);
        _shutter = Range(ShutterValues, slow, fast);
        _aperture = Range(ApertureValues, open, closed);
    }
    private static int[] Range(int[] values, int min, int max)
    {
        if (min > max || !values.Contains(min) || !values.Contains(max)) throw new ArgumentException("Invalid exposure bounds");
        return values.Where(v => v >= min && v <= max).ToArray();
    }
    internal ExposureStep? Next(double error, int iso, double shutter, int aperture, bool allowIris, out string status)
    {
        foreach (var (axis, value, range) in new (ExposureAxis, double, int[])[]
                 { (ExposureAxis.Iso, iso, _iso), (ExposureAxis.Shutter, shutter, _shutter), (ExposureAxis.Aperture, aperture, _aperture) })
        {
            if (value < range[0] - .01 || value > range[^1] + .01)
            {
                status = "调整到设定范围";
                return new(axis, value < range[0] ? range[0] : range[^1]);
            }
        }
        status = "曝光稳定";
        if (Math.Abs(error) < .22) return null;
        bool dark = error > 0;
        var first = dark ? ExposureAxis.Shutter : ExposureAxis.Iso;
        foreach (var axis in new[] { first, dark ? ExposureAxis.Iso : ExposureAxis.Shutter, ExposureAxis.Aperture })
        {
            (double actual, int[] allowed) = axis switch
            {
                ExposureAxis.Iso => (iso, _iso), ExposureAxis.Shutter => (shutter, _shutter), _ => (aperture, _aperture)
            };
            bool higher = axis == ExposureAxis.Iso ? dark : !dark;
            int next = higher ? allowed.FirstOrDefault(v => v > actual + .01) : allowed.LastOrDefault(v => v < actual - .01);
            if (next == 0) continue;
            if (axis == ExposureAxis.Aperture && !allowIris) { status = "ISO、快门到限，等待光圈介入"; return null; }
            double step = Math.Abs(Math.Log2(next / actual)) * (axis == ExposureAxis.Aperture ? 2 : 1);
            // Avoid toggling between two discrete stops around the target.
            if (Math.Abs(error) < step / 2 + .12)
            {
                status = "接近目标，避免档位来回跳";
                // A finer shutter move may still help while the ISO is one stop apart.
                if (axis == ExposureAxis.Iso && axis == first && _shutter.Any(v => dark ? v < shutter : v > shutter)) continue;
                return null;
            }
            status = "跟随曝光";
            return new(axis, next);
        }
        status = dark ? "已到曝光边界：偏暗" : "已到曝光边界：偏亮";
        return null;
    }
}
