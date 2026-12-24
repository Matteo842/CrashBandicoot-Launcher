// Fill from the piece: the hole next to the selected piece (where no twin exists) is filled
// with new ground carrying the piece's own texture at the piece's own scale. The open sides
// around the piece (any piece nearby, both sides of the gap) and a grid of points on the
// texture's cell corners inside the hole are triangulated (Delaunay, in the piece's plane);
// every triangle is cut at the texture cell lines and each cell is the tile mirrored cell by
// cell (continuous with the piece, never outside the tile, never stretched). The result is
// offered as green puzzle pieces with the twin's picking (click, box, Enter).
using System.Numerics;

namespace WideEditor;

sealed partial class Editor
{
    /// <summary>A corner of a fill polygon: plane coordinates, world position, texture, colour.</summary>
    struct FV
    {
        public Vector2 Q;
        public Vector3 Pos;
        public Vector2 Uv;
        public Vector3 Rgb;

        public static FV Lerp(in FV a, in FV b, float t) => new()
        {
            Q = Vector2.Lerp(a.Q, b.Q, t), Pos = Vector3.Lerp(a.Pos, b.Pos, t),
            Uv = Vector2.Lerp(a.Uv, b.Uv, t), Rgb = Vector3.Lerp(a.Rgb, b.Rgb, t),
        };
    }

    /// <summary>Offline checks only: why each fill triangle was kept or dropped.</summary>
    internal static Action<string>? FillDebug;

    /// <summary>The fill itself (own thread): reads only the level and the copies in
    /// <paramref name="s"/>. <paramref name="selRgb"/>: the selected corners with their colour.</summary>
    static TwinSearch FillCompute(TwinSearch s, TwinPool? pool, float reach, bool behind, List<(Vector3 P, Vector3 Rgb)> selRgb)
    {
        s.P = pool ?? BuildTwinPool(s.Level);
        s.Gone = new bool[s.Pool.Count];
        foreach (var r in s.Removed)
            if (s.P.Index.TryGetValue(r, out int gi)) s.Gone[gi] = true;
        var size = s.SelMax - s.SelMin;
        float maxSize = Math.Max(size.X, Math.Max(size.Y, size.Z));
        float R = reach * Math.Max(1000, maxSize);
        FindHoles(s, R);
        // Two or more separate pieces selected (not joined by a side): fill only between them,
        // from their own corners. One piece: fill the hole around it.
        var comp = new int[s.Sel.Count];
        for (int i = 0; i < comp.Length; i++) comp[i] = i;
        int Root(int i) { while (comp[i] != i) i = comp[i] = comp[comp[i]]; return i; }
        for (int i = 0; i < s.Sel.Count; i++)
            for (int j = i + 1; j < s.Sel.Count; j++)
                if (ShareSide(s.Sel[i].P, s.Sel[j].P)) comp[Root(i)] = Root(j);
        int pieces = Enumerable.Range(0, comp.Length).Select(Root).Distinct().Count();
        bool between = pieces >= 2 && s.Sel.Count <= 60;

        // The piece's plane: area-weighted normal, turned like its biggest triangle.
        var big = s.Sel.MaxBy(t => Vector3.Cross(t.P[1] - t.P[0], t.P[2] - t.P[0]).LengthSquared())!;
        var nBig = Vector3.Cross(big.P[1] - big.P[0], big.P[2] - big.P[0]);
        var nSum = Vector3.Zero;
        foreach (var t in s.Sel)
        {
            var nt = Vector3.Cross(t.P[1] - t.P[0], t.P[2] - t.P[0]);
            nSum += Vector3.Dot(nt, nBig) >= 0 ? nt : -nt;
        }
        if (nSum.LengthSquared() < 1) { s.Message = T("The selected piece has no surface: select some terrain.",
            "Il pezzo selezionato non ha una superficie: seleziona del terreno."); return s; }
        var n = Vector3.Normalize(nSum);
        static Vector3 Normal(Vector3[] p)
        {
            var c = Vector3.Cross(p[1] - p[0], p[2] - p[0]);
            return c.LengthSquared() < 1e-6f ? Vector3.Zero : Vector3.Normalize(c);
        }
        bool Flatish(Vector3[] p) => MathF.Abs(Vector3.Dot(Normal(p), n)) > 0.5f;

        // Open sides that belong to faces lying like the piece (no wall tops, no vertical edges).
        var selC = (s.SelMin + s.SelMax) / 2;
        float band = Math.Max(400, 0.5f * R);
        var holes = new List<(Vector3 A, Vector3 B)>();
        foreach (var (a, b) in s.Holes)
        {
            if (MathF.Abs(Vector3.Dot(a - selC, n)) > band || MathF.Abs(Vector3.Dot(b - selC, n)) > band) continue;
            var mid = (a + b) / 2;
            bool ok = false;
            if (s.SurfGrid.TryGetValue(SurfCellOf(mid), out var list))
                foreach (int i in list)
                {
                    var f = s.Surf[i];
                    if (!Flatish(f)) continue;
                    for (int k = 0; k < 3 && !ok; k++)
                        ok = Covered(f[k], f[(k + 1) % 3], a, b) != null;
                    if (ok) break;
                }
            if (ok) holes.Add((a, b));
        }
        s.Holes = holes;
        if (holes.Count == 0 && !between)
        {
            s.Message = T("No open edge around the piece: nothing to fill. Raise \"search range\" if the hole is farther away.",
                "Nessun bordo aperto attorno al pezzo: niente da riempire. Alza \"quanto cercare attorno\" se il buco è più in là.");
            return s;
        }

        // Texture: the selected triangle closest to the hole.
        TwinTri? refT = null;
        float refD = float.MaxValue;
        foreach (var t in s.Sel)
        {
            if (MathF.Abs(Vector3.Dot(Normal(t.P), n)) < 0.7f) continue;
            float d = holes.Count == 0 ? 0 : float.MaxValue;
            foreach (var (a, b) in holes) d = Math.Min(d, SegDist2(t.C, a, b));
            if (d < refD) { refD = d; refT = t; }
        }
        if (refT == null) { s.Message = T("The piece has no triangle lying flat like the terrain to take the texture from.",
            "Nel pezzo non c'è un triangolo steso come il terreno da cui prendere la texture."); return s; }
        if (Vector3.Dot(Normal(refT.P), n) < 0) n = -n;

        // Plane coordinates and the texture mapping of the reference triangle, extended.
        var o = refT.C;
        var e1 = refT.P[1] - refT.P[0];
        e1 -= n * Vector3.Dot(e1, n);
        if (e1.LengthSquared() < 1e-6f) { s.Message = T("Degenerate texture triangle.",
            "Triangolo della texture degenere."); return s; }
        e1 = Vector3.Normalize(e1);
        var e2 = Vector3.Cross(n, e1);
        Vector2 To2(Vector3 p) => new(Vector3.Dot(p - o, e1), Vector3.Dot(p - o, e2));
        float Hof(Vector3 p) => Vector3.Dot(p - o, n);
        var q0 = To2(refT.P[0]);
        var d1 = To2(refT.P[1]) - q0;
        var d2 = To2(refT.P[2]) - q0;
        var uv0 = refT.UvF[0];
        var w1 = refT.UvF[1] - uv0;
        var w2 = refT.UvF[2] - uv0;
        float detE = d1.X * d2.Y - d2.X * d1.Y, detW = w1.X * w2.Y - w2.X * w1.Y;
        if (MathF.Abs(detE) < 1e-3f || MathF.Abs(detW) < 1e-3f) { s.Message = T("The texture of the triangle next to the hole is degenerate: select another piece.",
            "La texture del triangolo vicino al buco è degenere: seleziona un altro pezzo."); return s; }
        // uv = uv0 + M (q - q0), M = W E^-1; q = q0 + Mi (uv - uv0), Mi = E W^-1.
        float m00 = (w1.X * d2.Y - w2.X * d1.Y) / detE, m01 = (-w1.X * d2.X + w2.X * d1.X) / detE;
        float m10 = (w1.Y * d2.Y - w2.Y * d1.Y) / detE, m11 = (-w1.Y * d2.X + w2.Y * d1.X) / detE;
        float i00 = (d1.X * w2.Y - d2.X * w1.Y) / detW, i01 = (-d1.X * w2.X + d2.X * w1.X) / detW;
        float i10 = (d1.Y * w2.Y - d2.Y * w1.Y) / detW, i11 = (-d1.Y * w2.X + d2.Y * w1.X) / detW;
        Vector2 UvAt(Vector2 q) { var d = q - q0; return uv0 + new Vector2(m00 * d.X + m01 * d.Y, m10 * d.X + m11 * d.Y); }
        Vector2 QAt(Vector2 uv) { var d = uv - uv0; return q0 + new Vector2(i00 * d.X + i01 * d.Y, i10 * d.X + i11 * d.Y); }
        var lo = Vector2.Min(refT.UvF[0], Vector2.Min(refT.UvF[1], refT.UvF[2]));
        var hi = Vector2.Max(refT.UvF[0], Vector2.Max(refT.UvF[1], refT.UvF[2]));
        var tile = hi - lo;
        if (tile.X < 1 || tile.Y < 1) { s.Message = T("The texture of this piece is a single line: select another piece.",
            "La texture del pezzo è una riga sola: seleziona un altro pezzo."); return s; }
        float cellU = new Vector2(i00, i10).Length() * tile.X, cellV = new Vector2(i01, i11).Length() * tile.Y;
        float spacing = Math.Max(16, Math.Min(cellU, cellV));

        // Faces around (lying like the piece) in plane coordinates, for "already covered".
        var faces = new List<(Vector2 A, Vector2 B, Vector2 C, float Ha, float Hb, float Hc)>();
        var faceGrid = new Dictionary<(int, int), List<int>>();
        const float FCell = 256;
        foreach (var f in s.Surf)
        {
            if (!Flatish(f)) continue;
            var a = To2(f[0]); var b = To2(f[1]); var c = To2(f[2]);
            int fi = faces.Count;
            faces.Add((a, b, c, Hof(f[0]), Hof(f[1]), Hof(f[2])));
            var mn = Vector2.Min(a, Vector2.Min(b, c));
            var mx = Vector2.Max(a, Vector2.Max(b, c));
            for (int x = (int)MathF.Floor(mn.X / FCell); x <= (int)MathF.Floor(mx.X / FCell); x++)
                for (int y = (int)MathF.Floor(mn.Y / FCell); y <= (int)MathF.Floor(mx.Y / FCell); y++)
                {
                    if (!faceGrid.TryGetValue((x, y), out var l)) faceGrid[(x, y)] = l = [];
                    l.Add(fi);
                }
        }
        float hBand = Math.Max(48, 0.5f * spacing);
        bool CoveredAt(Vector2 q, float h)
        {
            if (!faceGrid.TryGetValue(((int)MathF.Floor(q.X / FCell), (int)MathF.Floor(q.Y / FCell)), out var l)) return false;
            foreach (int fi in l)
            {
                var (a, b, c, ha, hb, hc) = faces[fi];
                var v0 = b - a; var v1 = c - a; var v2 = q - a;
                float den = v0.X * v1.Y - v1.X * v0.Y;
                if (MathF.Abs(den) < 1e-3f) continue;
                float bv = (v2.X * v1.Y - v1.X * v2.Y) / den, bw = (v0.X * v2.Y - v2.X * v0.Y) / den;
                if (bv < -0.001f || bw < -0.001f || bv + bw > 1.001f) continue;
                if (MathF.Abs(ha + (hb - ha) * bv + (hc - ha) * bw - h) <= hBand) return true;
            }
            return false;
        }

        var selQ = s.Sel.SelectMany(t => t.P).Select(To2).ToList();
        float NearSel(Vector2 q)
        {
            float best = float.MaxValue;
            foreach (var p in selQ) best = Math.Min(best, Vector2.DistanceSquared(p, q));
            return MathF.Sqrt(best);
        }

        // Points: the open sides, cut every cell length, then the cell corners inside the hole.
        var pts = new List<(Vector2 Q, Vector3 Pos, bool Edge)>();
        var seen = new HashSet<(int, int)>();
        void AddPt(Vector2 q, Vector3 pos, bool edge)
        {
            if (seen.Add(((int)MathF.Round(q.X / 2), (int)MathF.Round(q.Y / 2)))) pts.Add((q, pos, edge));
        }
        // Sides are kept whole (a narrow gap closes with one triangle between the real corners);
        // only very long ones are cut, so the triangulation can still follow them.
        var sides = new List<(Vector2 Mid, float R2)>();
        foreach (var (a, b) in holes)
        {
            float len = Vector2.Distance(To2(a), To2(b));
            int cuts = len > 6 * spacing ? Math.Clamp((int)MathF.Ceiling(len / (3 * spacing)), 1, 64) : 1;
            for (int k = 0; k <= cuts; k++)
            {
                var p = Vector3.Lerp(a, b, (float)k / cuts);
                AddPt(To2(p), p, true);
            }
            for (int k = 0; k < cuts; k++)
            {
                var qa = To2(Vector3.Lerp(a, b, (float)k / cuts));
                var qb = To2(Vector3.Lerp(a, b, (float)(k + 1) / cuts));
                sides.Add(((qa + qb) / 2, Vector2.DistanceSquared(qa, qb) / 4 * 1.05f));
            }
        }
        int edgeCount = pts.Count;
        if (edgeCount > 5000) { s.Message = T($"Too many open edges ({edgeCount} points): lower \"search range\".",
            $"Troppi bordi aperti ({edgeCount} punti): abbassa \"quanto cercare attorno\"."); return s; }

        var qmin = new Vector2(float.MaxValue);
        var qmax = new Vector2(float.MinValue);
        foreach (var q in selQ) { qmin = Vector2.Min(qmin, q); qmax = Vector2.Max(qmax, q); }
        qmin -= new Vector2(R);
        qmax += new Vector2(R);
        var umin = new Vector2(float.MaxValue);
        var umax = new Vector2(float.MinValue);
        foreach (var c in new[] { qmin, qmax, new Vector2(qmin.X, qmax.Y), new Vector2(qmax.X, qmin.Y) })
        {
            var uv = UvAt(c);
            umin = Vector2.Min(umin, uv);
            umax = Vector2.Max(umax, uv);
        }
        int a0 = (int)MathF.Floor((umin.X - lo.X) / tile.X), a1 = (int)MathF.Ceiling((umax.X - lo.X) / tile.X);
        int b0 = (int)MathF.Floor((umin.Y - lo.Y) / tile.Y), b1 = (int)MathF.Ceiling((umax.Y - lo.Y) / tile.Y);
        int step = 1;
        while ((long)((a1 - a0) / step + 1) * ((b1 - b0) / step + 1) > 40000) step *= 2;
        float minGap = 0.4f * spacing * step, nearR = 0.5f * R, quadR = 0.75f * R;
        var edgeQ = pts.Select(p => p.Q).ToList();
        var edgeH = pts.Select(p => Hof(p.Pos)).ToList();
        for (int ia = a0; ia <= a1; ia += step)
            for (int ib = b0; ib <= b1; ib += step)
            {
                var q = QAt(lo + new Vector2(ia * tile.X, ib * tile.Y));
                if (NearSel(q) > R) continue;
                float nearest = float.MaxValue, wsum = 0, hsum = 0;
                int quads = 0;
                for (int e = 0; e < edgeCount; e++)
                {
                    var d = edgeQ[e] - q;
                    float dd2 = d.LengthSquared();
                    nearest = Math.Min(nearest, dd2);
                    if (dd2 > R * R) continue;
                    float w = 1 / (dd2 + 1);
                    wsum += w;
                    hsum += w * edgeH[e];
                    if (dd2 <= quadR * quadR)
                        quads |= 1 << ((d.X >= 0 ? 1 : 0) | (d.Y >= 0 ? 2 : 0));
                }
                nearest = MathF.Sqrt(nearest);
                if (nearest < minGap || nearest > nearR || BitOperations.PopCount((uint)quads) < 3 || wsum <= 0) continue;
                // Not inside a side's circle: then every side stays an edge of the triangulation.
                bool enc = false;
                foreach (var (mid, r2) in sides)
                    if (Vector2.DistanceSquared(mid, q) < r2) { enc = true; break; }
                if (enc) continue;
                float h = hsum / wsum;
                if (CoveredAt(q, h)) continue;
                AddPt(q, o + e1 * q.X + e2 * q.Y + n * h, false);
            }
        if (pts.Count > 9000) { s.Message = T($"The hole is too big ({pts.Count} points): lower \"search range\".",
            $"Buco troppo grande ({pts.Count} punti): abbassa \"quanto cercare attorno\"."); return s; }

        // Colour: nearby original corners lying like the piece, own triangles, the selection.
        var col = new List<(Vector3 P, Vector3 Rgb)>(selRgb);
        var idx = new List<int>();
        var pad = new Vector3(R + 768);
        GridBox(s.Grid, s.SelMin - pad, s.SelMax + pad, idx);
        foreach (int j in idx)
        {
            var t = s.Pool[j];
            if (s.Gone[j] || !Flatish(t.P)) continue;
            for (int k = 0; k < 3; k++) col.Add((t.P[k], t.M.Rgb[t.M.Tri[t.Poly * 3 + k]]));
        }
        foreach (var u in s.User)
            if (Flatish([u.V[0].Pos, u.V[1].Pos, u.V[2].Pos]))
                foreach (var v in u.V)
                    if (Vector3.Distance(v.Pos, selC) < R + maxSize) col.Add((v.Pos, v.Rgb));
        Vector3 ColourAt(Vector3 p)
        {
            Span<float> bd = stackalloc float[4];
            Span<int> bi = stackalloc int[4];
            bd.Fill(float.MaxValue);
            bi.Fill(-1);
            for (int i = 0; i < col.Count; i++)
            {
                float d = Vector3.DistanceSquared(col[i].P, p);
                if (d >= bd[3]) continue;
                int k = 3;
                while (k > 0 && bd[k - 1] > d) { bd[k] = bd[k - 1]; bi[k] = bi[k - 1]; k--; }
                bd[k] = d;
                bi[k] = i;
            }
            Vector3 sum = Vector3.Zero;
            float ws = 0;
            for (int k = 0; k < 4; k++)
                if (bi[k] >= 0) { float w = 1 / (bd[k] + 1); sum += col[bi[k]].Rgb * w; ws += w; }
            return ws > 0 ? sum / ws : new Vector3(128);
        }

        // Triangles: Delaunay in the plane (tiny jitter against the grid's equal circles).
        var dq = new List<Vector2>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            uint hsh = (uint)i * 2654435761u;
            dq.Add(pts[i].Q + new Vector2(((hsh & 1023) / 1023f - 0.5f) * 0.1f, (((hsh >> 10) & 1023) / 1023f - 0.5f) * 0.1f));
        }
        var tris = Delaunay(dq);
        float maxEdge = 3 * spacing * step;
        var holeQ = holes.Select(hs => (To2(hs.A), To2(hs.B))).ToList();
        static float Orient(Vector2 a, Vector2 b, Vector2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        bool CrossesHole(Vector2 a, Vector2 b)
        {
            foreach (var (c, d) in holeQ)
            {
                if (Vector2.DistanceSquared(a, c) < 1 || Vector2.DistanceSquared(a, d) < 1
                    || Vector2.DistanceSquared(b, c) < 1 || Vector2.DistanceSquared(b, d) < 1) continue;
                float o1 = Orient(a, b, c), o2 = Orient(a, b, d), o3 = Orient(c, d, a), o4 = Orient(c, d, b);
                float ab = Vector2.Distance(a, b), cd = Vector2.Distance(c, d);
                // Proper crossing only (touching or running along the side is fine).
                if (MathF.Abs(o1) < 0.5f * ab || MathF.Abs(o2) < 0.5f * ab || MathF.Abs(o3) < 0.5f * cd || MathF.Abs(o4) < 0.5f * cd) continue;
                if ((o1 > 0) != (o2 > 0) && (o3 > 0) != (o4 > 0)) return true;
            }
            return false;
        }

        static float Seg2(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            float l2 = ab.LengthSquared();
            float t = l2 < 1e-6f ? 0 : Math.Clamp(Vector2.Dot(p - a, ab) / l2, 0, 1);
            return Vector2.DistanceSquared(p, a + ab * t);
        }
        bool OnSide(Vector2 a, Vector2 b)
        {
            foreach (var (c, d) in holeQ)
                if (Seg2(a, c, d) < 4 && Seg2(b, c, d) < 4) return true;
            return false;
        }
        var made = new List<UserTri>();
        var group = new Dictionary<VKey, int>();
        int tri = 0;
        var polys = new List<List<FV>>();
        var next = new List<List<FV>>();
        bool CoveredTri((Vector2 Q, Vector3 Pos) A, (Vector2 Q, Vector3 Pos) B, (Vector2 Q, Vector3 Pos) C)
        {
            var cq = (A.Q + B.Q + C.Q) / 3;
            float ha = Hof(A.Pos), hb = Hof(B.Pos), hc = Hof(C.Pos);
            float hcen = (ha + hb + hc) / 3;
            return CoveredAt(cq, hcen)
                || CoveredAt((cq + A.Q) / 2, (hcen + ha) / 2)
                || CoveredAt((cq + B.Q) / 2, (hcen + hb) / 2)
                || CoveredAt((cq + C.Q) / 2, (hcen + hc) / 2);
        }
        // One triangle: cut at every texture cell line, each cell folded onto the tile (mirrored).
        // adapt: a triangle of its own (between pieces, closed hole) gets its texture nudged
        // (shifted; up to 1.6 cells squeezed into one, bigger ones cut on lines aligned to its ends) so it is not cut into slivers at the cell lines.
        void Emit((Vector2 Q, Vector3 Pos) A, (Vector2 Q, Vector3 Pos) B, (Vector2 Q, Vector3 Pos) C, int grp, bool adapt = false)
        {
            FV Make((Vector2 Q, Vector3 Pos) p) => new() { Q = p.Q, Pos = p.Pos, Uv = UvAt(p.Q), Rgb = ColourAt(p.Pos) };
            var poly = new List<FV> { Make(A), Make(B), Make(C) };
            if (Vector3.Dot(Vector3.Cross(poly[1].Pos - poly[0].Pos, poly[2].Pos - poly[0].Pos), n) < 0) (poly[1], poly[2]) = (poly[2], poly[1]);
            if (adapt)
                for (int axis = 0; axis < 2; axis++)
                {
                    float l0 = axis == 0 ? lo.X : lo.Y, len = axis == 0 ? tile.X : tile.Y;
                    float vmin = poly.Min(v => axis == 0 ? v.Uv.X : v.Uv.Y), vmax = poly.Max(v => axis == 0 ? v.Uv.X : v.Uv.Y);
                    float e = (vmax - vmin) / len;
                    float start, scale = 1;
                    if (e <= 1.6f)
                    {
                        // One cell, one triangle: the least shift that brings it inside the cell of
                        // its centre, texels up to 60% bigger when it is wider than a cell.
                        scale = e > 1 ? 1 / e : 1;
                        float cell = l0 + MathF.Floor(((vmin + vmax) / 2 - l0) / len) * len;
                        start = Math.Clamp(vmin, cell, Math.Max(cell, cell + len - (vmax - vmin) * scale));
                    }
                    else
                    {
                        float frac = e - MathF.Floor(e);
                        if (frac < 0.2f) scale = MathF.Floor(e) / e;
                        else if (frac > 0.8f) scale = MathF.Ceiling(e) / e;
                        start = l0 + MathF.Round((vmin - l0) / len) * len;
                    }
                    for (int i = 0; i < poly.Count; i++)
                    {
                        var v = poly[i];
                        float u = start + ((axis == 0 ? v.Uv.X : v.Uv.Y) - vmin) * scale;
                        v.Uv = axis == 0 ? new Vector2(u, v.Uv.Y) : new Vector2(v.Uv.X, u);
                        poly[i] = v;
                    }
                }
            polys.Clear();
            polys.Add(poly);
            for (int axis = 0; axis < 2; axis++)
            {
                float l0 = axis == 0 ? lo.X : lo.Y, len = axis == 0 ? tile.X : tile.Y;
                float vmin = poly.Min(v => axis == 0 ? v.Uv.X : v.Uv.Y), vmax = poly.Max(v => axis == 0 ? v.Uv.X : v.Uv.Y);
                // A line closer than 1/1000 cell to the ends is the end itself (no zero-width piece).
                for (int k = (int)MathF.Floor((vmin - l0) / len + 1e-3f) + 1; k <= (int)MathF.Ceiling((vmax - l0) / len - 1e-3f) - 1; k++)
                {
                    float line = l0 + k * len;
                    next.Clear();
                    foreach (var pg in polys) SplitPoly(pg, axis, line, next);
                    (polys, next) = (next, polys);
                }
            }
            foreach (var pg in polys)
            {
                if (pg.Count < 3) continue;
                var cu = Vector2.Zero;
                foreach (var v in pg) cu += v.Uv;
                cu /= pg.Count;
                int ci = (int)MathF.Floor((cu.X - lo.X) / tile.X), cj = (int)MathF.Floor((cu.Y - lo.Y) / tile.Y);
                Vector2 Fold(Vector2 uv)
                {
                    float fx = Math.Clamp((uv.X - lo.X) / tile.X - ci, 0, 1), fy = Math.Clamp((uv.Y - lo.Y) / tile.Y - cj, 0, 1);
                    if ((ci & 1) != 0) fx = 1 - fx;
                    if ((cj & 1) != 0) fy = 1 - fy;
                    return lo + new Vector2(fx, fy) * tile;
                }
                for (int k = 1; k + 1 < pg.Count; k++)
                {
                    var p0 = pg[0]; var p1 = pg[k]; var p2 = pg[k + 1];
                    if (Vector3.Cross(p1.Pos - p0.Pos, p2.Pos - p0.Pos).LengthSquared() < 4) continue;
                    var ut = new UserTri
                    {
                        Mesh = refT.M.Name, Poly = refT.Poly, Behind = behind,
                        V = [.. new[] { p0, p1, p2 }.Select(v => new EdVertex { Pos = v.Pos, Uv = Fold(v.Uv), Rgb = v.Rgb })],
                    };
                    made.Add(ut);
                    group[KeyOf(ut.Center)] = grp;
                }
            }
        }

        if (between)
        {
            // All in 3D (two pieces may be folded against each other, a plane would mix them up).
            var bp = new List<(Vector3 Pos, int Piece)>();
            for (int i = 0; i < s.Sel.Count; i++)
                foreach (var p in s.Sel[i].P)
                    if (!bp.Any(x => Vector3.DistanceSquared(x.Pos, p) < TwinTol * TwinTol)) bp.Add((p, Root(i)));
            var faces3 = s.Sel.Select(t => t.P).ToList();
            var sides3 = new List<(Vector3 A, Vector3 B)>();
            foreach (var t in s.Sel)
                for (int k = 0; k < 3; k++) sides3.Add((t.P[k], t.P[(k + 1) % 3]));
            bool OnSide3(Vector3 a, Vector3 b, List<(Vector3 A, Vector3 B)> list)
            {
                foreach (var (c, d) in list)
                    if (SegDist2(a, c, d) < 16 && SegDist2(b, c, d) < 16) return true;
                return false;
            }
            bool OnFace3(Vector3 c)
            {
                if (s.SurfGrid.TryGetValue(SurfCellOf(c), out var list))
                    foreach (int i in list)
                        if (PointOnTri(s.Surf[i], c)) return true;
                return false;
            }
            // Inside the triangle, away from its sides.
            bool Within(Vector3[] t, Vector3 p) =>
                PointOnTri(t, p) && SegDist2(p, t[0], t[1]) > 16 && SegDist2(p, t[1], t[2]) > 16 && SegDist2(p, t[2], t[0]) > 16;
            var acc = new List<Vector3[]>();
            // A new triangle on a side of a piece (or of one already added) must lie on the other
            // side of it, not folded back over it.
            bool Folds(Vector3[] tp)
            {
                for (int k = 0; k < 3; k++)
                {
                    Vector3 p = tp[k], q = tp[(k + 1) % 3], r = tp[(k + 2) % 3];
                    foreach (var f in faces3.Concat(acc))
                        for (int m = 0; m < 3; m++)
                        {
                            if (SegDist2(p, f[m], f[(m + 1) % 3]) >= 16 || SegDist2(q, f[m], f[(m + 1) % 3]) >= 16) continue;
                            var nf = Vector3.Cross(f[1] - f[0], f[2] - f[0]);
                            var side = Vector3.Cross(nf, q - p);
                            float a = Vector3.Dot(side, r - p), b = Vector3.Dot(side, f[(m + 2) % 3] - p);
                            if (a * b >= 0) return true;
                        }
                }
                return false;
            }
            var cands = new List<(int A, int B, int C, float Area)>();
            for (int i = 0; i < bp.Count; i++)
                for (int j = i + 1; j < bp.Count; j++)
                    for (int k = j + 1; k < bp.Count; k++)
                    {
                        if (bp[i].Piece == bp[j].Piece && bp[j].Piece == bp[k].Piece) continue;
                        float area = Vector3.Cross(bp[j].Pos - bp[i].Pos, bp[k].Pos - bp[i].Pos).Length();
                        if (area > 4) cands.Add((i, j, k, area));
                    }
            var accSides = new List<(Vector3 A, Vector3 B)>();
            bool added = true;
            // Best first: most sides on the pieces (the gap between two triangles shares a side
            // with each), then smallest. After the first, only triangles continuing the gap.
            for (int pass = 0; pass < 8 && added; pass++)
            {
                added = false;
                var ranked = cands.Select(c =>
                {
                    Vector3 a = bp[c.A].Pos, b = bp[c.B].Pos, cc = bp[c.C].Pos;
                    int on = (OnSide3(a, b, sides3) || OnSide3(a, b, accSides) ? 1 : 0) + (OnSide3(b, cc, sides3) || OnSide3(b, cc, accSides) ? 1 : 0)
                        + (OnSide3(cc, a, sides3) || OnSide3(cc, a, accSides) ? 1 : 0);
                    return (c, on);
                }).Where(x => x.on >= (pass == 0 ? 1 : 2)).OrderByDescending(x => x.on).ThenBy(x => x.c.Area).ToList();
                foreach (var (c, _) in ranked)
                {
                    Vector3[] tp = [bp[c.A].Pos, bp[c.B].Pos, bp[c.C].Pos];
                    var cen = (tp[0] + tp[1] + tp[2]) / 3;
                    if (faces3.Any(f => PointOnTri(f, cen) || Within(tp, (f[0] + f[1] + f[2]) / 3))) continue;
                    if (acc.Any(f => PointOnTri(f, cen) || Within(tp, (f[0] + f[1] + f[2]) / 3))) continue;
                    if (bp.Any(x => Within(tp, x.Pos)) || Folds(tp)) continue;
                    if (OnFace3(cen) || OnFace3((cen + tp[0]) / 2) || OnFace3((cen + tp[1]) / 2) || OnFace3((cen + tp[2]) / 2))
                    {
                        FillDebug?.Invoke($"BT covered {tp[0]} {tp[1]} {tp[2]}");
                        continue;
                    }
                    acc.Add(tp);
                    accSides.Add((tp[0], tp[1])); accSides.Add((tp[1], tp[2])); accSides.Add((tp[2], tp[0]));
                    Emit((To2(tp[0]), tp[0]), (To2(tp[1]), tp[1]), (To2(tp[2]), tp[2]), ++tri, true);
                    added = true;
                    break;
                }
            }
            if (made.Count == 0)
            {
                s.Message = T("No free triangle found between the selected pieces: they already touch, or something is already "
                    + "in between.",
                    "Tra i pezzi selezionati non trovo un triangolo libero: si toccano già o c'è già qualcosa in mezzo.");
                return s;
            }
            s.Hyps.Add(new TwinHyp
            {
                Fill = true, Add = made, FillGroup = group,
                FillNote = T($"{acc.Count} triangles between the {pieces} selected pieces, texture of {refT.M.Name} polygon "
                    + $"{refT.Poly}",
                    $"{acc.Count} triangoli tra i {pieces} pezzi selezionati, texture di {refT.M.Name} poligono {refT.Poly}"),
            });
            return s;
        }

        // Closed holes first: loops of open sides (corners closer than TwinTol welded: hand-made
        // corners are rarely exact) are filled as they are, one puzzle piece per loop. The
        // triangulation below does not keep every side, so it would leave them empty.
        var nodes = new List<(Vector2 Q, Vector3 Pos)>();
        int NodeOf(Vector3 p)
        {
            for (int i = 0; i < nodes.Count; i++)
                if (Vector3.DistanceSquared(nodes[i].Pos, p) < TwinTol * TwinTol) return i;
            nodes.Add((To2(p), p));
            return nodes.Count - 1;
        }
        var links = new HashSet<(int, int)>();
        foreach (var (a, b) in holes)
        {
            int u = NodeOf(a), v = NodeOf(b);
            if (u != v) links.Add((Math.Min(u, v), Math.Max(u, v)));
        }
        var adj = Enumerable.Range(0, nodes.Count).Select(_ => new List<int>()).ToArray();
        foreach (var (u, v) in links) { adj[u].Add(v); adj[v].Add(u); }
        for (int i = 0; i < adj.Length; i++)
        {
            var qi = nodes[i].Q;
            adj[i].Sort((x, y) => MathF.Atan2(nodes[x].Q.Y - qi.Y, nodes[x].Q.X - qi.X).CompareTo(MathF.Atan2(nodes[y].Q.Y - qi.Y, nodes[y].Q.X - qi.X)));
        }
        var walked = new HashSet<(int, int)>();
        var loops = new List<List<Vector2>>();
        foreach (var (lu, lv) in links)
            foreach (var (u0, v0) in new[] { (lu, lv), (lv, lu) })
            {
                if (walked.Contains((u0, v0))) continue;
                // Walk the face on the left of u0->v0: at each corner take the side just
                // clockwise of the way back.
                var face = new List<int>();
                int u = u0, v = v0;
                bool closed = false;
                while (face.Count <= 64 && walked.Add((u, v)))
                {
                    face.Add(u);
                    var around = adj[v];
                    int back = around.IndexOf(u);
                    int w = around[(back - 1 + around.Count) % around.Count];
                    (u, v) = (v, w);
                    if (u == u0 && v == v0) { closed = true; break; }
                }
                if (!closed) continue;
                // Spikes (a side walked out and back) drop out.
                bool changed = true;
                while (changed && face.Count >= 3)
                {
                    changed = false;
                    for (int i = 0; i < face.Count; i++)
                        if (face[(i + face.Count - 1) % face.Count] == face[(i + 1) % face.Count])
                        {
                            int i1 = (i + 1) % face.Count;
                            face.RemoveAt(Math.Max(i, i1));
                            face.RemoveAt(Math.Min(i, i1));
                            changed = true;
                            break;
                        }
                }
                if (face.Count < 3 || face.Distinct().Count() != face.Count) continue;
                var fq = face.Select(i => nodes[i].Q).ToList();
                float area = 0;
                for (int i = 0; i < fq.Count; i++)
                {
                    var p = fq[i]; var q = fq[(i + 1) % fq.Count];
                    area += p.X * q.Y - q.X * p.Y;
                }
                if (area <= 8) continue; // the outside of a group of sides, or nothing
                var centre = fq.Aggregate(Vector2.Zero, (acc, q) => acc + q) / fq.Count;
                if (NearSel(centre) > R) continue;
                // Ear clipping (counter-clockwise polygon).
                var idxs = Enumerable.Range(0, face.Count).ToList();
                var ears = new List<(int, int, int)>();
                int guard = 0;
                while (idxs.Count > 3 && guard++ < 4096)
                {
                    bool clipped = false;
                    for (int i = 0; i < idxs.Count; i++)
                    {
                        int ia = idxs[(i + idxs.Count - 1) % idxs.Count], ib = idxs[i], ic = idxs[(i + 1) % idxs.Count];
                        var qa = fq[ia]; var qb = fq[ib]; var qc = fq[ic];
                        if (Orient(qa, qb, qc) <= 1e-3f) continue;
                        bool inside = false;
                        foreach (int j in idxs)
                        {
                            if (j == ia || j == ib || j == ic) continue;
                            var qj = fq[j];
                            if (Orient(qa, qb, qj) >= 0 && Orient(qb, qc, qj) >= 0 && Orient(qc, qa, qj) >= 0) { inside = true; break; }
                        }
                        if (inside) continue;
                        ears.Add((ia, ib, ic));
                        idxs.RemoveAt(i);
                        clipped = true;
                        break;
                    }
                    if (!clipped) break;
                }
                if (idxs.Count != 3) continue;
                ears.Add((idxs[0], idxs[1], idxs[2]));
                var fn = face.Select(i => nodes[i]).ToList();
                if (ears.Any(e => CoveredTri(fn[e.Item1], fn[e.Item2], fn[e.Item3])))
                {
                    FillDebug?.Invoke($"loop covered {fn[0].Pos} {fn[1].Pos} {fn[2].Pos} n={fn.Count}");
                    continue;
                }
                FillDebug?.Invoke($"LOOP {fn[0].Pos} {fn[1].Pos} {fn[2].Pos} n={fn.Count}");
                int g = ++tri;
                foreach (var (ea, eb, ec) in ears) Emit(fn[ea], fn[eb], fn[ec], g, ears.Count == 1);
                loops.Add(fq);
            }
        bool InLoop(Vector2 q)
        {
            foreach (var poly in loops)
            {
                bool inside = false;
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                    if ((poly[i].Y > q.Y) != (poly[j].Y > q.Y)
                        && q.X < (poly[j].X - poly[i].X) * (q.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
                if (inside) return true;
            }
            return false;
        }

        foreach (var (ia, ib, ic) in tris)
        {
            var A = pts[ia]; var B = pts[ib]; var C = pts[ic];
            // Edges along an open side may be as long as the side; the others (across the gap)
            // up to 3 cells, or 3/4 of the side they leave from.
            Vector2[] tq = [A.Q, B.Q, C.Q];
            float limit = maxEdge;
            var along = new bool[3];
            for (int k = 0; k < 3; k++)
                if (along[k] = OnSide(tq[k], tq[(k + 1) % 3])) limit = Math.Max(limit, 0.75f * Vector2.Distance(tq[k], tq[(k + 1) % 3]));
            bool tooLong = false;
            for (int k = 0; k < 3; k++)
                if (!along[k] && Vector2.Distance(tq[k], tq[(k + 1) % 3]) > limit) tooLong = true;
            if (tooLong) continue;
            if (MathF.Abs(Orient(A.Q, B.Q, C.Q)) < 2) continue;
            var cq = (A.Q + B.Q + C.Q) / 3;
            if (NearSel(cq) > R || InLoop(cq)) continue;
            if (CrossesHole(A.Q, B.Q) || CrossesHole(B.Q, C.Q) || CrossesHole(C.Q, A.Q)) continue;
            if (CoveredTri((A.Q, A.Pos), (B.Q, B.Pos), (C.Q, C.Pos))) continue;
            Emit((A.Q, A.Pos), (B.Q, B.Pos), (C.Q, C.Pos), ++tri);
            if (made.Count > 30000) break;
        }
        if (made.Count == 0)
        {
            s.Message = T($"Found {holes.Count} open edges but no piece to put there (the hole is already covered, or "
                + $"wider than {maxEdge:0}): raise \"search range\" or select a piece closer to the hole.",
                $"Trovati {holes.Count} bordi aperti ma nessun pezzo da metterci (il buco è già coperto, o è più largo di {maxEdge:0}): "
                + "alza \"quanto cercare attorno\" o seleziona un pezzo più vicino al buco.");
            return s;
        }
        s.Hyps.Add(new TwinHyp { Fill = true, Add = made, FillGroup = group, FillNote = T($"texture of {refT.M.Name} polygon {refT.Poly}, cell {cellU:0}x{cellV:0}",
            $"texture di {refT.M.Name} poligono {refT.Poly}, cella {cellU:0}x{cellV:0}") });
        return s;
    }

    /// <summary>Cuts a convex polygon at a texture line (u or v = <paramref name="line"/>);
    /// both halves go to <paramref name="into"/>.</summary>
    static void SplitPoly(List<FV> pg, int axis, float line, List<List<FV>> into)
    {
        var a = new List<FV>();
        var b = new List<FV>();
        for (int i = 0; i < pg.Count; i++)
        {
            var p = pg[i];
            var q = pg[(i + 1) % pg.Count];
            float dp = (axis == 0 ? p.Uv.X : p.Uv.Y) - line, dq = (axis == 0 ? q.Uv.X : q.Uv.Y) - line;
            if (dp <= 0) a.Add(p);
            if (dp >= 0) b.Add(p);
            if ((dp < 0 && dq > 0) || (dp > 0 && dq < 0))
            {
                var x = FV.Lerp(p, q, dp / (dp - dq));
                a.Add(x);
                b.Add(x);
            }
        }
        if (a.Count >= 3) into.Add(a);
        if (b.Count >= 3) into.Add(b);
    }

    /// <summary>Delaunay triangulation (Bowyer-Watson), triangles as point indices, counter-clockwise.</summary>
    static List<(int, int, int)> Delaunay(List<Vector2> pts)
    {
        int n = pts.Count;
        var px = new double[n + 3];
        var py = new double[n + 3];
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            px[i] = pts[i].X; py[i] = pts[i].Y;
            minX = Math.Min(minX, px[i]); maxX = Math.Max(maxX, px[i]);
            minY = Math.Min(minY, py[i]); maxY = Math.Max(maxY, py[i]);
        }
        double d = Math.Max(maxX - minX, maxY - minY) * 20 + 100, mx = (minX + maxX) / 2, my = (minY + maxY) / 2;
        px[n] = mx - d; py[n] = my - d;
        px[n + 1] = mx + d; py[n + 1] = my - d;
        px[n + 2] = mx; py[n + 2] = my + d;
        var tris = new List<(int A, int B, int C, double X, double Y, double R2)>();
        void Add(int a, int b, int c)
        {
            double ax = px[a], ay = py[a], bx = px[b], by = py[b], cx = px[c], cy = py[c];
            double o = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
            if (o < 0) { (b, c) = (c, b); (bx, by, cx, cy) = (cx, cy, bx, by); }
            double dd = 2 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
            if (Math.Abs(dd) < 1e-12) return;
            double a2 = ax * ax + ay * ay, b2 = bx * bx + by * by, c2 = cx * cx + cy * cy;
            double ux = (a2 * (by - cy) + b2 * (cy - ay) + c2 * (ay - by)) / dd;
            double uy = (a2 * (cx - bx) + b2 * (ax - cx) + c2 * (bx - ax)) / dd;
            tris.Add((a, b, c, ux, uy, (ax - ux) * (ax - ux) + (ay - uy) * (ay - uy)));
        }
        Add(n, n + 1, n + 2);
        var bad = new List<int>();
        var edges = new Dictionary<(int, int), (int A, int B, int Count)>();
        for (int i = 0; i < n; i++)
        {
            bad.Clear();
            edges.Clear();
            for (int t = 0; t < tris.Count; t++)
            {
                var tr = tris[t];
                double dx = px[i] - tr.X, dy = py[i] - tr.Y;
                if (dx * dx + dy * dy < tr.R2 * (1 - 1e-12)) bad.Add(t);
            }
            foreach (int t in bad)
            {
                var tr = tris[t];
                foreach (var (ea, eb) in new[] { (tr.A, tr.B), (tr.B, tr.C), (tr.C, tr.A) })
                {
                    var key = (Math.Min(ea, eb), Math.Max(ea, eb));
                    edges[key] = edges.TryGetValue(key, out var e) ? (e.A, e.B, e.Count + 1) : (ea, eb, 1);
                }
            }
            for (int k = bad.Count - 1; k >= 0; k--)
            {
                tris[bad[k]] = tris[^1];
                tris.RemoveAt(tris.Count - 1);
            }
            foreach (var e in edges.Values)
                if (e.Count == 1) Add(e.A, e.B, i);
        }
        var result = new List<(int, int, int)>();
        foreach (var t in tris)
            if (t.A < n && t.B < n && t.C < n) result.Add((t.A, t.B, t.C));
        return result;
    }
}
