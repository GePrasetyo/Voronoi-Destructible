using System;
using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    public struct VoronoiBond {
        public int a;
        public int b;
        public float length;
    }

    // Voronoi built as the dual of Delaunay:
    // 1. Circumcenters of the Delaunay triangles are the Voronoi cell corners.
    // 2. A seed's cell is the circumcenters of the triangles around it, in angular order.
    // 3. Each cell is clipped to the wall rectangle.
    // 4. Two seeds that share a Delaunay edge share a cell edge, which becomes a bond.
    public static class Voronoi2D {
        private const double Epsilon = 1e-5;

        public static Vector2[][] ComputeCells(IReadOnlyList<Vector2> seeds, Rect bounds, List<VoronoiBond> bonds) {
            int n = seeds.Count;
            bonds.Clear();
            if (n == 0) {
                return new Vector2[0][];
            }

            var points = new List<Double2>(n + 4);
            for (int i = 0; i < n; i++) {
                points.Add(new Double2(seeds[i].x, seeds[i].y));
            }

            // Far "ghost" points make every real seed interior, so every real cell is closed.
            // They are far enough away that inside the bounds a real seed is always nearer.
            double far = Math.Max(bounds.width, bounds.height) * 10.0;
            var center = new Double2(bounds.center.x, bounds.center.y);
            points.Add(center + new Double2(-far, -far));
            points.Add(center + new Double2(far, -far));
            points.Add(center + new Double2(far, far));
            points.Add(center + new Double2(-far, far));

            List<DelaunayTriangle> triangles = Delaunay2D.Triangulate(points);

            var around = new List<int>[n];
            for (int i = 0; i < n; i++) {
                around[i] = new List<int>(8);
            }

            var edgeTriangles = new Dictionary<long, (int first, int second)>();
            for (int t = 0; t < triangles.Count; t++) {
                DelaunayTriangle triangle = triangles[t];
                AddAround(around, n, triangle.a, t);
                AddAround(around, n, triangle.b, t);
                AddAround(around, n, triangle.c, t);
                RecordEdge(edgeTriangles, n, triangle.a, triangle.b, t);
                RecordEdge(edgeTriangles, n, triangle.b, triangle.c, t);
                RecordEdge(edgeTriangles, n, triangle.c, triangle.a, t);
            }

            var cells = new Vector2[n][];
            var polygon = new List<Double2>(16);
            for (int i = 0; i < n; i++) {
                Double2 seed = points[i];
                polygon.Clear();
                foreach (int t in around[i]) {
                    polygon.Add(triangles[t].circumcenter);
                }

                polygon.Sort((p, q) => Math.Atan2(p.y - seed.y, p.x - seed.x).CompareTo(Math.Atan2(q.y - seed.y, q.x - seed.x)));
                cells[i] = ClipToRect(polygon, bounds);
            }

            foreach (var pair in edgeTriangles) {
                if (pair.Value.second < 0) {
                    continue;
                }

                double length = ClippedLength(triangles[pair.Value.first].circumcenter, triangles[pair.Value.second].circumcenter, bounds);
                if (length < Epsilon) {
                    continue;
                }

                bonds.Add(new VoronoiBond { a = (int)(pair.Key / n), b = (int)(pair.Key % n), length = (float)length });
            }

            return cells;
        }

        private static void AddAround(List<int>[] around, int n, int vertex, int triangle) {
            if (vertex < n) {
                around[vertex].Add(triangle);
            }
        }

        private static void RecordEdge(Dictionary<long, (int first, int second)> edges, int n, int a, int b, int triangle) {
            if (a >= n || b >= n) {
                return;
            }

            long key = (long)Math.Min(a, b) * n + Math.Max(a, b);
            if (edges.TryGetValue(key, out var value)) {
                edges[key] = (value.first, triangle);
            } else {
                edges[key] = (triangle, -1);
            }
        }

        // Sutherland-Hodgman against the four sides of the rectangle.
        private static Vector2[] ClipToRect(List<Double2> polygon, Rect r) {
            List<Double2> clipped = ClipHalfPlane(polygon, p => p.x - r.xMin);
            clipped = ClipHalfPlane(clipped, p => r.xMax - p.x);
            clipped = ClipHalfPlane(clipped, p => p.y - r.yMin);
            clipped = ClipHalfPlane(clipped, p => r.yMax - p.y);

            var result = new List<Vector2>(clipped.Count);
            foreach (Double2 p in clipped) {
                var v = new Vector2((float)p.x, (float)p.y);
                if (result.Count == 0 || (result[result.Count - 1] - v).sqrMagnitude > Epsilon * Epsilon) {
                    result.Add(v);
                }
            }

            if (result.Count > 1 && (result[0] - result[result.Count - 1]).sqrMagnitude <= Epsilon * Epsilon) {
                result.RemoveAt(result.Count - 1);
            }

            return result.ToArray();
        }

        private static List<Double2> ClipHalfPlane(List<Double2> input, Func<Double2, double> inside) {
            var output = new List<Double2>(input.Count + 2);
            for (int i = 0; i < input.Count; i++) {
                Double2 a = input[i];
                Double2 b = input[(i + 1) % input.Count];
                double da = inside(a);
                double db = inside(b);

                if (da >= 0) {
                    output.Add(a);
                }

                if ((da >= 0) != (db >= 0)) {
                    output.Add(a + (b - a) * (da / (da - db)));
                }
            }

            return output;
        }

        // Liang-Barsky: length of the part of segment p0-p1 that lies inside the rectangle.
        private static double ClippedLength(Double2 p0, Double2 p1, Rect r) {
            double t0 = 0, t1 = 1;
            double dx = p1.x - p0.x;
            double dy = p1.y - p0.y;

            if (!ClipParam(-dx, p0.x - r.xMin, ref t0, ref t1) ||
                !ClipParam(dx, r.xMax - p0.x, ref t0, ref t1) ||
                !ClipParam(-dy, p0.y - r.yMin, ref t0, ref t1) ||
                !ClipParam(dy, r.yMax - p0.y, ref t0, ref t1)) {
                return 0;
            }

            return (t1 - t0) * Math.Sqrt(dx * dx + dy * dy);
        }

        private static bool ClipParam(double p, double q, ref double t0, ref double t1) {
            if (Math.Abs(p) < 1e-12) {
                return q >= 0;
            }

            double t = q / p;
            if (p < 0) {
                if (t > t1) {
                    return false;
                }

                if (t > t0) {
                    t0 = t;
                }
            } else {
                if (t < t0) {
                    return false;
                }

                if (t < t1) {
                    t1 = t;
                }
            }

            return true;
        }
    }
}
