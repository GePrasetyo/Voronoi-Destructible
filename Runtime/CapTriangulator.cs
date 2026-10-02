using System;
using System.Collections.Generic;

namespace VoronoiDestruction {
    // Fills the cross-section a cut leaves in a mesh: closed loops on one plane, where a loop
    // inside another loop is a hole (even-odd). Each hole is bridged into the loop around it,
    // then the result is ear-clipped. Triangles come out counter-clockwise.
    public static class CapTriangulator {
        private const double Epsilon = 1e-14;

        // loops: closed loops as indices into points, any winding. Writes nothing and returns
        // false if a polygon can't be triangulated (self-intersecting or touching loops).
        public static bool Triangulate(IReadOnlyList<Double2> points, List<List<int>> loops, List<int> triangles) {
            int count = loops.Count;
            var areas = new double[count];
            for (int i = 0; i < count; i++) {
                areas[i] = SignedArea(points, loops[i]);
            }

            // Depth = how many loops contain this one; the smallest of them is its parent.
            var depth = new int[count];
            var parent = new int[count];
            for (int i = 0; i < count; i++) {
                parent[i] = -1;
                Double2 probe = points[loops[i][0]];
                for (int j = 0; j < count; j++) {
                    if (j == i || Math.Abs(areas[j]) <= Math.Abs(areas[i]) || !Contains(points, loops[j], probe)) {
                        continue;
                    }

                    depth[i]++;
                    if (parent[i] < 0 || Math.Abs(areas[j]) < Math.Abs(areas[parent[i]])) {
                        parent[i] = j;
                    }
                }
            }

            var result = new List<int>();
            var holes = new List<List<int>>();
            for (int i = 0; i < count; i++) {
                if (depth[i] % 2 != 0 || Math.Abs(areas[i]) < Epsilon) {
                    continue;
                }

                List<int> outer = Oriented(loops[i], areas[i], true);
                holes.Clear();
                for (int j = 0; j < count; j++) {
                    if (parent[j] == i && depth[j] == depth[i] + 1 && Math.Abs(areas[j]) >= Epsilon) {
                        holes.Add(Oriented(loops[j], areas[j], false));
                    }
                }

                if (!BridgeHoles(points, outer, holes) || !EarClip(points, outer, result)) {
                    return false;
                }
            }

            triangles.AddRange(result);
            return true;
        }

        public static double SignedArea(IReadOnlyList<Double2> points, List<int> loop) {
            double twice = 0;
            for (int i = 0; i < loop.Count; i++) {
                Double2 a = points[loop[i]];
                Double2 b = points[loop[(i + 1) % loop.Count]];
                twice += a.x * b.y - b.x * a.y;
            }

            return twice * 0.5;
        }

        private static List<int> Oriented(List<int> loop, double area, bool counterClockwise) {
            var copy = new List<int>(loop);
            if (area > 0 != counterClockwise) {
                copy.Reverse();
            }

            return copy;
        }

        private static bool Contains(IReadOnlyList<Double2> points, List<int> loop, Double2 p) {
            bool inside = false;
            for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++) {
                Double2 a = points[loop[i]];
                Double2 b = points[loop[j]];
                if ((a.y > p.y) != (b.y > p.y) && p.x < a.x + (p.y - a.y) * (b.x - a.x) / (b.y - a.y)) {
                    inside = !inside;
                }
            }

            return inside;
        }

        // Eberly, "Triangulation by Ear Clipping": from the hole's rightmost vertex M, cast a ray
        // to +x, take the nearest outer edge it hits, and connect M to a vertex of the outer loop
        // that M can see. The outer loop then walks into the hole and back out along that bridge.
        private static bool BridgeHoles(IReadOnlyList<Double2> points, List<int> outer, List<List<int>> holes) {
            holes.Sort((a, b) => MaxX(points, b).CompareTo(MaxX(points, a)));
            foreach (List<int> hole in holes) {
                int m = 0;
                for (int k = 1; k < hole.Count; k++) {
                    if (points[hole[k]].x > points[hole[m]].x) {
                        m = k;
                    }
                }

                Double2 mp = points[hole[m]];
                int edge = -1;
                double hitX = double.MaxValue;
                for (int k = 0; k < outer.Count; k++) {
                    Double2 a = points[outer[k]];
                    Double2 b = points[outer[(k + 1) % outer.Count]];
                    if ((a.y > mp.y) == (b.y > mp.y)) {
                        continue;
                    }

                    double x = a.x + (mp.y - a.y) * (b.x - a.x) / (b.y - a.y);
                    if (x >= mp.x && x < hitX) {
                        hitX = x;
                        edge = k;
                    }
                }

                if (edge < 0) {
                    return false;
                }

                int next = (edge + 1) % outer.Count;
                int bridge = points[outer[edge]].x > points[outer[next]].x ? edge : next;
                var hit = new Double2(hitX, mp.y);
                foreach (int end in new[] { edge, next }) {
                    Double2 e = points[outer[end]];
                    if (e.y == mp.y && Math.Abs(e.x - hitX) < 1e-12) {
                        bridge = end;
                    }
                }

                // A reflex outer vertex inside triangle (M, hit, P) would block the view to P;
                // the one closest in angle to the ray is visible instead.
                Double2 pp = points[outer[bridge]];
                double bestAngle = double.MaxValue;
                for (int k = 0; k < outer.Count; k++) {
                    Double2 v = points[outer[k]];
                    if (k == bridge || v.x < mp.x || !IsReflex(points, outer, k) || !InTriangle(v, mp, hit, pp)) {
                        continue;
                    }

                    double angle = Math.Atan2(Math.Abs(v.y - mp.y), v.x - mp.x);
                    if (angle < bestAngle) {
                        bestAngle = angle;
                        bridge = k;
                    }
                }

                var merged = new List<int>(outer.Count + hole.Count + 2);
                for (int k = 0; k <= bridge; k++) {
                    merged.Add(outer[k]);
                }

                for (int k = 0; k <= hole.Count; k++) {
                    merged.Add(hole[(m + k) % hole.Count]);
                }

                for (int k = bridge; k < outer.Count; k++) {
                    merged.Add(outer[k]);
                }

                outer.Clear();
                outer.AddRange(merged);
            }

            return true;
        }

        private static bool EarClip(IReadOnlyList<Double2> points, List<int> polygon, List<int> triangles) {
            var ring = new List<int>(polygon);
            int i = 0;
            int misses = 0;
            while (ring.Count > 3) {
                int n = ring.Count;
                int prev = (i + n - 1) % n;
                int next = (i + 1) % n;
                if (IsEar(points, ring, prev, i, next)) {
                    triangles.Add(ring[prev]);
                    triangles.Add(ring[i]);
                    triangles.Add(ring[next]);
                    ring.RemoveAt(i);
                    i = prev < i ? prev : prev - 1;
                    misses = 0;
                    continue;
                }

                i = next;
                if (++misses < n) {
                    continue;
                }

                // No ear left: only a straight (zero-area) corner can go without changing the shape.
                int flat = -1;
                for (int k = 0; k < n && flat < 0; k++) {
                    if (Math.Abs(Corner(points, ring, (k + n - 1) % n, k, (k + 1) % n)) < Epsilon) {
                        flat = k;
                    }
                }

                if (flat < 0) {
                    return false;
                }

                ring.RemoveAt(flat);
                i = 0;
                misses = 0;
            }

            if (ring.Count == 3 && Corner(points, ring, 0, 1, 2) > Epsilon) {
                triangles.Add(ring[0]);
                triangles.Add(ring[1]);
                triangles.Add(ring[2]);
            }

            return true;
        }

        private static bool IsEar(IReadOnlyList<Double2> points, List<int> ring, int prev, int current, int next) {
            if (Corner(points, ring, prev, current, next) <= Epsilon) {
                return false;
            }

            Double2 a = points[ring[prev]], b = points[ring[current]], c = points[ring[next]];
            for (int k = 0; k < ring.Count; k++) {
                int index = ring[k];
                // Bridges repeat vertices, so compare indices, not ring positions.
                if (index == ring[prev] || index == ring[current] || index == ring[next]) {
                    continue;
                }

                if (InTriangle(points[index], a, b, c)) {
                    return false;
                }
            }

            return true;
        }

        private static bool IsReflex(IReadOnlyList<Double2> points, List<int> ring, int k) {
            int n = ring.Count;
            return Corner(points, ring, (k + n - 1) % n, k, (k + 1) % n) < 0;
        }

        private static double Corner(IReadOnlyList<Double2> points, List<int> ring, int a, int b, int c) {
            return Cross(points[ring[b]] - points[ring[a]], points[ring[c]] - points[ring[b]]);
        }

        // Inclusive test, any winding: a point on the edge of an ear blocks it.
        private static bool InTriangle(Double2 p, Double2 a, Double2 b, Double2 c) {
            double d1 = Cross(b - a, p - a);
            double d2 = Cross(c - b, p - b);
            double d3 = Cross(a - c, p - c);
            bool negative = d1 < -Epsilon || d2 < -Epsilon || d3 < -Epsilon;
            bool positive = d1 > Epsilon || d2 > Epsilon || d3 > Epsilon;
            return !(negative && positive);
        }

        private static double Cross(Double2 a, Double2 b) => a.x * b.y - a.y * b.x;

        private static double MaxX(IReadOnlyList<Double2> points, List<int> loop) {
            double max = double.MinValue;
            foreach (int index in loop) {
                max = Math.Max(max, points[index].x);
            }

            return max;
        }
    }
}
