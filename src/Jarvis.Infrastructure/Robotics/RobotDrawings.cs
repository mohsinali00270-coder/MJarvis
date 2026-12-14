using System.Globalization;
using System.Net;
using System.Text;
using Jarvis.Infrastructure.Electronics;

namespace Jarvis.Infrastructure.Robotics;

/// <summary>
/// FR-RD6 drawings (top/side/front, kinematic diagram, exploded view), FR-PH2 free-body diagrams and FR-PH4 charts, as SVG.
/// Colours come from CSS variables so the same SVG follows the app theme inline and falls back to light colours as a file.
/// Series colours are the first slots of the validated categorical palette (blue, orange, aqua), in fixed order.
/// </summary>
public static class RobotDrawings
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string F(double v) => v.ToString("0.##", Inv);
    private static string E(string s) => WebUtility.HtmlEncode(s);

    private const string Style = """
        <style>
        .rd text{font:12px system-ui,sans-serif;fill:var(--text,#191919)}
        .rd .sub{fill:var(--muted,#666666);font-size:11px}
        .rd .ink{stroke:var(--text,#191919);fill:none;stroke-width:1.5}
        .rd .body{fill:var(--panel-2,#eef2f6);stroke:var(--text,#191919);stroke-width:1.5}
        .rd .wheel{fill:var(--muted,#666666);stroke:var(--text,#191919);stroke-width:1}
        .rd .dim{stroke:var(--muted,#666666);stroke-width:1;fill:none}
        .rd .grid{stroke:var(--border,#d5dde6);stroke-width:1}
        .rd .axis{stroke:var(--muted,#666666);stroke-width:1}
        .rd .s1{stroke:#257de0;fill:#257de0}.rd .s2{stroke:#f47230;fill:#f47230}.rd .s3{stroke:#00b894;fill:#00b894}
        .rd .line{fill:none;stroke-width:2;stroke-linejoin:round;stroke-linecap:round}
        .rd .bad{stroke:#dc3c3d;fill:#dc3c3d}.rd .limit{stroke:#dc3c3d;stroke-dasharray:5 4;stroke-width:1.5;fill:none}
        .rd .arrow{stroke-width:2;fill:none}
        .rd .ring{stroke:var(--panel,#ffffff);stroke-width:2}
        .rd .hit{fill:transparent;stroke:none}
        </style>
        """;

    private static StringBuilder Open(double w, double h, string title)
    {
        var sb = new StringBuilder();
        sb.Append($"""<svg xmlns="http://www.w3.org/2000/svg" class="rd" viewBox="0 0 {F(w)} {F(h)}" width="{F(w)}" height="{F(h)}" role="img" aria-label="{E(title)}">""");
        sb.Append(Style);
        sb.Append($"<title>{E(title)}</title>");
        return sb;
    }

    private static string Arrow(double x1, double y1, double x2, double y2, string cls, string? label = null, double lx = 0, double ly = 0)
    {
        var ang = Math.Atan2(y2 - y1, x2 - x1);
        var a1 = ang + Math.PI * 0.85; var a2 = ang - Math.PI * 0.85;
        var sb = new StringBuilder($"""<line x1="{F(x1)}" y1="{F(y1)}" x2="{F(x2)}" y2="{F(y2)}" class="arrow {cls}"/>""");
        sb.Append($"""<path d="M{F(x2)},{F(y2)} L{F(x2 + 9 * Math.Cos(a1))},{F(y2 + 9 * Math.Sin(a1))} M{F(x2)},{F(y2)} L{F(x2 + 9 * Math.Cos(a2))},{F(y2 + 9 * Math.Sin(a2))}" class="arrow {cls}"/>""");
        if (label is not null) sb.Append($"""<text x="{F(x2 + lx)}" y="{F(y2 + ly)}">{E(label)}</text>""");
        return sb.ToString();
    }

    private static string Dim(double x1, double y1, double x2, double y2, string label, bool vertical = false)
    {
        var sb = new StringBuilder($"""<line x1="{F(x1)}" y1="{F(y1)}" x2="{F(x2)}" y2="{F(y2)}" class="dim"/>""");
        if (vertical)
        {
            sb.Append($"""<line x1="{F(x1 - 4)}" y1="{F(y1)}" x2="{F(x1 + 4)}" y2="{F(y1)}" class="dim"/><line x1="{F(x2 - 4)}" y1="{F(y2)}" x2="{F(x2 + 4)}" y2="{F(y2)}" class="dim"/>""");
            sb.Append($"""<text x="{F(x1 + 6)}" y="{F((y1 + y2) / 2 + 4)}" class="sub">{E(label)}</text>""");
        }
        else
        {
            sb.Append($"""<line x1="{F(x1)}" y1="{F(y1 - 4)}" x2="{F(x1)}" y2="{F(y1 + 4)}" class="dim"/><line x1="{F(x2)}" y1="{F(y2 - 4)}" x2="{F(x2)}" y2="{F(y2 + 4)}" class="dim"/>""");
            sb.Append($"""<text x="{F((x1 + x2) / 2)}" y="{F(y1 - 6)}" text-anchor="middle" class="sub">{E(label)}</text>""");
        }
        return sb.ToString();
    }

    private static string Mm(double m) => $"{m * 1000:0} mm";

    // ---------- Orthographic views (FR-RD6) ----------

    /// <summary>Top, side and front views with the main dimensions, centre of gravity and wheel/arm layout.</summary>
    public static string Views(RobotSpec s)
    {
        const double W = 760, H = 300, pad = 30;
        var sb = Open(W, H, "Top, side and front views");
        var d = s.Drive;
        var wheelD = d?.WheelDiameterM ?? 0;
        var track = d?.TrackM ?? s.WidthM; var wb = d?.WheelbaseM ?? s.LengthM * 0.7;
        var armReach = s.HasArm ? Kinematics.Reach(s.Arm!).Max : 0;
        var spanX = Math.Max(s.LengthM + (s.Kind == "arm" ? 0 : armReach), Math.Max(s.WidthM + wheelD * 0.6, 0.05));
        var spanY = Math.Max(s.HeightM + wheelD / 2 + (s.HasArm ? (s.Arm!.BaseHeightM + 0.02) : 0), s.WidthM);
        var scale = Math.Min((W / 3 - 2 * pad) / Math.Max(spanX, track + wheelD), (H - 2 * pad - 30) / Math.Max(spanY, s.WidthM + 0.02));

        // Top view.
        double cx = W / 6, cy = H / 2;
        sb.Append($"""<text x="{F(cx)}" y="18" text-anchor="middle">Top</text>""");
        if (s.Kind != "arm")
        {
            sb.Append($"""<rect x="{F(cx - s.LengthM / 2 * scale)}" y="{F(cy - s.WidthM / 2 * scale)}" width="{F(s.LengthM * scale)}" height="{F(s.WidthM * scale)}" rx="3" class="body"/>""");
            if (d is not null)
                foreach (var (wx, wy) in WheelPositions(s))
                    sb.Append($"""<rect x="{F(cx + wx * scale - wheelD / 2 * scale)}" y="{F(cy + wy * scale - 0.012 * scale)}" width="{F(wheelD * scale)}" height="{F(Math.Max(3, 0.024 * scale))}" rx="2" class="wheel"/>""");
            if (d is not null && d.Wheels == 2 && s.Kind != "self-balancing")
                sb.Append($"""<circle cx="{F(cx + wb / 2 * scale)}" cy="{F(cy)}" r="{F(Math.Max(3, 0.008 * scale))}" class="wheel"><title>caster</title></circle>""");
            sb.Append(Dim(cx - s.LengthM / 2 * scale, cy - s.WidthM / 2 * scale - 14, cx + s.LengthM / 2 * scale, cy - s.WidthM / 2 * scale - 14, $"L {Mm(s.LengthM)}"));
            sb.Append(Dim(cx + s.LengthM / 2 * scale + 12, cy - track / 2 * scale, cx + s.LengthM / 2 * scale + 12, cy + track / 2 * scale, $"track {Mm(track)}", true));
            sb.Append(Arrow(cx - 10, cy, cx + 18, cy, "s1"));
            sb.Append($"""<text x="{F(cx)}" y="{F(cy + s.WidthM / 2 * scale + 18)}" text-anchor="middle" class="sub">front →</text>""");
        }
        else
        {
            var rb = s.Arm!.BaseRadiusM ?? 0.06;
            sb.Append($"""<circle cx="{F(cx)}" cy="{F(cy)}" r="{F(rb * scale)}" class="body"/>""");
            sb.Append($"""<circle cx="{F(cx)}" cy="{F(cy)}" r="{F(armReach * scale)}" class="dim" stroke-dasharray="4 4"/>""");
            sb.Append($"""<text x="{F(cx)}" y="{F(cy - armReach * scale - 4)}" text-anchor="middle" class="sub">reach {Mm(armReach)}</text>""");
        }

        // Side view.
        cx = W / 2; var ground = H - pad - 20;
        sb.Append($"""<text x="{F(cx)}" y="18" text-anchor="middle">Side</text>""");
        sb.Append($"""<line x1="{F(cx - W / 6 + 10)}" y1="{F(ground)}" x2="{F(cx + W / 6 - 10)}" y2="{F(ground)}" class="ink"/>""");
        var bodyBottom = ground - Math.Max(0, wheelD / 2 - 0.01) * scale;
        double armBaseX = cx, armBaseY = ground;
        if (s.Kind != "arm")
        {
            sb.Append($"""<rect x="{F(cx - s.LengthM / 2 * scale)}" y="{F(bodyBottom - s.HeightM * scale)}" width="{F(s.LengthM * scale)}" height="{F(s.HeightM * scale)}" rx="3" class="body"/>""");
            if (d is not null)
                foreach (var wx in WheelPositions(s).Select(p => p.X).Distinct())
                    sb.Append($"""<circle cx="{F(cx + wx * scale)}" cy="{F(ground - wheelD / 2 * scale)}" r="{F(wheelD / 2 * scale)}" class="wheel"/>""");
            sb.Append(Dim(cx - s.LengthM / 2 * scale - 12, ground, cx - s.LengthM / 2 * scale - 12, bodyBottom - s.HeightM * scale, $"H {Mm(s.HeightM + Math.Max(0, wheelD / 2 - 0.01))}", true));
            if (d is not null) sb.Append(Dim(cx - wb / 2 * scale, ground + 14, cx + wb / 2 * scale, ground + 14, $"wheelbase {Mm(wb)}"));
            armBaseX = cx + s.LengthM / 4 * scale; armBaseY = bodyBottom - s.HeightM * scale;
        }
        else
        {
            var rb = s.Arm!.BaseRadiusM ?? 0.06;
            sb.Append($"""<rect x="{F(cx - rb * scale)}" y="{F(ground - s.Arm.BaseHeightM * scale)}" width="{F(2 * rb * scale)}" height="{F(s.Arm.BaseHeightM * scale)}" rx="3" class="body"/>""");
            armBaseY = ground;
        }
        var cogY = ground - s.CogM * scale;
        sb.Append($"""<circle cx="{F(cx)}" cy="{F(cogY)}" r="6" class="s2 ring"><title>Centre of gravity {Mm(s.CogM)} above the ground</title></circle>""");
        sb.Append($"""<text x="{F(cx + 9)}" y="{F(cogY - 6)}" class="sub">CoG {Mm(s.CogM)}</text>""");
        if (s.HasArm)
        {
            var pts = Kinematics.Forward(s.Arm!, s.Arm!.Links.Select(l => l.Axis == "pitch" ? Math.Clamp(30.0, l.MinDeg, l.MaxDeg) : 0).ToArray());
            var path = new StringBuilder();
            var ox = armBaseX; var oy = armBaseY - (s.Kind == "arm" ? 0 : 0);
            var baseZ = s.Kind == "arm" ? 0 : s.Arm!.BaseHeightM;
            foreach (var (p, i) in pts.Select((p, i) => (p, i)))
            {
                var x = ox + Math.Sqrt(p.X * p.X + p.Y * p.Y) * scale; var y = oy - (p.Z - baseZ) * scale;
                path.Append(i == 0 ? $"M{F(x)},{F(y)}" : $" L{F(x)},{F(y)}");
                sb.Append($"""<circle cx="{F(x)}" cy="{F(y)}" r="4" class="s1 ring"/>""");
            }
            sb.Append($"""<path d="{path}" class="line s1"/>""");
        }

        // Front view.
        cx = 5 * W / 6;
        sb.Append($"""<text x="{F(cx)}" y="18" text-anchor="middle">Front</text>""");
        sb.Append($"""<line x1="{F(cx - W / 6 + 10)}" y1="{F(ground)}" x2="{F(cx + W / 6 - 10)}" y2="{F(ground)}" class="ink"/>""");
        if (s.Kind != "arm")
        {
            sb.Append($"""<rect x="{F(cx - s.WidthM / 2 * scale)}" y="{F(bodyBottom - s.HeightM * scale)}" width="{F(s.WidthM * scale)}" height="{F(s.HeightM * scale)}" rx="3" class="body"/>""");
            if (d is not null)
                foreach (var side in new[] { -1, 1 })
                    sb.Append($"""<rect x="{F(cx + side * track / 2 * scale - 0.012 * scale)}" y="{F(ground - wheelD * scale)}" width="{F(Math.Max(3, 0.024 * scale))}" height="{F(wheelD * scale)}" rx="2" class="wheel"/>""");
            sb.Append($"""<circle cx="{F(cx)}" cy="{F(cogY)}" r="6" class="s2 ring"/>""");
            var tip = Math.Atan(track / 2 / s.CogM) * 180 / Math.PI;
            sb.Append($"""<line x1="{F(cx)}" y1="{F(cogY)}" x2="{F(cx + track / 2 * scale)}" y2="{F(ground)}" class="dim" stroke-dasharray="3 3"/>""");
            sb.Append($"""<text x="{F(cx + track / 2 * scale + 4)}" y="{F(ground - 6)}" class="sub">tips at {tip:0}°</text>""");
            sb.Append(Dim(cx - s.WidthM / 2 * scale, bodyBottom - s.HeightM * scale - 12, cx + s.WidthM / 2 * scale, bodyBottom - s.HeightM * scale - 12, $"W {Mm(s.WidthM)}"));
        }
        sb.Append($"""<text x="{F(W / 2)}" y="{F(H - 6)}" text-anchor="middle" class="sub">scale 1:{1 / scale * 1000:0} at this size · dimensions in mm</text>""");
        sb.Append("</svg>");
        return sb.ToString();
    }

    public static List<(double X, double Y)> WheelPositions(RobotSpec s)
    {
        var d = s.Drive;
        if (d is null) return [];
        var track = d.TrackM ?? s.WidthM; var wb = d.WheelbaseM ?? s.LengthM * 0.7;
        if (d.Wheels <= 2) return [(s.Kind == "self-balancing" ? 0 : -wb / 2 * 0.2, -track / 2), (s.Kind == "self-balancing" ? 0 : -wb / 2 * 0.2, track / 2)];
        var perSide = Math.Max(2, d.Wheels / 2);
        var list = new List<(double, double)>();
        for (var i = 0; i < perSide; i++)
        {
            var x = -wb / 2 + wb * i / (perSide - 1);
            list.Add((x, -track / 2)); list.Add((x, track / 2));
        }
        return list;
    }

    /// <summary>Kinematic diagram of the arm: joints, links, axes and the DH lengths.</summary>
    public static string ArmDiagram(ArmSpec arm)
    {
        const double W = 520, H = 320;
        var sb = Open(W, H, "Arm kinematic diagram");
        var (_, reach) = Kinematics.Reach(arm);
        var scale = (W - 140) / Math.Max(0.05, reach);
        double bx = 60, by = H - 50;
        sb.Append($"""<line x1="20" y1="{F(by)}" x2="{F(W - 20)}" y2="{F(by)}" class="ink"/>""");
        sb.Append($"""<rect x="{F(bx - 22)}" y="{F(by - arm.BaseHeightM * scale)}" width="44" height="{F(arm.BaseHeightM * scale)}" class="body"/>""");
        var angles = arm.Links.Select(l => l.Axis == "pitch" ? Math.Clamp(l == arm.Links.FirstOrDefault(x => x.Axis == "pitch") ? 35.0 : -25.0, l.MinDeg, l.MaxDeg) : 0).ToArray();
        var pts = Kinematics.Forward(arm, angles);
        double X(Kinematics.Point3 p) => bx + Math.Sqrt(p.X * p.X + p.Y * p.Y) * scale;
        double Y(Kinematics.Point3 p) => by - p.Z * scale;
        var off = Kinematics.HasYawBase(arm) ? 1 : 0;
        if (off == 1) sb.Append($"""<text x="{F(bx + 26)}" y="{F(by - 8)}" class="sub">J1 yaw ↻</text>""");
        for (var i = 0; i < pts.Count - 1; i++)
        {
            var l = arm.Links[i + off];
            sb.Append($"""<line x1="{F(X(pts[i]))}" y1="{F(Y(pts[i]))}" x2="{F(X(pts[i + 1]))}" y2="{F(Y(pts[i + 1]))}" class="line s1" stroke-width="4"/>""");
            var mx = (X(pts[i]) + X(pts[i + 1])) / 2; var my = (Y(pts[i]) + Y(pts[i + 1])) / 2;
            sb.Append($"""<text x="{F(mx + 6)}" y="{F(my - 8)}" class="sub">{E(l.Name.Length > 0 ? l.Name : $"link {i + 1 + off}")} {Mm(l.LengthM)}</text>""");
        }
        for (var i = 0; i < pts.Count - 1; i++)
        {
            var l = arm.Links[i + off];
            sb.Append($"""<circle cx="{F(X(pts[i]))}" cy="{F(Y(pts[i]))}" r="8" class="s2 ring"><title>J{i + 1 + off}: {E(l.Axis)} {l.MinDeg:0}° to {l.MaxDeg:0}°{(l.Joint is { } j ? ", " + E(j.Name) : "")}</title></circle>""");
            sb.Append($"""<text x="{F(X(pts[i]) - 10)}" y="{F(Y(pts[i]) + 22)}" class="sub">J{i + 1 + off}</text>""");
        }
        var tip = pts[^1];
        sb.Append($"""<path d="M{F(X(tip))},{F(Y(tip) - 10)} l10,-6 M{F(X(tip))},{F(Y(tip) + 10)} l10,6 M{F(X(tip))},{F(Y(tip) - 10)} L{F(X(tip))},{F(Y(tip) + 10)}" class="ink"/>""");
        sb.Append($"""<text x="{F(X(tip) + 14)}" y="{F(Y(tip) + 4)}" class="sub">{E(arm.Gripper)} gripper</text>""");
        sb.Append($"""<text x="{F(W / 2)}" y="{F(H - 10)}" text-anchor="middle" class="sub">{arm.Links.Count} DOF · reach {Mm(reach)} · pose shown: shoulder 35°, elbow −25°</text>""");
        sb.Append("</svg>");
        return sb.ToString();
    }

    /// <summary>Exploded view: the build layers from the ground up, with what goes on each.</summary>
    public static string Exploded(RobotSpec s)
    {
        var layers = new List<(string Name, string Detail)>();
        if (s.Drive is { } d) layers.Add(("Drive", $"{d.DrivenWheels}× {d.Motor?.Name ?? "motor"}, {d.Wheels} wheels Ø{d.WheelDiameterM * 1000:0} mm" + (d.GearRatio != 1 ? $", {d.GearRatio:0.##}:1 gearing" : "")));
        var plates = s.Masses.Where(m => m.Name.Contains("chassis", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("frame", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("plate", StringComparison.OrdinalIgnoreCase)).Select(m => m.Name).ToList();
        layers.Add(("Chassis plate", plates.Count > 0 ? string.Join(", ", plates) : "base plate"));
        if (s.Battery is { } b) layers.Add(("Battery bay (lowest)", $"{b.Name}, strapped"));
        layers.Add(("Electronics deck", "controller, motor driver, regulator, fuse, switch"));
        if (s.HasArm) layers.Add(("Arm", string.Join(" → ", s.Arm!.Links.Select(l => $"{(l.Name.Length > 0 ? l.Name : "link")} ({l.Joint?.Name ?? "joint"})")) + $" → {s.Arm.Gripper} gripper"));
        if (s.Rotors is { } r) layers.Add(("Rotors", $"{r.Count}× motor + {r.PropDiameterM / 0.0254:0}\" prop"));
        layers.Add(("Sensors and cover", "sensors at the front, cover with access to the switch and charge port"));
        var h = 60 + layers.Count * 58;
        var sb = Open(560, h, "Exploded view");
        var y = h - 40.0;
        for (var i = 0; i < layers.Count; i++)
        {
            var x = 40 + i * 14;
            sb.Append($"""<rect x="{F(x)}" y="{F(y - 30)}" width="220" height="30" rx="4" class="body"/>""");
            sb.Append($"""<text x="{F(x + 10)}" y="{F(y - 11)}">{E(layers[i].Name)}</text>""");
            sb.Append($"""<text x="{F(x + 232)}" y="{F(y - 11)}" class="sub">{E(Trim(layers[i].Detail, 48))}</text>""");
            if (i > 0) sb.Append($"""<line x1="{F(x + 110)}" y1="{F(y)}" x2="{F(x + 110)}" y2="{F(y + 28)}" class="dim" stroke-dasharray="3 3"/>""");
            y -= 58;
        }
        sb.Append($"""<text x="20" y="20" class="sub">Assembly order: bottom to top</text>""");
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    // ---------- Free-body diagrams (FR-PH2) ----------

    /// <summary>Mobile robot on the design slope: weight, normal force, drive thrust and rolling resistance with values.</summary>
    public static string SlopeFbd(RobotSpec s)
    {
        const double W = 520, H = 320;
        var sb = Open(W, H, "Free-body diagram on the slope");
        var theta = s.Terrain.SlopeDeg * Math.PI / 180;
        var m = s.TotalKg; const double g = RobotPhysics.G;
        var wN = m * g; var n = wN * Math.Cos(theta); var fs = wN * Math.Sin(theta); var fr = s.Terrain.Crr * n; var fd = fs + fr + m * s.Targets.AccelMps2;
        double ox = 70, oy = H - 50, len = 380;
        var ex = ox + len * Math.Cos(theta); var ey = oy - len * Math.Sin(theta);
        sb.Append($"""<path d="M{F(ox)},{F(oy)} L{F(ex)},{F(ey)} L{F(ex)},{F(oy)} Z" class="body"/>""");
        sb.Append($"""<text x="{F(ox + 46)}" y="{F(oy - 6)}" class="sub">{s.Terrain.SlopeDeg:0.#}°</text>""");
        // Robot body as a rotated rectangle sitting on the slope, half-way up.
        double bw = 120, bh = 50;
        var px = ox + len * 0.5 * Math.Cos(theta); var py = oy - len * 0.5 * Math.Sin(theta);
        var deg = -s.Terrain.SlopeDeg;
        sb.Append($"""<g transform="translate({F(px)},{F(py)}) rotate({F(deg)})"><rect x="{F(-bw / 2)}" y="{F(-bh)}" width="{F(bw)}" height="{F(bh)}" rx="4" class="body"/></g>""");
        var cx = px - bh / 2 * Math.Sin(theta); var cy = py - bh / 2 * Math.Cos(theta);
        sb.Append($"""<circle cx="{F(cx)}" cy="{F(cy)}" r="5" class="s2 ring"/>""");
        var scale = 90 / Math.Max(wN, 1e-9);
        sb.Append(Arrow(cx, cy, cx, cy + wN * scale, "s2", $"W = {wN:0.#} N", 6, 0));
        sb.Append(Arrow(px, py, px - n * scale * Math.Sin(theta), py - n * scale * Math.Cos(theta), "s3", $"N = {n:0.#} N", -40, -8));
        var ux = Math.Cos(theta); var uy = -Math.Sin(theta);
        sb.Append(Arrow(px + 40 * ux, py + 40 * uy, px + (40 + fd * scale) * ux, py + (40 + fd * scale) * uy, "s1", $"F drive = {fd:0.#} N", 6, -6));
        sb.Append(Arrow(px - 40 * ux, py - 40 * uy, px - (40 + Math.Max(fr * scale, 12)) * ux, py - (40 + Math.Max(fr * scale, 12)) * uy, "bad", $"F roll = {fr:0.##} N", -70, 16));
        sb.Append($"""<text x="16" y="20">Load case: {E(s.Kind)} climbing {s.Terrain.SlopeDeg:0.#}° while accelerating at {s.Targets.AccelMps2:0.##} m/s²</text>""");
        sb.Append($"""<text x="16" y="38" class="sub">m = {m:0.###} kg · slope force m·g·sin θ = {fs:0.#} N · Crr = {s.Terrain.Crr:0.###} · grip limit μ·N = {s.Terrain.Mu * n:0.#} N</text>""");
        sb.Append("</svg>");
        return sb.ToString();
    }

    /// <summary>The arm held horizontal: link and payload weights and the reaction torques at each joint.</summary>
    public static string ArmFbd(RobotSpec s)
    {
        var arm = s.Arm!;
        const double W = 560, H = 260;
        var sb = Open(W, H, "Free-body diagram of the extended arm");
        var payload = s.Targets.PayloadKg ?? s.PayloadKg;
        var torques = Kinematics.GravityTorques(arm, Kinematics.Extended(arm), payload);
        var planar = arm.Links.Skip(Kinematics.HasYawBase(arm) ? 1 : 0).ToList();
        var reach = planar.Sum(l => l.LengthM);
        var scale = (W - 140) / Math.Max(0.05, reach);
        double x = 60, y = 120;
        sb.Append($"""<rect x="{F(x - 30)}" y="{F(y - 10)}" width="30" height="120" class="body"/>""");
        for (var i = 0; i < planar.Count; i++)
        {
            var l = planar[i];
            var x2 = x + l.LengthM * scale;
            sb.Append($"""<line x1="{F(x)}" y1="{F(y)}" x2="{F(x2)}" y2="{F(y)}" class="line s1" stroke-width="5"/>""");
            sb.Append($"""<circle cx="{F(x)}" cy="{F(y)}" r="8" class="s2 ring"><title>Joint {i + 1}: {torques[i]:0.###} N·m</title></circle>""");
            sb.Append($"""<path d="M{F(x - 16)},{F(y + 4)} A16,16 0 1,1 {F(x + 4)},{F(y - 16)}" class="arrow s2"/>""");
            sb.Append($"""<text x="{F(x - 24)}" y="{F(y - 22)}" class="sub">τ{i + 1} = {torques[i]:0.###} N·m</text>""");
            var mg = l.MassKg * RobotPhysics.G;
            sb.Append(Arrow((x + x2) / 2, y + 6, (x + x2) / 2, y + 6 + 25 + mg * 6, "s3", $"{mg:0.##} N", 4, 4));
            x = x2;
        }
        var tipW = (arm.GripperKg + payload) * RobotPhysics.G;
        sb.Append(Arrow(x, y + 6, x, y + 6 + 25 + tipW * 6, "s2", $"gripper + payload {tipW:0.##} N", -60, 16));
        sb.Append($"""<text x="16" y="20">Worst case: arm horizontal with {payload * 1000:0} g payload; τ = Σ m·g·d for everything beyond each joint</text>""");
        sb.Append("</svg>");
        return sb.ToString();
    }

    // ---------- Charts (FR-PH4) ----------

    public sealed record Series(string Name, IReadOnlyList<(double X, double Y)> Points, string Cls = "s1");
    public sealed record Marker(double X, double Y, string Label, string Cls = "s2");

    /// <summary>A small line chart with one y axis, recessive grid, direct labels for ≤ 4 series, a legend for ≥ 2, and per-point hover titles.</summary>
    public static string LineChart(string title, string xLabel, string yLabel, IReadOnlyList<Series> series, IReadOnlyList<Marker>? markers = null, double? limitY = null, string? limitLabel = null, string xUnit = "", string yUnit = "")
    {
        const double W = 520, H = 280, L = 56, R = 18, T = 34, B = 44;
        var sb = Open(W, H, title);
        var all = series.SelectMany(s => s.Points).Concat(markers?.Select(m => (m.X, m.Y)) ?? []).ToList();
        if (all.Count == 0) { sb.Append("</svg>"); return sb.ToString(); }
        double x0 = all.Min(p => p.X), x1 = all.Max(p => p.X);
        double y0 = Math.Min(0, all.Min(p => p.Y)), y1 = Math.Max(all.Max(p => p.Y), limitY ?? double.MinValue);
        if (x1 - x0 < 1e-12) x1 = x0 + 1;
        if (y1 - y0 < 1e-12) y1 = y0 + 1;
        y1 = Nice(y1 * 1.08);
        double Px(double v) => L + (v - x0) / (x1 - x0) * (W - L - R);
        double Py(double v) => H - B - (v - y0) / (y1 - y0) * (H - T - B);
        sb.Append($"""<text x="{F(L)}" y="18">{E(title)}</text>""");
        for (var i = 0; i <= 4; i++)
        {
            var yv = y0 + (y1 - y0) * i / 4; var gy = Py(yv);
            sb.Append($"""<line x1="{F(L)}" y1="{F(gy)}" x2="{F(W - R)}" y2="{F(gy)}" class="grid"/>""");
            sb.Append($"""<text x="{F(L - 6)}" y="{F(gy + 4)}" text-anchor="end" class="sub">{Tick(yv)}</text>""");
            var xv = x0 + (x1 - x0) * i / 4;
            sb.Append($"""<text x="{F(Px(xv))}" y="{F(H - B + 16)}" text-anchor="middle" class="sub">{Tick(xv)}</text>""");
        }
        sb.Append($"""<line x1="{F(L)}" y1="{F(H - B)}" x2="{F(W - R)}" y2="{F(H - B)}" class="axis"/>""");
        sb.Append($"""<text x="{F((L + W - R) / 2)}" y="{F(H - 8)}" text-anchor="middle" class="sub">{E(xLabel)}</text>""");
        sb.Append($"""<text x="14" y="{F((T + H - B) / 2)}" text-anchor="middle" class="sub" transform="rotate(-90 14 {F((T + H - B) / 2)})">{E(yLabel)}</text>""");
        if (limitY is { } ly && ly >= y0 && ly <= y1)
        {
            sb.Append($"""<line x1="{F(L)}" y1="{F(Py(ly))}" x2="{F(W - R)}" y2="{F(Py(ly))}" class="limit"/>""");
            if (limitLabel is not null) sb.Append($"""<text x="{F(W - R - 4)}" y="{F(Py(ly) - 5)}" text-anchor="end" class="sub">{E(limitLabel)}</text>""");
        }
        foreach (var s in series)
        {
            if (s.Points.Count == 0) continue;
            var d = string.Join(" ", s.Points.Select((p, i) => $"{(i == 0 ? "M" : "L")}{F(Px(p.X))},{F(Py(p.Y))}"));
            sb.Append($"""<path d="{d}" class="line {s.Cls}"/>""");
            // Hover targets bigger than the line: every few points, with the exact values.
            var step = Math.Max(1, s.Points.Count / 24);
            for (var i = 0; i < s.Points.Count; i += step)
                sb.Append($"""<circle cx="{F(Px(s.Points[i].X))}" cy="{F(Py(s.Points[i].Y))}" r="9" class="hit"><title>{E(s.Name)}: {Tick(s.Points[i].X)} {E(xUnit)} → {Tick(s.Points[i].Y)} {E(yUnit)}</title></circle>""");
            if (series.Count <= 4)
            {
                var last = s.Points[^1];
                sb.Append($"""<text x="{F(Math.Min(Px(last.X) - 4, W - R - 4))}" y="{F(Py(last.Y) - 8)}" text-anchor="end" class="sub">{E(s.Name)}</text>""");
            }
        }
        foreach (var m in markers ?? [])
        {
            sb.Append($"""<circle cx="{F(Px(m.X))}" cy="{F(Py(m.Y))}" r="5" class="{m.Cls} ring"/>""");
            sb.Append($"""<circle cx="{F(Px(m.X))}" cy="{F(Py(m.Y))}" r="10" class="hit"><title>{E(m.Label)}: {Tick(m.X)} {E(xUnit)}, {Tick(m.Y)} {E(yUnit)}</title></circle>""");
            sb.Append($"""<text x="{F(Px(m.X) + 8)}" y="{F(Py(m.Y) - 8)}">{E(m.Label)}</text>""");
        }
        if (series.Count >= 2)
        {
            var lx = L + 8.0;
            foreach (var s in series)
            {
                sb.Append($"""<line x1="{F(lx)}" y1="{F(T + 6)}" x2="{F(lx + 16)}" y2="{F(T + 6)}" class="line {s.Cls}"/><text x="{F(lx + 20)}" y="{F(T + 10)}" class="sub">{E(s.Name)}</text>""");
                lx += 30 + s.Name.Length * 6.5;
            }
        }
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static double Nice(double v)
    {
        if (v <= 0) return 1;
        var e = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (var m in new[] { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 }) if (m * e >= v) return m * e;
        return 10 * e;
    }

    private static string Tick(double v) => Math.Abs(v) >= 100 ? v.ToString("0", Inv) : Math.Abs(v) >= 10 ? v.ToString("0.#", Inv) : Math.Abs(v) >= 1 ? v.ToString("0.##", Inv) : v.ToString("0.###", Inv);

    /// <summary>Motor torque–speed line (at the wheel) with the cruise and climb operating points.</summary>
    public static string? TorqueSpeedChart(RobotSpec s)
    {
        if (s.Drive is not { Motor: { } m } d) return null;
        var k = Math.Min(1, (s.Battery?.VoltageV ?? m.VoltageV) / m.VoltageV);
        var ts = m.StallTorqueNm * k * d.GearRatio * d.Efficiency; var rpm0 = m.FreeRpm * k / d.GearRatio;
        var line = new List<(double, double)> { (0, ts), (rpm0, 0) };
        var r = d.WheelDiameterM / 2; var mass = s.TotalKg; var th = s.Terrain.SlopeDeg * Math.PI / 180;
        var tflat = s.Terrain.Crr * mass * RobotPhysics.G * r / d.DrivenWheels;
        var tclimb = (s.Terrain.Crr * Math.Cos(th) + Math.Sin(th)) * mass * RobotPhysics.G * r / d.DrivenWheels;
        double Rpm(double t) => Math.Max(0, rpm0 * (1 - t / ts));
        var markers = new List<Marker> { new(Rpm(tflat), tflat, "cruise", "s1") };
        if (tclimb < ts) markers.Add(new(Rpm(tclimb), tclimb, $"{s.Terrain.SlopeDeg:0}° climb", "s2"));
        return LineChart($"Torque–speed at each wheel ({m.Name})", "Wheel speed (rpm)", "Torque (N·m)", [new Series("motor", line)], markers,
            m.Rated * k * d.GearRatio * d.Efficiency, "continuous limit", "rpm", "N·m");
    }

    /// <summary>Run time against battery capacity at the current average power, with the target.</summary>
    public static string? RunTimeChart(RobotSpec s, RobotAnalysis a)
    {
        if (s.Battery is not { } b) return null;
        var p = a.Power.Values.Sum();
        if (p <= 0) return null;
        var pts = Enumerable.Range(1, 20).Select(i => b.CapacityAh * i / 10).Select(ah => (ah * 1000, b.VoltageV * ah * b.UsableFraction / p * 60)).ToList();
        return LineChart($"Run time vs battery capacity ({b.VoltageV:0.#} V, {p:0.#} W average)", "Capacity (mAh)", "Run time (min)", [new Series("run time", pts)],
            [new Marker(b.CapacityAh * 1000, b.VoltageV * b.CapacityAh * b.UsableFraction / p * 60, "this battery")], s.Targets.RunTimeMin, "target", "mAh", "min");
    }

    /// <summary>Holding torque of each pitch joint as the shoulder sweeps from horizontal to vertical (others straight).</summary>
    public static string? JointTorqueChart(RobotSpec s)
    {
        if (!s.HasArm) return null;
        var arm = s.Arm!;
        var off = Kinematics.HasYawBase(arm) ? 1 : 0;
        var pitchIdx = arm.Links.Select((l, i) => (l, i)).Where(x => x.i >= off && x.l.Axis == "pitch").Select(x => x.i).Take(3).ToList();
        if (pitchIdx.Count == 0) return null;
        var payload = s.Targets.PayloadKg ?? s.PayloadKg;
        var shoulder = pitchIdx[0];
        var lo = Math.Max(arm.Links[shoulder].MinDeg, -90); var hi = Math.Min(arm.Links[shoulder].MaxDeg, 90);
        string[] cls = ["s1", "s2", "s3"];
        var series = pitchIdx.Select((idx, k) =>
        {
            var pts = new List<(double, double)>();
            for (var a = lo; a <= hi + 1e-9; a += (hi - lo) / 36)
            {
                var q = new double[arm.Links.Count]; q[shoulder] = a;
                pts.Add((a, Kinematics.GravityTorques(arm, q, payload)[idx - off]));
            }
            var l = arm.Links[idx];
            return new Series(l.Name.Length > 0 ? l.Name : $"joint {idx + 1}", pts, cls[k]);
        }).ToList();
        var lim = arm.Links[shoulder].Joint is { } j ? j.Rated * arm.Links[shoulder].GearRatio / s.SafetyFactor : (double?)null;
        return LineChart($"Joint torque across the shoulder's range ({payload * 1000:0} g payload)", "Shoulder angle (°)", "Holding torque (N·m)", series, null, lim, lim is null ? null : "shoulder limit ÷ SF", "°", "N·m");
    }

    /// <summary>Tipping margin (remaining angle before tipping, in %) against the slope.</summary>
    public static string? StabilityChart(RobotSpec s)
    {
        if (!s.IsWheeled || s.Kind == "self-balancing") return null;
        var track = s.Drive?.TrackM ?? s.WidthM; var wb = s.Drive?.WheelbaseM ?? s.LengthM * 0.7;
        var tip = Math.Min(Math.Atan(track / 2 / s.CogM), Math.Atan(wb / 2 / s.CogM)) * 180 / Math.PI;
        var pts = Enumerable.Range(0, 31).Select(i => tip * i / 30).Select(sl => (sl, (Math.Tan(tip * Math.PI / 180) / Math.Max(1e-6, Math.Tan(sl * Math.PI / 180)) - 1) * 100)).Where(p => p.Item2 < 400).ToList();
        return LineChart("Stability margin vs slope", "Slope (°)", "Margin before tipping (%)", [new Series("margin", pts)],
            [new Marker(s.Terrain.SlopeDeg, (Math.Tan(tip * Math.PI / 180) / Math.Max(1e-6, Math.Tan(s.Terrain.SlopeDeg * Math.PI / 180)) - 1) * 100, "design slope")], (s.SafetyFactor - 1) * 100, $"SF {s.SafetyFactor:0.#}", "°", "%");
    }

    /// <summary>Speed over time for a simulation run.</summary>
    public static string SimChart(SimRun run)
    {
        var pts = run.Trace.Select(t => (t.T, t.V)).ToList();
        return LineChart($"Simulated speed — {run.Scenario}", "Time (s)", "Speed (m/s)", [new Series("speed", pts)], null, null, null, "s", "m/s");
    }
}
