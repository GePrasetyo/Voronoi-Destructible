using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace VoronoiDestruction {
    public readonly struct Double3 {
        public readonly double x;
        public readonly double y;
        public readonly double z;

        public Double3(double x, double y, double z) {
            this.x = x;
            this.y = y;
            this.z = z;
        }

        public static Double3 operator +(Double3 a, Double3 b) => new Double3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Double3 operator -(Double3 a, Double3 b) => new Double3(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Double3 operator -(Double3 a) => new Double3(-a.x, -a.y, -a.z);
        public static Double3 operator *(Double3 a, double s) => new Double3(a.x * s, a.y * s, a.z * s);
        public static Double3 operator /(Double3 a, double s) => new Double3(a.x / s, a.y / s, a.z / s);

        public static double Dot(Double3 a, Double3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static Double3 Cross(Double3 a, Double3 b) => new Double3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);

        public double SqrMagnitude => x * x + y * y + z * z;
        public double Magnitude => Math.Sqrt(SqrMagnitude);
        public Double3 Normalized => Magnitude > 1e-300 ? this / Magnitude : this;
    }

    // A convex mesh as a set of outward planes. Coplanar triangles share a plane group,
    // and each group keeps its triangles so surface UVs and normals can be looked up later.
    public sealed class ConvexShape {
        public sealed class PlaneGroup {
            public Double3 normal;
            public double offset;
            public readonly List<int> triangles = new List<int>();
        }

        public Double3[] vertices;
        public Vector3[] normals;
        public Vector2[] uvs;
        public int[] triangles;
        public readonly List<PlaneGroup> groups = new List<PlaneGroup>();
        public double volume;
        public Double3 min;
        public Double3 max;
        private List<int>[] triangleNeighbors;

        // Vertices are taken into scaled space (local * scale) so distances are in meters.
        public static ConvexShape FromMesh(Mesh mesh, Vector3 scale) {
            var shape = new ConvexShape();
            Vector3[] source = mesh.vertices;
            shape.normals = mesh.normals;
            shape.uvs = mesh.uv;
            shape.triangles = mesh.triangles;
            shape.vertices = new Double3[source.Length];

            Double3 center = default;
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            for (int i = 0; i < source.Length; i++) {
                var p = new Double3(source[i].x * scale.x, source[i].y * scale.y, source[i].z * scale.z);
                shape.vertices[i] = p;
                center += p;
                minX = Math.Min(minX, p.x);
                minY = Math.Min(minY, p.y);
                minZ = Math.Min(minZ, p.z);
                maxX = Math.Max(maxX, p.x);
                maxY = Math.Max(maxY, p.y);
                maxZ = Math.Max(maxZ, p.z);
            }

            center /= Math.Max(1, source.Length);
            shape.min = new Double3(minX, minY, minZ);
            shape.max = new Double3(maxX, maxY, maxZ);
            double tolerance = (shape.max - shape.min).Magnitude * 1e-6;

            int[] tris = shape.triangles;
            for (int t = 0; t < tris.Length; t += 3) {
                Double3 a = shape.vertices[tris[t]];
                Double3 b = shape.vertices[tris[t + 1]];
                Double3 c = shape.vertices[tris[t + 2]];
                Double3 cross = Double3.Cross(b - a, c - a);
                double length = cross.Magnitude;
                if (length < 1e-12) {
                    continue;
                }

                // Convex, so the outward side is the one facing away from the center.
                Double3 normal = cross / length;
                if (Double3.Dot(normal, a - center) < 0) {
                    normal = -normal;
                }

                shape.volume += Math.Abs(Double3.Dot(a - center, Double3.Cross(b - center, c - center))) / 6.0;

                double offset = Double3.Dot(normal, a);
                PlaneGroup group = null;
                foreach (PlaneGroup existing in shape.groups) {
                    if (Double3.Dot(existing.normal, normal) > 1 - 1e-9 && Math.Abs(existing.offset - offset) < tolerance) {
                        group = existing;
                        break;
                    }
                }

                if (group == null) {
                    group = new PlaneGroup { normal = normal, offset = offset };
                    shape.groups.Add(group);
                }

                group.triangles.Add(t);
            }

            shape.BuildTriangleNeighbors();
            return shape;
        }

        // Triangles sharing a vertex with `triangle` (a triangle's first index / 3).
        internal List<int> NeighborsOf(int triangle) => triangleNeighbors[triangle];

        public bool Contains(Double3 p, double margin) {
            foreach (PlaneGroup group in groups) {
                if (Double3.Dot(group.normal, p) - group.offset > -margin) {
                    return false;
                }
            }

            return true;
        }

        // Normal and UV of the original surface at a point on one of its planes. Uses the closest
        // point on the source triangles: the plane's own triangles first, then their neighbours.
        // Neighbours matter because some meshes (Unity's Sphere included) aren't perfectly convex:
        // intersecting their planes trims slivers along slightly concave edges, so a point can sit
        // a hair outside its own triangle. The plane's own triangles win ties, which keeps a face
        // from picking up UVs from the far side of a texture seam.
        public void SampleSurface(int groupIndex, Double3 p, out Vector3 normal, out Vector2 uv, out bool hasNormal, out bool hasUv) {
            PlaneGroup group = groups[groupIndex];
            int bestTriangle = group.triangles[0];
            double bestDistance = double.MaxValue;
            double bu = 1, bv = 0, bw = 0;

            foreach (int t in group.triangles) {
                ConsiderTriangle(t, p, 0, ref bestTriangle, ref bestDistance, ref bu, ref bv, ref bw);
            }

            // Almost every point lies inside its own triangle; only the rest need the neighbours.
            if (bestDistance > 1e-14) {
                foreach (int t in group.triangles) {
                    foreach (int neighbor in triangleNeighbors[t / 3]) {
                        ConsiderTriangle(neighbor, p, 1e-12, ref bestTriangle, ref bestDistance, ref bu, ref bv, ref bw);
                    }
                }
            }

            float fu = (float)bu, fv = (float)bv, fw = (float)bw;
            int ia = triangles[bestTriangle], ib = triangles[bestTriangle + 1], ic = triangles[bestTriangle + 2];

            hasNormal = normals.Length == vertices.Length;
            normal = hasNormal ? (normals[ia] * fu + normals[ib] * fv + normals[ic] * fw).normalized : Vector3.zero;
            hasUv = uvs.Length == vertices.Length;
            uv = hasUv ? uvs[ia] * fu + uvs[ib] * fv + uvs[ic] * fw : Vector2.zero;
        }

        private void ConsiderTriangle(int t, Double3 p, double mustBeCloserBy, ref int bestTriangle, ref double bestDistance, ref double bu, ref double bv, ref double bw) {
            Double3 a = vertices[triangles[t]], b = vertices[triangles[t + 1]], c = vertices[triangles[t + 2]];
            ClosestOnTriangle(p, a, b, c, out double u, out double v, out double w);
            double distance = (p - (a * u + b * v + c * w)).SqrMagnitude;
            if (distance < bestDistance - mustBeCloserBy) {
                bestDistance = distance;
                bestTriangle = t;
                bu = u;
                bv = v;
                bw = w;
            }
        }

        // Closest point on triangle abc to p, as barycentric weights (Ericson, Real-Time Collision Detection 5.1.5).
        internal static void ClosestOnTriangle(Double3 p, Double3 a, Double3 b, Double3 c, out double u, out double v, out double w) {
            Double3 ab = b - a, ac = c - a, ap = p - a;
            double d1 = Double3.Dot(ab, ap), d2 = Double3.Dot(ac, ap);
            if (d1 <= 0 && d2 <= 0) {
                u = 1; v = 0; w = 0;
                return;
            }

            Double3 bp = p - b;
            double d3 = Double3.Dot(ab, bp), d4 = Double3.Dot(ac, bp);
            if (d3 >= 0 && d4 <= d3) {
                u = 0; v = 1; w = 0;
                return;
            }

            double vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0) {
                v = d1 / (d1 - d3);
                u = 1 - v; w = 0;
                return;
            }

            Double3 cp = p - c;
            double d5 = Double3.Dot(ab, cp), d6 = Double3.Dot(ac, cp);
            if (d6 >= 0 && d5 <= d6) {
                u = 0; v = 0; w = 1;
                return;
            }

            double vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0) {
                w = d2 / (d2 - d6);
                u = 1 - w; v = 0;
                return;
            }

            double va = d3 * d6 - d5 * d4;
            if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
                w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                u = 0; v = 1 - w;
                return;
            }

            double denominator = 1.0 / (va + vb + vc);
            v = vb * denominator;
            w = vc * denominator;
            u = 1 - v - w;
        }

        // Triangles that share a vertex index. UV seams and hard edges duplicate vertices, so
        // neighbours found this way always have continuous UVs and normals with the triangle.
        private void BuildTriangleNeighbors() {
            var byVertex = new List<int>[vertices.Length];
            for (int t = 0; t < triangles.Length; t += 3) {
                for (int k = 0; k < 3; k++) {
                    (byVertex[triangles[t + k]] ??= new List<int>(8)).Add(t);
                }
            }

            triangleNeighbors = new List<int>[triangles.Length / 3];
            for (int t = 0; t < triangles.Length; t += 3) {
                var set = new HashSet<int>();
                for (int k = 0; k < 3; k++) {
                    foreach (int other in byVertex[triangles[t + k]]) {
                        if (other != t) {
                            set.Add(other);
                        }
                    }
                }

                triangleNeighbors[t / 3] = new List<int>(set);
            }
        }
    }

    public sealed class CellFace {
        // tag >= 0: shared with the cell of seed `tag` (an interior, broken face).
        // tag <= -2: lies on the shape's plane group (-tag - 2) (original surface).
        // tag == -1: the starting box (never survives once the shape planes are applied).
        public readonly List<Double3> points = new List<Double3>();
        public Double3 normal;
        public int tag;

        public bool IsSurface => tag <= -2;
        public int Group => -tag - 2;

        public double Area() {
            Double3 sum = default;
            for (int i = 1; i < points.Count - 1; i++) {
                sum += Double3.Cross(points[i] - points[0], points[i + 1] - points[0]);
            }

            return sum.Magnitude * 0.5;
        }
    }

    public enum ClipResult {
        Unchanged,
        Clipped,
        Empty
    }

    // Convex polyhedron stored as a list of polygon faces. Clipping by a plane keeps the
    // side where Dot(normal, x) <= offset and closes the cut with a new cap face.
    public sealed class ConvexCell {
        private const double Epsilon = 1e-9;
        private const double MergeDistanceSq = 1e-14;

        public readonly List<CellFace> faces = new List<CellFace>();

        // Scratch buffers reused by every clip of this cell (a cell is only ever clipped by one thread).
        private readonly List<Double3> capBuffer = new List<Double3>(32);
        private readonly List<Double3> clippedBuffer = new List<Double3>(16);
        private readonly List<Double3> uniqueBuffer = new List<Double3>(16);
        private readonly List<double> angleBuffer = new List<double>(16);

        public static ConvexCell Box(Double3 min, Double3 max) {
            var cell = new ConvexCell();
            Double3 C(int i) => new Double3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z);
            cell.AddFace(new Double3(-1, 0, 0), C(0), C(2), C(6), C(4));
            cell.AddFace(new Double3(1, 0, 0), C(1), C(5), C(7), C(3));
            cell.AddFace(new Double3(0, -1, 0), C(0), C(4), C(5), C(1));
            cell.AddFace(new Double3(0, 1, 0), C(2), C(3), C(7), C(6));
            cell.AddFace(new Double3(0, 0, -1), C(0), C(1), C(3), C(2));
            cell.AddFace(new Double3(0, 0, 1), C(4), C(6), C(7), C(5));
            return cell;
        }

        private void AddFace(Double3 normal, params Double3[] corners) {
            var face = new CellFace { normal = normal, tag = -1 };
            face.points.AddRange(corners);
            faces.Add(face);
        }

        public double MaxDistance(Double3 from) {
            double best = 0;
            foreach (CellFace face in faces) {
                foreach (Double3 p in face.points) {
                    best = Math.Max(best, (p - from).SqrMagnitude);
                }
            }

            return Math.Sqrt(best);
        }

        public ClipResult Clip(Double3 normal, double offset, int tag) {
            bool anyOutside = false, anyInside = false;
            foreach (CellFace face in faces) {
                foreach (Double3 p in face.points) {
                    double s = Double3.Dot(normal, p) - offset;
                    if (s > Epsilon) {
                        anyOutside = true;
                    } else if (s < -Epsilon) {
                        anyInside = true;
                    }
                }
            }

            if (!anyOutside) {
                return ClipResult.Unchanged;
            }

            if (!anyInside) {
                faces.Clear();
                return ClipResult.Empty;
            }

            List<Double3> cap = capBuffer;
            List<Double3> clipped = clippedBuffer;
            cap.Clear();
            for (int f = faces.Count - 1; f >= 0; f--) {
                CellFace face = faces[f];
                clipped.Clear();
                int count = face.points.Count;
                for (int k = 0; k < count; k++) {
                    Double3 a = face.points[k];
                    Double3 b = face.points[(k + 1) % count];
                    double sa = Double3.Dot(normal, a) - offset;
                    double sb = Double3.Dot(normal, b) - offset;
                    int ca = sa > Epsilon ? 1 : sa < -Epsilon ? -1 : 0;
                    int cb = sb > Epsilon ? 1 : sb < -Epsilon ? -1 : 0;

                    if (ca <= 0) {
                        AddUnique(clipped, a);
                        if (ca == 0) {
                            cap.Add(a);
                        }
                    }

                    if (ca * cb < 0) {
                        Double3 hit = a + (b - a) * (sa / (sa - sb));
                        AddUnique(clipped, hit);
                        cap.Add(hit);
                    }
                }

                if (clipped.Count > 1 && (clipped[0] - clipped[clipped.Count - 1]).SqrMagnitude < MergeDistanceSq) {
                    clipped.RemoveAt(clipped.Count - 1);
                }

                if (clipped.Count < 3) {
                    faces.RemoveAt(f);
                } else {
                    face.points.Clear();
                    face.points.AddRange(clipped);
                }
            }

            Deduplicate(cap, uniqueBuffer);
            if (uniqueBuffer.Count >= 3) {
                SortAround(uniqueBuffer, normal, angleBuffer);
                var capFace = new CellFace { normal = normal, tag = tag };
                capFace.points.AddRange(uniqueBuffer);
                faces.Add(capFace);
            }

            return faces.Count >= 4 ? ClipResult.Clipped : ClipResult.Empty;
        }

        public double VolumeAndCentroid(out Double3 centroid) {
            Double3 reference = default;
            int count = 0;
            foreach (CellFace face in faces) {
                foreach (Double3 p in face.points) {
                    reference += p;
                    count++;
                }
            }

            reference /= Math.Max(1, count);
            double volume = 0;
            Double3 weighted = default;
            foreach (CellFace face in faces) {
                for (int i = 1; i < face.points.Count - 1; i++) {
                    Double3 a = face.points[0], b = face.points[i], c = face.points[i + 1];
                    double tetra = Math.Abs(Double3.Dot(a - reference, Double3.Cross(b - reference, c - reference))) / 6.0;
                    volume += tetra;
                    weighted += (reference + a + b + c) * (tetra * 0.25);
                }
            }

            centroid = volume > 1e-18 ? weighted / volume : reference;
            return volume;
        }

        private static void AddUnique(List<Double3> points, Double3 p) {
            if (points.Count == 0 || (points[points.Count - 1] - p).SqrMagnitude > MergeDistanceSq) {
                points.Add(p);
            }
        }

        private static void Deduplicate(List<Double3> points, List<Double3> unique) {
            unique.Clear();
            foreach (Double3 p in points) {
                bool seen = false;
                foreach (Double3 q in unique) {
                    if ((p - q).SqrMagnitude < MergeDistanceSq) {
                        seen = true;
                        break;
                    }
                }

                if (!seen) {
                    unique.Add(p);
                }
            }
        }

        // Insertion sort by angle around the centroid: cap polygons only have a handful of points.
        private static void SortAround(List<Double3> points, Double3 normal, List<double> angles) {
            Double3 center = default;
            foreach (Double3 p in points) {
                center += p;
            }

            center /= points.Count;
            Double3 u = (points[0] - center).Normalized;
            Double3 v = Double3.Cross(normal, u);
            angles.Clear();
            foreach (Double3 p in points) {
                angles.Add(Math.Atan2(Double3.Dot(p - center, v), Double3.Dot(p - center, u)));
            }

            for (int i = 1; i < points.Count; i++) {
                double angle = angles[i];
                Double3 point = points[i];
                int j = i - 1;
                while (j >= 0 && angles[j] > angle) {
                    angles[j + 1] = angles[j];
                    points[j + 1] = points[j];
                    j--;
                }

                angles[j + 1] = angle;
                points[j + 1] = point;
            }
        }
    }

    // 3D Voronoi restricted to a convex shape: each cell starts as a box, is cut by the
    // halfway plane toward every other seed, then by the shape's own surface planes.
    public static class ConvexVoronoi3D {
        public static ConvexCell[] ComputeCells(IReadOnlyList<Double3> seeds, ConvexShape shape) {
            int n = seeds.Count;
            var cells = new ConvexCell[n];
            Double3 padding = (shape.max - shape.min) * 0.01 + new Double3(1e-4, 1e-4, 1e-4);

            // Cells don't depend on each other, so they're built in parallel. A cell's math is the
            // same whichever thread runs it, so the result stays deterministic.
            Parallel.For(0, n, i => cells[i] = ComputeCell(i, seeds, shape, shape.min - padding, shape.max + padding));
            return cells;
        }

        // Plain Voronoi cells inside a box, for shapes that aren't convex: the caller clips its own
        // geometry against each cell's bisector faces (tag >= 0). Box faces keep tag -1.
        public static ConvexCell[] ComputeCells(IReadOnlyList<Double3> seeds, Double3 min, Double3 max) {
            var cells = new ConvexCell[seeds.Count];
            Parallel.For(0, seeds.Count, i => cells[i] = ComputeCell(i, seeds, null, min, max));
            return cells;
        }

        private static ConvexCell ComputeCell(int index, IReadOnlyList<Double3> seeds, ConvexShape shape, Double3 boxMin, Double3 boxMax) {
            int n = seeds.Count;
            Double3 seed = seeds[index];
            ConvexCell cell = ConvexCell.Box(boxMin, boxMax);

            // Bisector planes, nearest seed first: the cell shrinks fast, and once a seed is more
            // than twice the cell's radius away, no remaining seed can cut it.
            var others = new int[n - 1];
            var distances = new double[n - 1];
            for (int j = 0, k = 0; j < n; j++) {
                if (j != index) {
                    others[k] = j;
                    distances[k] = (seeds[j] - seed).SqrMagnitude;
                    k++;
                }
            }

            Array.Sort(distances, others);
            double radius = cell.MaxDistance(seed);
            for (int k = 0; k < others.Length; k++) {
                double distance = Math.Sqrt(distances[k]);
                if (distance * 0.5 > radius) {
                    break;
                }

                if (distance < 1e-12) {
                    continue;
                }

                int j = others[k];
                Double3 normal = (seeds[j] - seed) / distance;
                ClipResult result = cell.Clip(normal, Double3.Dot(normal, (seed + seeds[j]) * 0.5), j);
                if (result == ClipResult.Empty) {
                    cell.faces.Clear();
                    return cell;
                }

                if (result == ClipResult.Clipped) {
                    radius = cell.MaxDistance(seed);
                }
            }

            if (shape == null) {
                return cell;
            }

            // Shape planes, nearest first, with the same early exit: every point of the cell is
            // within `radius` of the seed, so a plane deeper than that can't cut it, and neither
            // can any plane after it. Interior cells skip almost all of a sphere's 768 planes.
            int planeCount = shape.groups.Count;
            var planes = new int[planeCount];
            var depths = new double[planeCount];
            for (int g = 0; g < planeCount; g++) {
                planes[g] = g;
                depths[g] = shape.groups[g].offset - Double3.Dot(shape.groups[g].normal, seed);
            }

            Array.Sort(depths, planes);
            for (int k = 0; k < planeCount; k++) {
                if (depths[k] > radius) {
                    break;
                }

                ConvexShape.PlaneGroup plane = shape.groups[planes[k]];
                ClipResult result = cell.Clip(plane.normal, plane.offset, -(planes[k] + 2));
                if (result == ClipResult.Empty) {
                    cell.faces.Clear();
                    return cell;
                }

                if (result == ClipResult.Clipped) {
                    radius = cell.MaxDistance(seed);
                }
            }

            return cell;
        }
    }
}
