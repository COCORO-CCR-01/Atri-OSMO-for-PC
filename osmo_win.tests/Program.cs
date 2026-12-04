using System;
using OsmoWin;

static void Expect(string expected, byte[] actual)
{
    if (Convert.ToHexString(actual) != expected)
        throw new Exception($"Expected {expected}, got {Convert.ToHexString(actual)}");
}

Expect("87000000D8FF80", OsmoBus.GimbalSpeedPayload(135, -40));
Expect("00000000000080", OsmoBus.GimbalSpeedPayload(0, 0));
Expect("011E8000", OsmoBus.ShutterPayload(30));
Expect("01328000", OsmoBus.ShutterPayload(50));
Expect("01648000", OsmoBus.ShutterPayload(100));
Expect("01E88300", OsmoBus.ShutterPayload(1000));
Expect("01D08700", OsmoBus.ShutterPayload(2000));
try { OsmoBus.ShutterPayload(32768); throw new Exception("Out-of-range value accepted"); }
catch (ArgumentOutOfRangeException) { }
Expect("5511049202080000000811BFC62D0015EE", Duml.Build(2, 8, 8, 0x11, [0xbf, 0xc6, 0x2d, 0]));
if (PreviewGeometry.Fit(1600, 1000, 1280, 720) != (0d, 50d, 1600d, 900d) ||
    PreviewGeometry.Fit(1600, 720, 1280, 720) != (160d, 0d, 1280d, 720d))
    throw new Exception("Incorrect fitted preview coordinates");
if (PreviewGeometry.AimRate(12) != 0 || PreviewGeometry.AimRate(-200) != -32 ||
    PreviewGeometry.WrapYaw(181) != -179 || PreviewGeometry.WrapYaw(-181) != 179)
    throw new Exception("Incorrect gimbal joystick mapping");
if (!TrailPlan.TryCreate(1, 7, out var plan) || plan.Count != 9 || plan.Due(0) != 0 ||
    plan.Due(8) != 60 || plan.IntervalSeconds != 7.5 || TrailPlan.TryCreate(1, 61, out _))
    throw new Exception("Incorrect duration-based shooting plan");
if (CardInfo.Parse(Convert.FromHexString("000500000000000000000000000000000000")) is not
    { Inserted: true, State: 2, HasCapacity: false } ||
    CardInfo.Parse(Convert.FromHexString("00010080000000400000")) is not
    { Inserted: true, State: 0, HasCapacity: true, Total: 32768, Free: 16384 } ||
    CardInfo.Parse([0, 1]) != null)
    throw new Exception("Incorrect TF capacity response decoding");
var follow = new ExposureFollowPlan(100, 800, 60, 200, 170, 1600);
if (follow.Next(2, 400, 100, 280, false, out _) != new ExposureStep(ExposureAxis.Shutter, 80) ||
    follow.Next(2, 400, 60, 280, false, out _) != new ExposureStep(ExposureAxis.Iso, 800) ||
    follow.Next(2, 800, 60, 280, false, out _) != null ||
    follow.Next(2, 800, 60, 280, true, out _) != new ExposureStep(ExposureAxis.Aperture, 250) ||
    follow.Next(-2, 200, 200, 280, true, out _) != new ExposureStep(ExposureAxis.Iso, 100) ||
    follow.Next(-2, 100, 200, 280, true, out _) != new ExposureStep(ExposureAxis.Aperture, 320) ||
    follow.Next(0, 1600, 60, 280, false, out _) != new ExposureStep(ExposureAxis.Iso, 800) ||
    follow.Next(-2, 100, 200, 1600, true, out _) != null)
    throw new Exception("Incorrect exposure follow priority or bounds");
Console.WriteLine("Protocol, preview, timed capture, TF and exposure vectors passed");
