using System;
using System.Collections.Generic;

namespace VoronoiDestruction {
    public readonly struct Double2 {
        public readonly double x;
        public readonly double y;

        public Double2(double x, double y) {
            this.x = x;
            this.y = y;
        }

        public static Double2 operator +(Double2 a, Double2 b) => new Double2(a.x + b.x, a.y + b.y);
        public static Double2 operator -(Double2 a, Double2 b) => new Double2(a.x - b.x, a.y - b.y);
        public static Double2 operator *(Double2 a, double s) => new Double2(a.x * s, a.y * s);
    }

    public struct DelaunayTriangle {
        public int a, b, c;
        public Double2 circumcenter;
        public double radiusSq;
    }

    // Bowyer-Watson: insert points one at a time, remove every triangle whose
    // circumcircle contains the new point, then re-fill that hole with triangles
    // fanned from the new point. O(n^2) here, which is fine for load-time fracture.
    public static class Delaunay2D {
        public static List<DelaunayTriangle> Triangulate(IReadOnlyList<Double2> input) {
            int n = input.Count;
            var points = new List<Double2>(n + 3);
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;

            for (int i = 0; i < n; i++) {
                Double2 p = input[i];
                points.Add(p);
                minX = Math.Min(minX, p.x);
                minY = Math.Min(minY, p.y);
                maxX = Math.Max(maxX, p.x);
                maxY = Math.Max(maxY, p.y);
            }

            // Super triangle that contains every point. Removed at the end.
            double delta = Math.Max(maxX - minX, maxY - minY) * 10.0;
            double midX = (minX + maxX) * 0.5;
            double midY = (minY + maxY) * 0.5;
            points.Add(new Double2(midX - 20.0 * delta, midY - delta));
            points.Add(new Double2(midX, midY + 20.0 * delta));
            points.Add(new Double2(midX + 20.0 * delta, midY - delta));

            var triangles = new List<DelaunayTriangle> { Make(points, n, n + 1, n + 2) };
            var bad = new List<int>();
            var edges = new List<(int a, int b)>();

            for (int i = 0; i < n; i++) {
                Double2 p = points[i];
                bad.Clear();
                edges.Clear();

                for (int t = 0; t < triangles.Count; t++) {
                    double dx = p.x - triangles[t].circumcenter.x;
                    double dy = p.y - triangles[t].circumcenter.y;
                    if (dx * dx + dy * dy < triangles[t].radiusSq) {
                        bad.Add(t);
                    }
                }

                // The hole's boundary = edges that belong to exactly one bad triangle.
                foreach (int t in bad) {
                    ToggleEdge(edges, triangles[t].a, triangles[t].b);
                    ToggleEdge(edges, triangles[t].b, triangles[t].c);
                    ToggleEdge(edges, triangles[t].c, triangles[t].a);
                }

                for (int k = bad.Count - 1; k >= 0; k--) {
                    int last = triangles.Count - 1;
                    triangles[bad[k]] = triangles[last];
                    triangles.RemoveAt(last);
                }

                foreach (var edge in edges) {
                    triangles.Add(Make(points, edge.a, edge.b, i));
                }
            }

            triangles.RemoveAll(t => t.a >= n || t.b >= n || t.c >= n || t.radiusSq == double.MaxValue);
            return triangles;
        }

        private static void ToggleEdge(List<(int a, int b)> edges, int a, int b) {
            for (int i = 0; i < edges.Count; i++) {
                if ((edges[i].a == a && edges[i].b == b) || (edges[i].a == b && edges[i].b == a)) {
                    edges.RemoveAt(i);
                    return;
                }
            }

            edges.Add((a, b));
        }

        private static DelaunayTriangle Make(List<Double2> points, int a, int b, int c) {
            Double2 pa = points[a], pb = points[b], pc = points[c];
            double d = 2.0 * (pa.x * (pb.y - pc.y) + pb.x * (pc.y - pa.y) + pc.x * (pa.y - pb.y));
            var triangle = new DelaunayTriangle { a = a, b = b, c = c };

            if (Math.Abs(d) < 1e-18) {
                // Collinear: treat as "contains everything" so the next insertion replaces it.
                triangle.circumcenter = new Double2((pa.x + pb.x + pc.x) / 3.0, (pa.y + pb.y + pc.y) / 3.0);
                triangle.radiusSq = double.MaxValue;
                return triangle;
            }

            double a2 = pa.x * pa.x + pa.y * pa.y;
            double b2 = pb.x * pb.x + pb.y * pb.y;
            double c2 = pc.x * pc.x + pc.y * pc.y;
            double ux = (a2 * (pb.y - pc.y) + b2 * (pc.y - pa.y) + c2 * (pa.y - pb.y)) / d;
            double uy = (a2 * (pc.x - pb.x) + b2 * (pa.x - pc.x) + c2 * (pb.x - pa.x)) / d;
            double rx = pa.x - ux, ry = pa.y - uy;

            triangle.circumcenter = new Double2(ux, uy);
            triangle.radiusSq = rx * rx + ry * ry;
            return triangle;
        }
    }
}
