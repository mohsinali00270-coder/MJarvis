using System.Text;

namespace Jarvis.Infrastructure.Code;

/// <summary>FR-G6: Myers line diff and unified-diff output.</summary>
public static class LineDiff
{
    public enum Op { Equal, Insert, Delete }

    public readonly record struct Edit(Op Op, string Line);

    public static string[] Lines(string? text) =>
        string.IsNullOrEmpty(text) ? [] : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    /// <summary>Shortest edit script from <paramref name="a"/> to <paramref name="b"/>.</summary>
    public static List<Edit> Diff(string[] a, string[] b)
    {
        // Common prefix and suffix are cheap to strip and make typical edits tiny for Myers.
        int start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        int endA = a.Length, endB = b.Length;
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) { endA--; endB--; }

        var result = new List<Edit>(a.Length + b.Length);
        for (var i = 0; i < start; i++) result.Add(new Edit(Op.Equal, a[i]));
        result.AddRange(Myers(a[start..endA], b[start..endB]));
        for (var i = endA; i < a.Length; i++) result.Add(new Edit(Op.Equal, a[i]));
        return result;
    }

    private const int MaxD = 4000;

    private static List<Edit> Myers(string[] a, string[] b)
    {
        int n = a.Length, m = b.Length;
        if (n == 0) return b.Select(l => new Edit(Op.Insert, l)).ToList();
        if (m == 0) return a.Select(l => new Edit(Op.Delete, l)).ToList();

        var max = n + m;
        var offset = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        int found = -1;

        for (var d = 0; d <= Math.Min(max, MaxD); d++)
        {
            // Snapshot of v for k in [-(d+1), d+1] before this round, used to walk back.
            var snap = new int[2 * d + 3];
            Array.Copy(v, offset - d - 1, snap, 0, snap.Length);
            trace.Add(snap);

            for (var k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                v[offset + k] = x;
                if (x >= n && y >= m) { found = d; break; }
            }
            if (found >= 0) break;
        }

        if (found < 0)
        {
            // Too different to diff cheaply: show as full replacement.
            return a.Select(l => new Edit(Op.Delete, l)).Concat(b.Select(l => new Edit(Op.Insert, l))).ToList();
        }

        var edits = new List<Edit>();
        int cx = n, cy = m;
        for (var d = found; d > 0; d--)
        {
            var snap = trace[d];
            int Get(int k) => snap[k + d + 1];
            var k0 = cx - cy;
            var prevK = k0 == -d || (k0 != d && Get(k0 - 1) < Get(k0 + 1)) ? k0 + 1 : k0 - 1;
            var prevX = Get(prevK);
            var prevY = prevX - prevK;
            while (cx > prevX && cy > prevY)
            {
                edits.Add(new Edit(Op.Equal, a[cx - 1]));
                cx--; cy--;
            }
            if (cx == prevX) { edits.Add(new Edit(Op.Insert, b[cy - 1])); cy--; }
            else { edits.Add(new Edit(Op.Delete, a[cx - 1])); cx--; }
        }
        while (cx > 0 && cy > 0)
        {
            edits.Add(new Edit(Op.Equal, a[cx - 1]));
            cx--; cy--;
        }
        edits.Reverse();
        return edits;
    }

    public static (int Added, int Removed) Count(string? oldText, string? newText)
    {
        var edits = Diff(Lines(oldText), Lines(newText));
        return (edits.Count(e => e.Op == Op.Insert), edits.Count(e => e.Op == Op.Delete));
    }

    /// <summary>Unified diff with <paramref name="context"/> lines around each change. Empty string when equal.</summary>
    public static string Unified(string path, string? oldText, string? newText, int context = 3)
    {
        var a = Lines(oldText);
        var b = Lines(newText);
        var edits = Diff(a, b);
        if (edits.All(e => e.Op == Op.Equal)) return "";

        var sb = new StringBuilder();
        // Always "\n" (never Environment.NewLine), so diffs look the same on every OS.
        sb.Append("--- ").Append(oldText is null ? "/dev/null" : "a/" + path).Append('\n');
        sb.Append("+++ ").Append(newText is null ? "/dev/null" : "b/" + path).Append('\n');

        // Line numbers (1-based) of each edit in a and b.
        var posA = new int[edits.Count];
        var posB = new int[edits.Count];
        int la = 0, lb = 0;
        for (var i = 0; i < edits.Count; i++)
        {
            posA[i] = la;
            posB[i] = lb;
            if (edits[i].Op != Op.Insert) la++;
            if (edits[i].Op != Op.Delete) lb++;
        }

        var i0 = 0;
        while (i0 < edits.Count)
        {
            // Find next change.
            while (i0 < edits.Count && edits[i0].Op == Op.Equal) i0++;
            if (i0 >= edits.Count) break;
            var hunkStart = Math.Max(0, i0 - context);
            var j = i0;
            var lastChange = i0;
            while (j < edits.Count)
            {
                if (edits[j].Op != Op.Equal) lastChange = j;
                else if (j - lastChange > context * 2) break;
                j++;
            }
            var hunkEnd = Math.Min(edits.Count, lastChange + context + 1);

            int aStart = posA[hunkStart], bStart = posB[hunkStart];
            int aLen = 0, bLen = 0;
            for (var k = hunkStart; k < hunkEnd; k++)
            {
                if (edits[k].Op != Op.Insert) aLen++;
                if (edits[k].Op != Op.Delete) bLen++;
            }
            sb.Append($"@@ -{(aLen == 0 ? aStart : aStart + 1)},{aLen} +{(bLen == 0 ? bStart : bStart + 1)},{bLen} @@\n");
            for (var k = hunkStart; k < hunkEnd; k++)
            {
                var prefix = edits[k].Op switch { Op.Insert => '+', Op.Delete => '-', _ => ' ' };
                sb.Append(prefix).Append(edits[k].Line).Append('\n');
            }
            i0 = hunkEnd;
        }
        return sb.ToString();
    }
}
