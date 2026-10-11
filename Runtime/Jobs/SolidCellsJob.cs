using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace VoronoiDestruction.Jobs {
    // One face of a cell while it is being cut: a convex polygon whose points sit at [start, start + count) of the cell's
    // point list. tag >= 0: shared with the cell of seed `tag`; tag <= -2: on the shape's plane group (-tag - 2); -1: the
    // starting box.
    internal struct CellFaceHeader {
        public double3 normal;
        public int tag;
        public int start;
        public int count;
    }

    // A plane of the shape's surface (a group of coplanar source triangles).
    internal struct ShapePlane {
        public double3 normal;
        public double offset;
    }

    // The 3D Voronoi cell of every seed restricted to a convex shape, one cell per index, on worker threads. The same cut
    // as ConvexCell/ConvexVoronoi3D: start from a box, cut by the halfway plane toward every other seed (nearest first),
    // then by the shape's own planes (nearest first), with the same early exits. Strict float mode and index tie-breaks
    // keep the result identical on every platform, so peers fracture into the same chunks.
    //
    // Output, per cell index, in `cells`: the face count, then per face its normal, tag, point count and points.
    [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.Standard)]
    internal struct SolidCellsJob : IJobParallelFor {
        private const double Epsilon = 1e-9;
        private const double MergeDistanceSq = 1e-14;

        [ReadOnly] public NativeArray<double3> seeds;
        [ReadOnly] public NativeArray<ShapePlane> planes;
        public double3 boxMin;
        public double3 boxMax;
        public NativeStream.Writer cells;

        public void Execute(int index) {
            var cell = new CellBuilder(Allocator.Temp);
            ComputeCell(index, ref cell);

            cells.BeginForEachIndex(index);
            cells.Write(cell.faces.Length);
            for (int f = 0; f < cell.faces.Length; f++) {
                CellFaceHeader face = cell.faces[f];
                cells.Write(face.normal);
                cells.Write(face.tag);
                cells.Write(face.count);
                for (int k = 0; k < face.count; k++) {
                    cells.Write(cell.points[face.start + k]);
                }
            }

            cells.EndForEachIndex();
            cell.Dispose();
        }

        private void ComputeCell(int index, ref CellBuilder cell) {
            int n = seeds.Length;
            double3 seed = seeds[index];
            cell.Box(boxMin, boxMax);

            // Bisector planes, nearest seed first: once a seed is more than twice the cell's radius away, no remaining seed can cut it.
            var others = new NativeArray<SortKey>(n - 1, Allocator.Temp);
            for (int j = 0, k = 0; j < n; j++) {
                if (j != index) {
                    others[k++] = new SortKey { value = math.lengthsq(seeds[j] - seed), index = j };
                }
            }

            others.Sort();
            double radius = cell.MaxDistance(seed);
            for (int k = 0; k < others.Length; k++) {
                double distance = math.sqrt(others[k].value);
                if (distance * 0.5 > radius) {
                    break;
                }

                if (distance < 1e-12) {
                    continue;
                }

                int j = others[k].index;
                double3 normal = (seeds[j] - seed) / distance;
                ClipResult result = cell.Clip(normal, math.dot(normal, (seed + seeds[j]) * 0.5), j);
                if (result == ClipResult.Empty) {
                    cell.Clear();
                    others.Dispose();
                    return;
                }

                if (result == ClipResult.Clipped) {
                    radius = cell.MaxDistance(seed);
                }
            }

            others.Dispose();

            // Shape planes, nearest first, with the same early exit: a plane deeper than the cell's radius can't cut it.
            var depths = new NativeArray<SortKey>(planes.Length, Allocator.Temp);
            for (int g = 0; g < planes.Length; g++) {
                depths[g] = new SortKey { value = planes[g].offset - math.dot(planes[g].normal, seed), index = g };
            }

            depths.Sort();
            for (int k = 0; k < depths.Length; k++) {
                if (depths[k].value > radius) {
                    break;
                }

                ShapePlane plane = planes[depths[k].index];
                ClipResult result = cell.Clip(plane.normal, plane.offset, -(depths[k].index + 2));
                if (result == ClipResult.Empty) {
                    cell.Clear();
                    break;
                }

                if (result == ClipResult.Clipped) {
                    radius = cell.MaxDistance(seed);
                }
            }

            depths.Dispose();
        }

        // Sorted by value, then index: equal values keep one order everywhere.
        private struct SortKey : System.IComparable<SortKey> {
            public double value;
            public int index;

            public int CompareTo(SortKey other) {
                int byValue = value.CompareTo(other.value);
                return byValue != 0 ? byValue : index.CompareTo(other.index);
            }
        }

        // A convex polyhedron as polygon faces, cut by planes; double buffered so a cut writes a fresh face list.
        private struct CellBuilder {
            public NativeList<CellFaceHeader> faces;
            public NativeList<double3> points;
            private NativeList<CellFaceHeader> nextFaces;
            private NativeList<double3> nextPoints;
            private NativeList<double3> cap;
            private NativeList<double3> clipped;
            private NativeList<double3> unique;
            private NativeList<double> angles;

            public CellBuilder(Allocator allocator) {
                faces = new NativeList<CellFaceHeader>(32, allocator);
                points = new NativeList<double3>(256, allocator);
                nextFaces = new NativeList<CellFaceHeader>(32, allocator);
                nextPoints = new NativeList<double3>(256, allocator);
                cap = new NativeList<double3>(32, allocator);
                clipped = new NativeList<double3>(16, allocator);
                unique = new NativeList<double3>(16, allocator);
                angles = new NativeList<double>(16, allocator);
            }

            public void Dispose() {
                faces.Dispose();
                points.Dispose();
                nextFaces.Dispose();
                nextPoints.Dispose();
                cap.Dispose();
                clipped.Dispose();
                unique.Dispose();
                angles.Dispose();
            }

            public void Clear() {
                faces.Clear();
                points.Clear();
            }

            public void Box(double3 min, double3 max) {
                Clear();
                AddQuad(new double3(-1, 0, 0), Corner(0, min, max), Corner(2, min, max), Corner(6, min, max), Corner(4, min, max));
                AddQuad(new double3(1, 0, 0), Corner(1, min, max), Corner(5, min, max), Corner(7, min, max), Corner(3, min, max));
                AddQuad(new double3(0, -1, 0), Corner(0, min, max), Corner(4, min, max), Corner(5, min, max), Corner(1, min, max));
                AddQuad(new double3(0, 1, 0), Corner(2, min, max), Corner(3, min, max), Corner(7, min, max), Corner(6, min, max));
                AddQuad(new double3(0, 0, -1), Corner(0, min, max), Corner(1, min, max), Corner(3, min, max), Corner(2, min, max));
                AddQuad(new double3(0, 0, 1), Corner(4, min, max), Corner(6, min, max), Corner(7, min, max), Corner(5, min, max));
            }

            private static double3 Corner(int i, double3 min, double3 max) {
                return new double3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z);
            }

            private void AddQuad(double3 normal, double3 a, double3 b, double3 c, double3 d) {
                faces.Add(new CellFaceHeader { normal = normal, tag = -1, start = points.Length, count = 4 });
                points.Add(a);
                points.Add(b);
                points.Add(c);
                points.Add(d);
            }

            public double MaxDistance(double3 from) {
                double best = 0;
                for (int i = 0; i < points.Length; i++) {
                    best = math.max(best, math.lengthsq(points[i] - from));
                }

                return math.sqrt(best);
            }

            public ClipResult Clip(double3 normal, double offset, int tag) {
                bool anyOutside = false, anyInside = false;
                for (int i = 0; i < points.Length; i++) {
                    double s = math.dot(normal, points[i]) - offset;
                    if (s > Epsilon) {
                        anyOutside = true;
                    } else if (s < -Epsilon) {
                        anyInside = true;
                    }
                }

                if (!anyOutside) {
                    return ClipResult.Unchanged;
                }

                if (!anyInside) {
                    Clear();
                    return ClipResult.Empty;
                }

                // Faces are cut last to first, as ConvexCell does, so the cap's points come in the same order.
                cap.Clear();
                nextFaces.Clear();
                nextPoints.Clear();
                for (int f = faces.Length - 1; f >= 0; f--) {
                    CellFaceHeader face = faces[f];
                    clipped.Clear();
                    for (int k = 0; k < face.count; k++) {
                        double3 a = points[face.start + k];
                        double3 b = points[face.start + (k + 1) % face.count];
                        double sa = math.dot(normal, a) - offset;
                        double sb = math.dot(normal, b) - offset;
                        int ca = sa > Epsilon ? 1 : sa < -Epsilon ? -1 : 0;
                        int cb = sb > Epsilon ? 1 : sb < -Epsilon ? -1 : 0;

                        if (ca <= 0) {
                            AddUnique(ref clipped, a);
                            if (ca == 0) {
                                cap.Add(a);
                            }
                        }

                        if (ca * cb < 0) {
                            double3 hit = a + (b - a) * (sa / (sa - sb));
                            AddUnique(ref clipped, hit);
                            cap.Add(hit);
                        }
                    }

                    if (clipped.Length > 1 && math.lengthsq(clipped[0] - clipped[clipped.Length - 1]) < MergeDistanceSq) {
                        clipped.RemoveAt(clipped.Length - 1);
                    }

                    if (clipped.Length >= 3) {
                        nextFaces.Add(new CellFaceHeader { normal = face.normal, tag = face.tag, start = nextPoints.Length, count = clipped.Length });
                        nextPoints.AddRange(clipped.AsArray());
                    }
                }

                // Surviving faces were gathered last to first: back to their original order.
                for (int i = 0, j = nextFaces.Length - 1; i < j; i++, j--) {
                    (nextFaces[i], nextFaces[j]) = (nextFaces[j], nextFaces[i]);
                }

                Deduplicate();
                if (unique.Length >= 3) {
                    SortAround(normal);
                    nextFaces.Add(new CellFaceHeader { normal = normal, tag = tag, start = nextPoints.Length, count = unique.Length });
                    nextPoints.AddRange(unique.AsArray());
                }

                (faces, nextFaces) = (nextFaces, faces);
                (points, nextPoints) = (nextPoints, points);
                return faces.Length >= 4 ? ClipResult.Clipped : ClipResult.Empty;
            }

            private static void AddUnique(ref NativeList<double3> list, double3 p) {
                if (list.Length == 0 || math.lengthsq(list[list.Length - 1] - p) > MergeDistanceSq) {
                    list.Add(p);
                }
            }

            private void Deduplicate() {
                unique.Clear();
                for (int i = 0; i < cap.Length; i++) {
                    double3 p = cap[i];
                    bool seen = false;
                    for (int j = 0; j < unique.Length; j++) {
                        if (math.lengthsq(p - unique[j]) < MergeDistanceSq) {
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
            private void SortAround(double3 normal) {
                double3 center = default;
                for (int i = 0; i < unique.Length; i++) {
                    center += unique[i];
                }

                center /= unique.Length;
                double3 u = math.normalize(unique[0] - center);
                double3 v = math.cross(normal, u);
                angles.Clear();
                for (int i = 0; i < unique.Length; i++) {
                    angles.Add(math.atan2(math.dot(unique[i] - center, v), math.dot(unique[i] - center, u)));
                }

                for (int i = 1; i < unique.Length; i++) {
                    double angle = angles[i];
                    double3 point = unique[i];
                    int j = i - 1;
                    while (j >= 0 && angles[j] > angle) {
                        angles[j + 1] = angles[j];
                        unique[j + 1] = unique[j];
                        j--;
                    }

                    angles[j + 1] = angle;
                    unique[j + 1] = point;
                }
            }
        }
    }
}
