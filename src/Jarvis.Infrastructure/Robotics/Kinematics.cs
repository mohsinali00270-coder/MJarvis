using System.Text;

namespace Jarvis.Infrastructure.Robotics;

/// <summary>
/// Section 9.13 robotic arms: DH parameters, forward and inverse kinematics, Jacobian and singularities for a serial arm
/// with an optional yaw base and a chain of pitch joints (the usual hobby arm, SCARA-like arms use yaw-only chains).
/// Angles are radians internally; the public API uses degrees where people read them.
/// </summary>
public static class Kinematics
{
    public sealed record DhRow(int Joint, string Name, double ThetaDeg, double DM, double AM, double AlphaDeg);
    public sealed record Point3(double X, double Y, double Z)
    {
        public double Distance(Point3 o) => Math.Sqrt((X - o.X) * (X - o.X) + (Y - o.Y) * (Y - o.Y) + (Z - o.Z) * (Z - o.Z));
        public override string ToString() => $"({X * 1000:0.#}, {Y * 1000:0.#}, {Z * 1000:0.#}) mm";
    }

    /// <summary>Standard DH table: a yaw base (α = 90°) then pitch links in one plane (α = 0).</summary>
    public static List<DhRow> Dh(ArmSpec arm)
    {
        var rows = new List<DhRow>();
        var i = 1;
        var yawFirst = arm.Links.Count > 0 && arm.Links[0].Axis == "yaw";
        if (yawFirst) rows.Add(new DhRow(i++, arm.Links[0].Name, 0, arm.BaseHeightM + arm.Links[0].LengthM, 0, 90));
        foreach (var l in arm.Links.Skip(yawFirst ? 1 : 0))
            rows.Add(new DhRow(i++, l.Name, 0, 0, l.LengthM, l.Axis == "roll" ? 90 : 0));
        return rows;
    }

    public static string DhMarkdown(ArmSpec arm)
    {
        var sb = new StringBuilder("| Joint | Link | θ (variable) | d | a | α |\n|---|---|---|---|---|---|\n");
        foreach (var r in Dh(arm)) sb.AppendLine($"| {r.Joint} | {r.Name} | θ{r.Joint} | {r.DM * 1000:0.#} mm | {r.AM * 1000:0.#} mm | {r.AlphaDeg:0}° |");
        return sb.ToString();
    }

    /// <summary>Pitch links (the planar chain). The yaw base, if any, rotates the plane.</summary>
    public static List<ArmLink> Planar(ArmSpec arm) => arm.Links.Where(l => l.Axis == "pitch").ToList();
    public static bool HasYawBase(ArmSpec arm) => arm.Links.Count > 0 && arm.Links[0].Axis == "yaw";

    /// <summary>Joint positions from the base out, for joint angles in degrees (one per link; yaw first if the arm has a yaw base).</summary>
    public static List<Point3> Forward(ArmSpec arm, IReadOnlyList<double> anglesDeg)
    {
        var yaw = HasYawBase(arm) ? anglesDeg.ElementAtOrDefault(0) * Math.PI / 180 : 0;
        var start = HasYawBase(arm) ? 1 : 0;
        var baseZ = arm.BaseHeightM + (HasYawBase(arm) ? arm.Links[0].LengthM : 0);
        var pts = new List<Point3> { new(0, 0, baseZ) };
        double r = 0, z = baseZ, phi = 0;
        var k = start;
        foreach (var l in arm.Links.Skip(start))
        {
            if (l.Axis == "pitch") phi += anglesDeg.ElementAtOrDefault(k) * Math.PI / 180;
            r += l.LengthM * Math.Cos(phi);
            z += l.LengthM * Math.Sin(phi);
            pts.Add(new Point3(r * Math.Cos(yaw), r * Math.Sin(yaw), z));
            k++;
        }
        return pts;
    }

    public static Point3 Tip(ArmSpec arm, IReadOnlyList<double> anglesDeg) => Forward(arm, anglesDeg)[^1];

    /// <summary>
    /// Inverse kinematics for a target point: closed form for 2 pitch links (elbow up), and for 3 pitch links with a wrist pitch
    /// (tool angle given, default the one that keeps the target reachable). Returns null when out of reach or outside joint limits.
    /// </summary>
    public static (double[] AnglesDeg, string Note)? Inverse(ArmSpec arm, Point3 target, double? toolPitchDeg = null)
    {
        var planar = Planar(arm);
        if (planar.Count is < 2 or > 3) return null;
        var yawBase = HasYawBase(arm);
        var yaw = Math.Atan2(target.Y, target.X);
        var r = Math.Sqrt(target.X * target.X + target.Y * target.Y);
        if (!yawBase && Math.Abs(target.Y) > 1e-6) return null;
        if (!yawBase) r = target.X;
        var z = target.Z - arm.BaseHeightM - (yawBase ? arm.Links[0].LengthM : 0);

        IEnumerable<double?> tools = planar.Count == 2 ? [null] : toolPitchDeg is { } tp ? [tp] : Enumerable.Range(0, 37).Select(i => (double?)(-90 + i * 5));
        foreach (var tool in tools)
        {
            double rw = r, zw = z;
            if (tool is { } t)
            {
                rw -= planar[2].LengthM * Math.Cos(t * Math.PI / 180);
                zw -= planar[2].LengthM * Math.Sin(t * Math.PI / 180);
            }
            double l1 = planar[0].LengthM, l2 = planar[1].LengthM;
            var c2 = (rw * rw + zw * zw - l1 * l1 - l2 * l2) / (2 * l1 * l2);
            if (c2 is < -1 or > 1) continue;
            var q2 = -Math.Acos(c2); // elbow up
            var q1 = Math.Atan2(zw, rw) - Math.Atan2(l2 * Math.Sin(q2), l1 + l2 * Math.Cos(q2));
            var angles = new List<double>();
            if (yawBase) angles.Add(yaw * 180 / Math.PI);
            angles.Add(q1 * 180 / Math.PI);
            angles.Add(q2 * 180 / Math.PI);
            if (tool is { } t3) angles.Add(t3 - (q1 + q2) * 180 / Math.PI);
            var arr = angles.ToArray();
            if (!WithinLimits(arm, arr)) continue;
            return (arr, tool is { } tt ? $"tool pitch {tt:0}°" : "elbow up");
        }
        return null;
    }

    public static bool WithinLimits(ArmSpec arm, IReadOnlyList<double> anglesDeg)
    {
        for (var i = 0; i < arm.Links.Count && i < anglesDeg.Count; i++)
            if (anglesDeg[i] < arm.Links[i].MinDeg - 1e-6 || anglesDeg[i] > arm.Links[i].MaxDeg + 1e-6) return false;
        return true;
    }

    /// <summary>Planar Jacobian (2 × n) of the tip position (r, z) with respect to the pitch joint angles.</summary>
    public static double[,] Jacobian(ArmSpec arm, IReadOnlyList<double> anglesDeg)
    {
        var planar = Planar(arm);
        var off = HasYawBase(arm) ? 1 : 0;
        var phis = new double[planar.Count];
        double acc = 0;
        for (var i = 0; i < planar.Count; i++) { acc += anglesDeg.ElementAtOrDefault(i + off) * Math.PI / 180; phis[i] = acc; }
        var j = new double[2, planar.Count];
        for (var i = 0; i < planar.Count; i++)
            for (var k = i; k < planar.Count; k++)
            {
                j[0, i] += -planar[k].LengthM * Math.Sin(phis[k]);
                j[1, i] += planar[k].LengthM * Math.Cos(phis[k]);
            }
        return j;
    }

    /// <summary>Manipulability √det(J·Jᵀ): 0 at a singularity (arm straight or folded).</summary>
    public static double Manipulability(ArmSpec arm, IReadOnlyList<double> anglesDeg)
    {
        var j = Jacobian(arm, anglesDeg);
        var n = j.GetLength(1);
        double a = 0, b = 0, c = 0;
        for (var i = 0; i < n; i++) { a += j[0, i] * j[0, i]; b += j[0, i] * j[1, i]; c += j[1, i] * j[1, i]; }
        return Math.Sqrt(Math.Max(0, a * c - b * b));
    }

    /// <summary>Reachable workspace of the planar chain: inner and outer radius from the shoulder.</summary>
    public static (double Min, double Max) Reach(ArmSpec arm)
    {
        var ls = Planar(arm).Select(l => l.LengthM).ToList();
        if (ls.Count == 0) return (0, 0);
        var max = ls.Sum();
        var longest = ls.Max();
        return (Math.Max(0, longest - (max - longest)), max);
    }

    /// <summary>Samples the workspace (r, z) over the joint limits, for the workspace drawing.</summary>
    public static List<(double R, double Z)> WorkspaceSamples(ArmSpec arm, int steps = 24)
    {
        var planar = Planar(arm);
        var off = HasYawBase(arm) ? 1 : 0;
        var pts = new List<(double, double)>();
        if (planar.Count == 0) return pts;
        var limits = planar.Select(l => (l.MinDeg, l.MaxDeg)).ToList();
        var idx = new int[planar.Count];
        var total = (int)Math.Pow(steps + 1, Math.Min(planar.Count, 3));
        for (var n = 0; n < total; n++)
        {
            var rem = n;
            var angles = new double[arm.Links.Count];
            for (var i = 0; i < Math.Min(planar.Count, 3); i++)
            {
                idx[i] = rem % (steps + 1); rem /= steps + 1;
                angles[i + off] = limits[i].MinDeg + (limits[i].MaxDeg - limits[i].MinDeg) * idx[i] / steps;
            }
            var tip = Forward(arm, angles)[^1];
            pts.Add((Math.Sqrt(tip.X * tip.X + tip.Y * tip.Y) * (tip.X < 0 && off == 0 ? -1 : 1), tip.Z));
        }
        return pts;
    }

    /// <summary>
    /// Gravity torque on each pitch joint (N·m at the joint) for a pose, with the payload at the tip.
    /// Each link's mass acts at its middle; each joint actuator's mass at its joint.
    /// </summary>
    public static double[] GravityTorques(ArmSpec arm, IReadOnlyList<double> anglesDeg, double payloadKg)
    {
        const double g = 9.80665;
        var pts = Forward(arm, anglesDeg);
        var start = HasYawBase(arm) ? 1 : 0;
        var links = arm.Links.Skip(start).ToList();
        double H(Point3 p) => Math.Sqrt(p.X * p.X + p.Y * p.Y);
        var torques = new double[links.Count];
        for (var i = 0; i < links.Count; i++)
        {
            if (links[i].Axis != "pitch") continue;
            var pivot = H(pts[i]);
            double t = 0;
            for (var k = i; k < links.Count; k++)
            {
                var mid = (H(pts[k]) + H(pts[k + 1])) / 2;
                t += links[k].MassKg * (mid - pivot);
                if (k > i) t += (links[k].Joint?.MassKg ?? 0) * (H(pts[k]) - pivot);
            }
            t += (arm.GripperKg + payloadKg) * (H(pts[^1]) - pivot);
            torques[i] = Math.Abs(t) * g;
        }
        return torques;
    }

    /// <summary>The pose with every pitch link horizontal: the worst case for gravity torque.</summary>
    public static double[] Extended(ArmSpec arm) => new double[arm.Links.Count];

    // ---------- Self-balancing robots: inverted pendulum on wheels and an LQR controller ----------

    /// <summary>
    /// Linearised wheeled inverted pendulum (cart–pole): states [x, ẋ, θ, θ̇], input = wheel force (N).
    /// Returns the discrete LQR gain K (u = −K·x) for a control period dt, from the Riccati iteration.
    /// </summary>
    public static (double[] K, double[,] A, double[] B) Lqr(double bodyKg, double wheelKg, double cogM, double dt = 0.01, double[]? q = null, double r = 0.05)
    {
        const double g = 9.80665;
        double mp = bodyKg, mc = wheelKg, l = cogM;
        // Point-mass pendulum on a cart, θ from upright, linearised: ẍ = (u − mp·g·θ)/mc, θ̈ = ((mc + mp)·g·θ − u)/(mc·l).
        var a = new double[4, 4];
        var b = new double[4];
        a[0, 1] = 1;
        a[1, 2] = -mp * g / mc;
        a[2, 3] = 1;
        a[3, 2] = (mc + mp) * g / (mc * l);
        b[1] = 1 / mc;
        b[3] = -1 / (mc * l);
        // Euler discretisation.
        var ad = new double[4, 4];
        var bd = new double[4];
        for (var i = 0; i < 4; i++) { for (var j = 0; j < 4; j++) ad[i, j] = (i == j ? 1 : 0) + a[i, j] * dt; bd[i] = b[i] * dt; }
        var qd = q ?? [1, 1, 50, 1];
        var p = new double[4, 4];
        for (var i = 0; i < 4; i++) p[i, i] = qd[i];
        var k = new double[4];
        for (var iter = 0; iter < 200000; iter++)
        {
            // K = (R + BᵀPB)⁻¹ BᵀPA
            var pb = MulVec(p, bd);
            var denom = r + Dot(bd, pb);
            var bpa = new double[4];
            for (var j = 0; j < 4; j++) for (var i = 0; i < 4; i++) bpa[j] += pb[i] * ad[i, j];
            for (var j = 0; j < 4; j++) k[j] = bpa[j] / denom;
            // Joseph (symmetric) form P = Q + KᵀRK + (A − BK)ᵀP(A − BK): the shorter Q + AᵀP(A − BK) is
            // algebraically equal but loses symmetry in floating point and diverges for fast, unstable plants.
            var abk = new double[4, 4];
            for (var i = 0; i < 4; i++) for (var j = 0; j < 4; j++) abk[i, j] = ad[i, j] - bd[i] * k[j];
            var next = new double[4, 4];
            double change = 0;
            for (var i = 0; i < 4; i++)
                for (var j = i; j < 4; j++)
                {
                    double s = (i == j ? qd[i] : 0) + k[i] * r * k[j];
                    for (var m = 0; m < 4; m++) for (var n = 0; n < 4; n++) s += abk[m, i] * p[m, n] * abk[n, j];
                    next[i, j] = next[j, i] = s;
                    change = Math.Max(change, Math.Abs(s - p[i, j]) / (1 + Math.Abs(s)));
                }
            p = next;
            if (change < 1e-10) break;
        }
        return (k, a, b);
    }

    /// <summary>Simulates the closed loop from an initial tilt; returns the final |θ| (rad) and the peak wheel force.</summary>
    public static (double FinalTilt, double PeakForce) SimulateBalance(double[] k, double bodyKg, double wheelKg, double cogM, double tiltDeg, double seconds = 3, double dt = 0.001, double maxForce = double.MaxValue)
    {
        const double g = 9.80665;
        double x = 0, xd = 0, th = tiltDeg * Math.PI / 180, thd = 0, peak = 0;
        double mp = bodyKg, mc = wheelKg, l = cogM;
        for (var t = 0.0; t < seconds; t += dt)
        {
            var u = Math.Clamp(-(k[0] * x + k[1] * xd + k[2] * th + k[3] * thd), -maxForce, maxForce);
            peak = Math.Max(peak, Math.Abs(u));
            // Full non-linear cart–pole (point mass) dynamics.
            var s = Math.Sin(th); var c = Math.Cos(th);
            var xdd = (u + mp * s * (l * thd * thd - g * c)) / (mc + mp * s * s);
            var thdd = (g * s - xdd * c) / l;
            xd += xdd * dt; x += xd * dt; thd += thdd * dt; th += thd * dt;
            if (Math.Abs(th) > Math.PI / 2) return (Math.Abs(th), peak);
        }
        return (Math.Abs(th), peak);
    }

    private static double[] MulVec(double[,] m, double[] v)
    {
        var r = new double[v.Length];
        for (var i = 0; i < v.Length; i++) for (var j = 0; j < v.Length; j++) r[i] += m[i, j] * v[j];
        return r;
    }

    private static double Dot(double[] a, double[] b) { double s = 0; for (var i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }

    /// <summary>Differential drive: body speed and turn rate from the wheel surface speeds.</summary>
    public static (double V, double Omega) DiffDrive(double vLeft, double vRight, double track) => ((vLeft + vRight) / 2, (vRight - vLeft) / track);

    /// <summary>Mecanum (X layout, rollers at 45°): wheel angular speeds [FL, FR, RL, RR] for a body velocity (vx forward, vy left, ω).</summary>
    public static double[] MecanumWheels(double vx, double vy, double omega, double wheelRadius, double halfTrack, double halfBase)
    {
        var k = halfTrack + halfBase;
        return [(vx - vy - k * omega) / wheelRadius, (vx + vy + k * omega) / wheelRadius, (vx + vy - k * omega) / wheelRadius, (vx - vy + k * omega) / wheelRadius];
    }
}
