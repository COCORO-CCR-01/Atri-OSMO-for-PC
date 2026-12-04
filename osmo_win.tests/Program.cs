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
if (TrailPlan.OutputSeconds(600, 20, 30) != 30 || TrailPlan.OutputSeconds(120, 5, 24) != 24 ||
    TrailPlan.OutputSeconds(.01, 100, 30) != 1.0 / 30)
    throw new Exception("Incorrect time compression");
if (plan.Position(0) != 0 || plan.Position(8) != 1 || plan.Position(12) != .5 || plan.Position(16) != 0 ||
    !TrailPlan.TryCreate(int.MaxValue, 5, out var longPlan) || longPlan.DurationSeconds != 128849018820L)
    throw new Exception("Incorrect unlimited ping-pong or long duration");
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
Expect("4A00110003000000000001000000FFFF00", AlbumWire.ListRequest(3));
Expect("4A201A00060000000000998601000100000000000000FFFFFFFF", AlbumWire.OriginalRequest(6, 99993));
var list = new byte[31]; list[0] = 1; list[4] = 31;
System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(12), 2656930);
System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(16), 99993);
var entries = AlbumWire.ParseList(list);
if (entries.Count != 1 || entries[0] is not { Index: 99993, Size: 2656930, Type: 0 }) throw new Exception("Album list decoding failed");
var inner = AlbumWire.Request(0, 1, 3, list);
inner[3] |= 0x10;
var wire = Duml.Build(1, 2, 0, 0x27, inner);
var wrapped = new byte[wire.Length + 12];
wrapped[2] = 1; wrapped[3] = 255; wrapped[4] = (byte)wrapped.Length;
wrapped[8] = 0x4c; wrapped[9] = 0x10; wire.CopyTo(wrapped, 12);
var decoder = new AlbumWire.Decoder();
foreach (var unused in decoder.Feed([8, 8, .. wrapped[..9]], 11)) throw new Exception("Accepted partial album packet");
int received = 0;
foreach (var chunk in decoder.Feed(wrapped[9..], wrapped.Length - 9))
{
    if (chunk is not { Kind: 0, Type: 1, Session: 3, Sequence: 0, Last: true }) throw new Exception("Album packet decoding failed");
    Expect(Convert.ToHexString(list), chunk.Bytes);
    received++;
}
if (received != 1) throw new Exception("Missing album packet");
Console.WriteLine("Protocol, preview, timed capture, TF, exposure and album vectors passed");
