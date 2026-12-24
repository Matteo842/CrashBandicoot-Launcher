// Mirror the half: a model cut at the 4:3 edge (a rock, a column) is completed with its own
// mirror image. The cut is found from the model's open sides (the plane most of them lie
// on), the model is reflected across it, and the reflected corners that sit on the cut are
// pinned to the real ones (the two halves join exactly). The reflected triangles are offered
// as green puzzle pieces with the twin's picking (click, box, Enter).
using System.Numerics;

namespace WideEditor;

sealed partial class Editor
{
    /// <summary>The mirror (own thread): reads only the level and the copies in <paramref name="s"/>.</summary>
    static TwinSearch MirrorCompute(TwinSearch s, TwinPool? pool, float reach, bool behind, Dictionary<VKey, Vector3> selRgb)
    {
        s.P = pool ?? BuildTwinPool(s.Level);
        s.Gone = new bool[s.Pool.Count];
        foreach (var r in s.Removed)
            if (s.P.Index.TryGetValue(r, out int gi)) s.Gone[gi] = true;

        // The model: the selection; a small one grows through shared corners over triangles
        // with the same textures (the rock, not the grass it stands on).
        var model = new List<TwinTri>(s.Sel);
        var inModel = new HashSet<(string, int)>(s.Sel.Select(t => (t.M.Name, t.Poly)));
        var selSize = s.SelMax - s.SelMin;
        float R = reach * Math.Max(1500, Math.Max(selSize.X, Math.Max(selSize.Y, selSize.Z)));
        var selC = (s.SelMin + s.SelMax) / 2;
        if (s.Sel.Count < 4)
        {
            var queue = new Queue<TwinTri>(s.Sel);
            while (queue.Count > 0 && model.Count < 3000)
            {
                var t = queue.Dequeue();
                if (!s.P.CornerMaps.TryGetValue(t.M, out var corners)) continue;
                foreach (var p in t.P)
                {
                    if (!corners.TryGetValue(KeyOf(p), out var list)) continue;
                    foreach (int j in list)
                    {
                        var c = s.Pool[j];
                        if (s.Gone[j] || !s.SelMats.Contains(c.Sig.Mat) || Vector3.Distance(c.C, selC) > R || !inModel.Add((c.M.Name, c.Poly))) continue;
                        model.Add(c);
                        queue.Enqueue(c);
                    }
                }
            }
        }
        s.Sel = model;
        s.SelMin = new(float.MaxValue);
        s.SelMax = new(float.MinValue);
        foreach (var t in model)
            foreach (var p in t.P) { s.SelMin = Vector3.Min(s.SelMin, p); s.SelMax = Vector3.Max(s.SelMax, p); }
        var size = s.SelMax - s.SelMin;
        float modelSize = Math.Max(size.X, Math.Max(size.Y, size.Z));
        var pieceIdx = new List<int>();
        foreach (var t in model)
            if (s.P.Index.TryGetValue((t.M.Name, t.Poly), out int pi) && ReferenceEquals(s.Pool[pi], t)) pieceIdx.Add(pi);

        // The cut: open sides of the model (on its own triangles' sides, nothing beyond).
        FindHoles(s, 30);
        var cut = new List<(Vector3 A, Vector3 B)>();
        foreach (var (a, b) in s.Holes)
            foreach (var t in model)
            {
                bool on = false;
                for (int k = 0; k < 3 && !on; k++) on = Covered(t.P[k], t.P[(k + 1) % 3], a, b) != null;
                if (on) { cut.Add((a, b)); break; }
            }
        s.Holes = cut;
        if (cut.Count < 2)
        {
            s.Message = T($"The model ({model.Count} triangles) has no open edges: nothing to mirror. If this is only "
                + "a part of it, select it all (L or box).",
                $"Il modello ({model.Count} triangoli) non ha bordi aperti: niente da specchiare. Se è solo un pezzo, selezionalo tutto (L o rettangolo).");
            return s;
        }

        // Plane most of the cut lies on (RANSAC on the side ends, length-weighted), refined.
        var ends = cut.SelectMany(c => new[] { c.A, c.B }).ToList();
        float tol = Math.Max(24, 0.08f * modelSize);
        var rnd = new Random(1);
        // The model's surface direction (flat pieces: the cut stands up from it).
        var area = model.Select(t => Vector3.Cross(t.P[1] - t.P[0], t.P[2] - t.P[0]).Length() / 2).ToArray();
        float areaSum = Math.Max(1e-3f, area.Sum());
        var mn = Vector3.Zero;
        foreach (var t in model)
        {
            var nt = Vector3.Cross(t.P[1] - t.P[0], t.P[2] - t.P[0]);
            mn += Vector3.Dot(nt, mn) < 0 ? -nt : nt;
        }
        mn = mn.LengthSquared() > 1 ? Vector3.Normalize(mn) : Vector3.UnitY;
        // Cut length on the plane times how much of the model is on one side of it (the plane
        // of a flat piece itself holds the whole cut but has the model on neither side).
        float Score(Vector3 c, Vector3 n)
        {
            float sc = 0;
            foreach (var (a, b) in cut)
                if (MathF.Abs(Vector3.Dot(a - c, n)) <= tol && MathF.Abs(Vector3.Dot(b - c, n)) <= tol) sc += Vector3.Distance(a, b);
            if (sc <= 0) return 0;
            float side = 0;
            for (int i = 0; i < model.Count; i++)
            {
                float d = Vector3.Dot(model[i].C - c, n);
                if (MathF.Abs(d) > 0.5f * tol) side += MathF.Sign(d) * area[i];
            }
            return sc * MathF.Abs(side) / areaSum;
        }
        var cands = new List<(Vector3 C, Vector3 N, float Score)>();
        void Try(Vector3 c, Vector3 n)
        {
            if (n.LengthSquared() < 1e-8f) return;
            n = Vector3.Normalize(n);
            float sc = Score(c, n);
            if (sc > 0) cands.Add((c, n, sc));
        }
        for (int it = 0; it < 400; it++)
        {
            var p0 = ends[rnd.Next(ends.Count)];
            var p1 = ends[rnd.Next(ends.Count)];
            var p2 = ends[rnd.Next(ends.Count)];
            // The 4:3 cut stands up (the screen edge seen by a level camera): only upright planes,
            // else the open rim at the foot of a rock wins and the copy goes underground.
            var d = p1 - p0;
            d.Y = 0;
            if (d.LengthSquared() < 16) d = new Vector3(p2.X - p0.X, 0, p2.Z - p0.Z);
            if (d.LengthSquared() < 16) continue;
            Try(p0, new Vector3(-d.Z, 0, d.X));
        }
        // Up to 4 different planes, best first: the user flips through them with < >.
        var planes = new List<(Vector3 C, Vector3 N)>();
        foreach (var (c, n, sc) in cands.OrderByDescending(x => x.Score))
        {
            var (rc, rn) = (c, n);
            var inl = ends.Where(p => MathF.Abs(Vector3.Dot(p - c, n)) <= tol).ToList();
            if (inl.Count >= 3 && SmallestAxis(inl) is var (pc, pn) && MathF.Abs(Vector3.Dot(pn, n)) > 0.7f)
            {
                pn.Y = 0;
                if (pn.LengthSquared() > 0.25f)
                {
                    pn = Vector3.Normalize(pn);
                    if (Score(pc, pn) >= 0.9f * sc) (rc, rn) = (pc, Vector3.Dot(pn, n) < 0 ? -pn : pn);
                }
            }
            if (planes.Any(q => MathF.Abs(Vector3.Dot(q.N, rn)) > 0.966f && MathF.Abs(Vector3.Dot(rc - q.C, q.N)) < 2 * tol)) continue;
            planes.Add((rc, rn));
            if (planes.Count == 4) break;
        }
        if (planes.Count == 0)
        {
            // All the open sides in one line: the plane through it facing away from the model.
            var a = cut.MaxBy(c => Vector3.Distance(c.A, c.B));
            var dir = Vector3.Normalize(a.B - a.A);
            var mc = model.Aggregate(Vector3.Zero, (acc, t) => acc + t.C) / model.Count;
            var away = mc - a.A;
            away -= dir * Vector3.Dot(away, dir);
            if (away.LengthSquared() < 1) { s.Message = T("Cannot find where the model is cut.",
                "Non trovo il taglio del modello."); return s; }
            planes.Add((a.A, Vector3.Normalize(away)));
        }

        // Corners on the cut stay where they are when reflected (seam closed).
        var cutCorners = new HashSet<VKey>();
        foreach (var (a, b) in cut) { cutCorners.Add(KeyOf(a)); cutCorners.Add(KeyOf(b)); }
        foreach (var t in model)
            for (int k = 0; k < 3; k++)
                if (cutCorners.Contains(KeyOf(t.P[k]))) continue;
                else foreach (var (a, b) in cut)
                        if (SegDist2(t.P[k], a, b) < 4) { cutCorners.Add(KeyOf(t.P[k])); break; }
        bool OnFace(Vector3 c)
        {
            if (!s.SurfGrid.TryGetValue(SurfCellOf(c), out var list)) return false;
            foreach (int i in list)
                if (PointOnTri(s.Surf[i], c)) return true;
            return false;
        }
        var near = new List<int>();
        int[] src = [0, 2, 1];
        foreach (var (C0, N) in planes)
        {
            float Side(Vector3 p) => Vector3.Dot(p - C0, N);
            float side = 0;
            foreach (var t in model) side += Side(t.C);
            float sgn = side >= 0 ? 1 : -1;
            Vector3 Reflect(Vector3 p)
            {
                float d = Side(p);
                if (cutCorners.Contains(KeyOf(p)) && MathF.Abs(d) <= tol) return p;
                return p - 2 * d * N;
            }
            var made = new List<UserTri>();
            foreach (var t in model)
            {
                // Only the model's own side is mirrored.
                if (sgn * Side(t.C) < -0.5f * tol) continue;
                Vector3[] q = [Reflect(t.P[0]), Reflect(t.P[2]), Reflect(t.P[1])];
                if (Vector3.Cross(q[1] - q[0], q[2] - q[0]).LengthSquared() < 1) continue;
                if (s.AtPiece(q, near) || OnFace((q[0] + q[1] + q[2]) / 3)) continue;
                Vector3 Rgb(int k)
                {
                    if (selRgb.TryGetValue(KeyOf(t.P[src[k]]), out var c)) return c;
                    return s.P.Index.TryGetValue((t.M.Name, t.Poly), out int pi) && ReferenceEquals(s.Pool[pi], t)
                        ? t.M.Rgb[t.M.Tri[t.Poly * 3 + src[k]]] : new Vector3(128);
                }
                made.Add(new UserTri
                {
                    Mesh = t.M.Name, Poly = t.Poly, Behind = behind,
                    V = [.. Enumerable.Range(0, 3).Select(k => new EdVertex { Pos = q[k], Uv = t.UvF[src[k]], Rgb = Rgb(k) })],
                });
            }
            if (made.Count == 0) continue;
            s.Hyps.Add(new TwinHyp
            {
                Fill = true, Add = made, Piece = pieceIdx, MirrorN = N, MirrorC = C0,
                FillTitle = T("Mirrored half", "Metà specchiata"),
                FillNote = T($"model of {model.Count} triangles, cut {s.Hyps.Count + 1} of {planes.Count} ({cut.Count} open "
                    + "edges, orange)",
                    $"modello di {model.Count} triangoli, taglio {s.Hyps.Count + 1} di {planes.Count} ({cut.Count} bordi aperti, arancio)"),
            });
        }
        if (s.Hyps.Count == 0)
            s.Message = T($"Mirroring the model ({model.Count} triangles) adds nothing new: the other half is already "
                + "there, or the cut is not straight.",
                $"Specchiando il modello ({model.Count} triangoli) non esce niente di nuovo: l'altra metà c'è già, o il taglio non è dritto.");
        return s;
    }

    /// <summary>Centre and the direction the points spread least along (plane normal).</summary>
    static (Vector3 C, Vector3 N)? SmallestAxis(List<Vector3> pts)
    {
        var c = pts.Aggregate(Vector3.Zero, (a, p) => a + p) / pts.Count;
        double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        foreach (var p in pts)
        {
            var d = p - c;
            xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z;
            yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z;
        }
        // Inverse iteration on the covariance (shifted a little: a flat set is singular).
        double eps = (xx + yy + zz) * 1e-4 + 1e-6;
        double a = xx + eps, b = xy, cc = xz, d2 = yy + eps, e = yz, f = zz + eps;
        double det = a * (d2 * f - e * e) - b * (b * f - e * cc) + cc * (b * e - d2 * cc);
        if (Math.Abs(det) < 1e-12) return null;
        double i00 = (d2 * f - e * e) / det, i01 = (cc * e - b * f) / det, i02 = (b * e - cc * d2) / det;
        double i11 = (a * f - cc * cc) / det, i12 = (b * cc - a * e) / det, i22 = (a * d2 - b * b) / det;
        double vx = 0.3, vy = 0.5, vz = 0.8;
        for (int it = 0; it < 40; it++)
        {
            double nx = i00 * vx + i01 * vy + i02 * vz, ny = i01 * vx + i11 * vy + i12 * vz, nz = i02 * vx + i12 * vy + i22 * vz;
            double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (l < 1e-30) return null;
            vx = nx / l; vy = ny / l; vz = nz / l;
        }
        return (c, new Vector3((float)vx, (float)vy, (float)vz));
    }
}
