using System;
using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    // Every fractured mesh of a prop as one triangle list. Positions are in the prop's scaled
    // space (local * lossy scale, so distances are meters); normals and tangents stay in local
    // space, which is what the chunk meshes need.
    public sealed class PropSource {
        public Double3[] positions;
        public Vector3[] normals;
        public Vector4[] tangents;
        public Vector2[] uvs;
        public int[] triangles;
        // Per triangle: material slot, and shell (one connected piece of one source mesh).
        public int[] triangleMaterial;
        public int[] triangleShell;
        // Per shell: watertight (every edge shared by two triangles), so it has an inside a cut can show.
        public bool[] shellClosed;
        // Per shell: its triangles and bounds, to tell whether a point is inside it.
        public int[][] shellTriangles;
        public Double3[] shellMin;
        public Double3[] shellMax;
        // Per triangle: wound against its own normals, i.e. one of the model's back faces (often a
        // sliver folded under the real surface). Culling never draws it.
        public bool[] triangleBackward;
        public Double3[] triangleMin;
        public Double3[] triangleMax;
        public int materialCount;
        public bool hasTangents;
        public Vector3 scale;
        public Double3 min;
        public Double3 max;

        public int TriangleCount => triangles.Length / 3;
    }

    public struct PropChunkSettings {
        public double interiorUvScale;
        public double bondDistance;
        // Parts smaller than this (bolts, nails) get no collider of their own.
        public double minColliderSize;
        public int maxColliders;
    }

    // One chunk of a prop, built off the main thread: plain lists, turned into meshes later.
    public sealed class PropChunk {
        public Vector3 pivot;
        public readonly List<Vector3> vertices = new List<Vector3>();
        public readonly List<Vector3> normals = new List<Vector3>();
        public readonly List<Vector4> tangents = new List<Vector4>();
        public readonly List<Vector2> uvs = new List<Vector2>();
        public List<int>[] submeshes;
        public readonly List<List<Vector3>> colliderVertices = new List<List<Vector3>>();
        public readonly List<List<int>> colliderTriangles = new List<List<int>>();
        public double volume;
        // Per neighbouring cell: bounds of this chunk's vertices within bondDistance of the shared face.
        public readonly Dictionary<int, (Double3 min, Double3 max)> nearFaces = new Dictionary<int, (Double3 min, Double3 max)>();

        public bool IsEmpty { get; internal set; } = true;
    }

    // Cuts a prop's triangles down to one Voronoi cell and closes every cut. The surface keeps the
    // source mesh's own normals, tangents, UVs and materials, so the intact prop looks unchanged.
    // Cuts are closed per shell, because one cut plane can pass through several separate parts
    // (a post and a plank) that each need their own cap. A closed shell's cut lines on a cell face,
    // finished along the face's edges where the shell runs on past the cell, give closed loops,
    // which are triangulated exactly (holes included); a face lying wholly inside a closed shell is
    // capped whole, so a chunk from deep inside a big part is solid too. An open shell (game meshes often
    // skip faces nobody sees, and a drum is often just its outside) has no inside to cap: any fill
    // would be a guess that pokes through the surface. It's drawn as a thin sheet instead, its
    // back side in the interior material.
    // Runs on worker threads, so it only touches plain data.
    public sealed class PropChunkBuilder {
        private const double Epsilon = 1e-9;
        // How far (m, squared) a cut line's end may lie off the face edge it stops at.
        private const double BoundaryToleranceSq = 1e-12;
        // Skewed directions for inside tests, so a ray rarely runs along an edge or through a corner.
        private static readonly Double3[] InsideRays = {
            new Double3(0.5773, 0.5779, 0.5768).Normalized,
            new Double3(-0.6123, 0.3511, 0.7085).Normalized,
            new Double3(0.1237, -0.8712, 0.4751).Normalized
        };
        // Flat parts (decals, single-sided planks) get colliders this thick so PhysX can hull them.
        private const double FlatColliderThickness = 0.01;

        private struct ClipVertex {
            public Double3 position;
            public Vector3 normal;
            public Vector4 tangent;
            public Vector2 uv;
            // Source vertex, or -1 once a cut made the vertex.
            public int source;
            // Tag of the edge that starts at this vertex: -1 = source edge, >= 0 = cut by the bisector toward that cell.
            public int edge;
        }

        private struct CutPlane {
            public Double3 normal;
            public double offset;
            public int tag;
        }

        private sealed class Piece {
            public readonly List<int> triangles = new List<int>();
            // Open shells: the triangles that get a back side.
            public readonly List<int> sheet = new List<int>();
        }

        private readonly ConvexCell cell;
        private readonly PropSource source;
        private readonly PropChunkSettings settings;
        private readonly PropChunk chunk;

        private readonly List<CutPlane> planes = new List<CutPlane>();
        private readonly List<Double3> positions = new List<Double3>();
        private readonly Dictionary<int, int> sourceToChunk = new Dictionary<int, int>();
        private readonly Dictionary<int, Piece> pieces = new Dictionary<int, Piece>();
        // Cut segments (pairs of points) per (shell, plane tag), and per segment the outward normal of
        // the surface it was cut from (which side of it is the part's inside).
        private readonly Dictionary<long, List<Double3>> cuts = new Dictionary<long, List<Double3>>();
        private readonly Dictionary<long, List<Double3>> cutNormals = new Dictionary<long, List<Double3>>();
        private List<ClipVertex> polygon = new List<ClipVertex>(16);
        private List<ClipVertex> clipped = new List<ClipVertex>(16);
        private Double3 cellMin;
        private Double3 cellMax;

        private PropChunkBuilder(ConvexCell cell, PropSource source, in PropChunkSettings settings) {
            this.cell = cell;
            this.source = source;
            this.settings = settings;
            chunk = new PropChunk { submeshes = new List<int>[source.materialCount + 1] };
            for (int s = 0; s < chunk.submeshes.Length; s++) {
                chunk.submeshes[s] = new List<int>();
            }
        }

        private int InteriorSubmesh => source.materialCount;

        public static PropChunk Build(ConvexCell cell, PropSource source, in PropChunkSettings settings) {
            var builder = new PropChunkBuilder(cell, source, settings);
            builder.Run();
            return builder.chunk;
        }

        private void Run() {
            if (cell.faces.Count < 4) {
                return;
            }

            cellMin = new Double3(double.MaxValue, double.MaxValue, double.MaxValue);
            cellMax = new Double3(double.MinValue, double.MinValue, double.MinValue);
            foreach (CellFace face in cell.faces) {
                foreach (Double3 p in face.points) {
                    cellMin = Min(cellMin, p);
                    cellMax = Max(cellMax, p);
                }

                // Box faces (tag -1) lie outside the prop, so only the bisectors can cut it.
                if (face.tag >= 0 && face.points.Count >= 3) {
                    planes.Add(new CutPlane { normal = face.normal, offset = Double3.Dot(face.normal, face.points[0]), tag = face.tag });
                }
            }

            for (int t = 0; t < source.TriangleCount; t++) {
                AddSourceTriangle(t);
            }

            CloseFaces();

            foreach (Piece piece in pieces.Values) {
                AddBackFaces(piece);
            }

            Finish();
        }

        private void AddBackFaces(Piece piece) {
            var twins = new Dictionary<int, int>();
            List<int> interior = chunk.submeshes[InteriorSubmesh];
            List<int> sheet = piece.sheet;
            for (int k = 0; k < sheet.Count; k += 3) {
                int a = Twin(sheet[k], twins);
                int b = Twin(sheet[k + 1], twins);
                int c = Twin(sheet[k + 2], twins);
                interior.Add(a);
                interior.Add(c);
                interior.Add(b);
            }
        }

        private int Twin(int vertex, Dictionary<int, int> twins) {
            if (twins.TryGetValue(vertex, out int twin)) {
                return twin;
            }

            twin = positions.Count;
            positions.Add(positions[vertex]);
            chunk.normals.Add(-chunk.normals[vertex]);
            Vector4 t = chunk.tangents[vertex];
            chunk.tangents.Add(new Vector4(t.x, t.y, t.z, -t.w));
            chunk.uvs.Add(chunk.uvs[vertex]);
            twins.Add(vertex, twin);
            return twin;
        }

        private void AddSourceTriangle(int t) {
            if (!Overlaps(source.triangleMin[t], source.triangleMax[t], cellMin, cellMax)) {
                return;
            }

            int ia = source.triangles[t * 3], ib = source.triangles[t * 3 + 1], ic = source.triangles[t * 3 + 2];
            Double3 a = source.positions[ia], b = source.positions[ib], c = source.positions[ic];
            bool inside = true;
            foreach (CutPlane plane in planes) {
                double sa = Double3.Dot(plane.normal, a) - plane.offset;
                double sb = Double3.Dot(plane.normal, b) - plane.offset;
                double sc = Double3.Dot(plane.normal, c) - plane.offset;
                if (sa > Epsilon && sb > Epsilon && sc > Epsilon) {
                    return;
                }

                inside &= sa <= Epsilon && sb <= Epsilon && sc <= Epsilon;
            }

            int shell = source.triangleShell[t];
            if (!pieces.TryGetValue(shell, out Piece piece)) {
                piece = new Piece();
                pieces.Add(shell, piece);
            }

            List<int> target = chunk.submeshes[source.triangleMaterial[t]];
            // An open shell gets a back side, except where the model already has a back face:
            // that one's back side would face out, flat on the real surface, and z-fight with it.
            List<int> sheet = source.shellClosed[shell] || source.triangleBackward[t] ? null : piece.sheet;
            if (inside) {
                AddTriangle(target, piece, SourceVertex(ia), SourceVertex(ib), SourceVertex(ic), sheet);
                return;
            }

            polygon.Clear();
            polygon.Add(FromSource(ia));
            polygon.Add(FromSource(ib));
            polygon.Add(FromSource(ic));
            foreach (CutPlane plane in planes) {
                ClipPolygon(plane);
                if (polygon.Count < 3) {
                    return;
                }
            }

            RemoveDuplicates();
            if (polygon.Count < 3) {
                return;
            }

            // A triangle cut by a convex cell stays convex, so a fan keeps the source winding.
            int first = VertexOf(polygon[0]);
            int previous = VertexOf(polygon[1]);
            for (int k = 2; k < polygon.Count; k++) {
                int current = VertexOf(polygon[k]);
                AddTriangle(target, piece, first, previous, current, sheet);
                previous = current;
            }

            if (!source.shellClosed[shell]) {
                return;
            }

            // A closed shell is wound outward, so the triangle's winding gives its outside.
            Double3 outward = Double3.Cross(b - a, c - a);
            for (int k = 0; k < polygon.Count; k++) {
                ClipVertex from = polygon[k];
                if (from.edge < 0) {
                    continue;
                }

                long key = ((long)shell << 32) | (uint)from.edge;
                if (!cuts.TryGetValue(key, out List<Double3> segments)) {
                    segments = new List<Double3>();
                    cuts.Add(key, segments);
                    cutNormals.Add(key, new List<Double3>());
                }

                segments.Add(from.position);
                segments.Add(polygon[(k + 1) % polygon.Count].position);
                cutNormals[key].Add(outward);
            }
        }

        // Sutherland-Hodgman against one plane, keeping the side Dot(normal, x) <= offset. The new
        // edge along the plane is tagged with it; the edges it shortens keep their own tags.
        private void ClipPolygon(in CutPlane plane) {
            bool anyOutside = false;
            foreach (ClipVertex v in polygon) {
                anyOutside |= Double3.Dot(plane.normal, v.position) - plane.offset > Epsilon;
            }

            if (!anyOutside) {
                return;
            }

            clipped.Clear();
            int count = polygon.Count;
            for (int k = 0; k < count; k++) {
                ClipVertex a = polygon[k];
                ClipVertex b = polygon[(k + 1) % count];
                double sa = Double3.Dot(plane.normal, a.position) - plane.offset;
                double sb = Double3.Dot(plane.normal, b.position) - plane.offset;
                bool aInside = sa <= Epsilon;
                bool bInside = sb <= Epsilon;
                if (aInside) {
                    clipped.Add(a);
                    if (!bInside) {
                        ClipVertex exit = Lerp(a, b, sa / (sa - sb));
                        exit.edge = plane.tag;
                        clipped.Add(exit);
                    }
                } else if (bInside) {
                    ClipVertex entry = Lerp(a, b, sa / (sa - sb));
                    entry.edge = a.edge;
                    clipped.Add(entry);
                }
            }

            (polygon, clipped) = (clipped, polygon);
        }

        // A cut through a vertex leaves a zero-length edge; the edge after it keeps its tag.
        private void RemoveDuplicates() {
            clipped.Clear();
            foreach (ClipVertex v in polygon) {
                if (clipped.Count > 0 && (clipped[clipped.Count - 1].position - v.position).SqrMagnitude < 1e-20) {
                    ClipVertex last = clipped[clipped.Count - 1];
                    last.edge = v.edge;
                    clipped[clipped.Count - 1] = last;
                } else {
                    clipped.Add(v);
                }
            }

            if (clipped.Count > 1 && (clipped[0].position - clipped[clipped.Count - 1].position).SqrMagnitude < 1e-20) {
                clipped.RemoveAt(clipped.Count - 1);
            }

            (polygon, clipped) = (clipped, polygon);
        }

        // Closes every bisector face the cell puts through a closed shell. A shell's cut lines inside the
        // cell close into loops by themselves only where its whole outline on the face lies inside the
        // cell. Where the outline runs past the face's edges (a part bigger than the chunk), the face's
        // own edges finish it, through the inside of the shell. A face no cut line crosses lies wholly
        // inside a shell or wholly outside it; inside, the whole face is the cap.
        private void CloseFaces() {
            var cutShells = new HashSet<int>();
            foreach (CellFace face in cell.faces) {
                if (face.tag < 0 || face.points.Count < 3) {
                    continue;
                }

                CutPlane plane = PlaneOf(face.tag);
                cutShells.Clear();
                foreach (KeyValuePair<long, List<Double3>> cut in cuts) {
                    if ((int)(cut.Key & 0xffffffff) != face.tag) {
                        continue;
                    }

                    int shell = (int)(cut.Key >> 32);
                    cutShells.Add(shell);
                    CloseCut(PieceOf(shell), plane, CompleteOnFace(shell, face, plane, cut.Value, cutNormals[cut.Key]));
                }

                FaceBounds(face, out Double3 faceMin, out Double3 faceMax);
                for (int shell = 0; shell < source.shellClosed.Length; shell++) {
                    if (!source.shellClosed[shell] || cutShells.Contains(shell) || !Overlaps(source.shellMin[shell], source.shellMax[shell], faceMin, faceMax)) {
                        continue;
                    }

                    if (Inside(shell, EdgePoint(face))) {
                        CloseCut(PieceOf(shell), plane, BoundaryOf(face));
                    }
                }
            }
        }

        // The cut lines of one shell on one face, finished along the face's edges wherever the shell's
        // outline runs out of the cell. Every open chain ends on the face's edge (a neighbouring cell's
        // plane cut it there). Walking round the edge, the outline enters the shell at one end and leaves
        // it at the next, which side the surface's outward normal tells; the stretches in between are
        // inside and close the loops. Anything that doesn't add up (a branching point, an end off the
        // edge, two entries in a row) leaves the face as the cut lines alone make it.
        private List<Double3> CompleteOnFace(int shell, CellFace face, in CutPlane plane, List<Double3> segments, List<Double3> normals) {
            var welder = new PointWelder();
            var uses = new List<int>();
            var endNormals = new List<Double3>();
            var seen = new HashSet<long>();
            for (int k = 0, n = 0; k < segments.Count; k += 2, n++) {
                int a = welder.Add(segments[k]);
                int b = welder.Add(segments[k + 1]);
                while (uses.Count < welder.Count) {
                    uses.Add(0);
                    endNormals.Add(default);
                }

                // Double-sided geometry cuts the same segment twice.
                if (a == b || !seen.Add(((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b))) {
                    continue;
                }

                uses[a]++;
                uses[b]++;
                endNormals[a] = normals[n];
                endNormals[b] = normals[n];
            }

            List<Double3> corners = Corners(face, plane.normal);
            var ends = new List<(double position, int point, bool entering)>();
            for (int p = 0; p < welder.Count; p++) {
                if (uses[p] == 0 || uses[p] == 2) {
                    continue;
                }

                if (uses[p] != 1 || !OnBoundary(corners, welder.Points[p], out int edge, out double along)) {
                    return segments;
                }

                Double3 direction = corners[(edge + 1) % corners.Count] - corners[edge];
                Double3 outward = endNormals[p] - plane.normal * Double3.Dot(endNormals[p], plane.normal);
                ends.Add((edge + along, p, Double3.Dot(direction, outward) < 0));
            }

            if (ends.Count == 0) {
                // Closed loops only: the face's edges are all inside the shell (the loops are holes) or all outside.
                if (!Inside(shell, EdgePoint(face))) {
                    return segments;
                }

                var withEdges = new List<Double3>(segments);
                withEdges.AddRange(BoundaryOf(face));
                return withEdges;
            }

            ends.Sort((x, y) => x.position.CompareTo(y.position));
            for (int k = 0; k < ends.Count; k++) {
                if (ends[k].entering == ends[(k + 1) % ends.Count].entering) {
                    return segments;
                }
            }

            var result = new List<Double3>(segments);
            for (int k = 0; k < ends.Count; k++) {
                if (!ends[k].entering) {
                    continue;
                }

                // Round the edge from where the outline enters the shell to where it leaves it.
                (double position, int point, bool entering) exit = ends[(k + 1) % ends.Count];
                int edge = (int)ends[k].position;
                double along = ends[k].position - edge;
                int exitEdge = (int)exit.position;
                double exitAlong = exit.position - exitEdge;
                Double3 current = welder.Points[ends[k].point];
                for (int steps = 0; !(edge == exitEdge && exitAlong >= along); steps++) {
                    if (steps > corners.Count) {
                        return segments;
                    }

                    edge = (edge + 1) % corners.Count;
                    along = 0;
                    result.Add(current);
                    result.Add(corners[edge]);
                    current = corners[edge];
                }

                result.Add(current);
                result.Add(welder.Points[exit.point]);
            }

            return result;
        }

        private Piece PieceOf(int shell) {
            if (!pieces.TryGetValue(shell, out Piece piece)) {
                piece = new Piece();
                pieces.Add(shell, piece);
            }

            return piece;
        }

        // The face's corners, counter-clockwise seen from the side its normal points to.
        private static List<Double3> Corners(CellFace face, Double3 normal) {
            var corners = new List<Double3>(face.points);
            Double3 sum = default;
            for (int i = 1; i < corners.Count - 1; i++) {
                sum += Double3.Cross(corners[i] - corners[0], corners[i + 1] - corners[0]);
            }

            if (Double3.Dot(sum, normal) < 0) {
                corners.Reverse();
            }

            return corners;
        }

        // Which edge of the face a point lies on (edge i runs from corner i to corner i + 1), and how far along it.
        private static bool OnBoundary(List<Double3> corners, Double3 point, out int edge, out double along) {
            edge = -1;
            along = 0;
            double best = double.MaxValue;
            for (int i = 0; i < corners.Count; i++) {
                Double3 from = corners[i];
                Double3 span = corners[(i + 1) % corners.Count] - from;
                double lengthSq = span.SqrMagnitude;
                if (lengthSq < 1e-24) {
                    continue;
                }

                double t = Math.Max(0, Math.Min(1, Double3.Dot(point - from, span) / lengthSq));
                double distanceSq = (from + span * t - point).SqrMagnitude;
                if (distanceSq < best) {
                    best = distanceSq;
                    edge = i;
                    along = t;
                }
            }

            if (edge < 0 || best > BoundaryToleranceSq) {
                return false;
            }

            if (along >= 1.0) {
                edge = (edge + 1) % corners.Count;
                along = 0;
            }

            return true;
        }

        private static List<Double3> BoundaryOf(CellFace face) {
            var segments = new List<Double3>(face.points.Count * 2);
            for (int i = 0; i < face.points.Count; i++) {
                segments.Add(face.points[i]);
                segments.Add(face.points[(i + 1) % face.points.Count]);
            }

            return segments;
        }

        // A point just inside the face next to the middle of its first edge: where no cut line crosses
        // the face's edges, it is inside a shell exactly when the edges are.
        private static Double3 EdgePoint(CellFace face) {
            Double3 centre = default;
            foreach (Double3 p in face.points) {
                centre += p;
            }

            centre /= face.points.Count;
            Double3 middle = (face.points[0] + face.points[1]) * 0.5;
            return middle + (centre - middle) * 1e-3;
        }

        private static void FaceBounds(CellFace face, out Double3 min, out Double3 max) {
            min = face.points[0];
            max = face.points[0];
            foreach (Double3 p in face.points) {
                min = Min(min, p);
                max = Max(max, p);
            }
        }

        // Inside a closed shell: an odd number of its triangles across a ray from the point, the
        // majority of three rays in skewed directions (one grazing an edge can't decide it).
        private bool Inside(int shell, Double3 point) {
            int votes = 0;
            foreach (Double3 ray in InsideRays) {
                if ((Crossings(shell, point, ray) & 1) == 1) {
                    votes++;
                }
            }

            return votes >= 2;
        }

        private int Crossings(int shell, Double3 origin, Double3 ray) {
            int count = 0;
            foreach (int t in source.shellTriangles[shell]) {
                Double3 a = source.positions[source.triangles[t * 3]];
                Double3 e1 = source.positions[source.triangles[t * 3 + 1]] - a;
                Double3 e2 = source.positions[source.triangles[t * 3 + 2]] - a;
                Double3 h = Double3.Cross(ray, e2);
                double det = Double3.Dot(e1, h);
                if (Math.Abs(det) < 1e-18) {
                    continue;
                }

                double inverse = 1.0 / det;
                Double3 s = origin - a;
                double u = Double3.Dot(s, h) * inverse;
                if (u < 0 || u > 1) {
                    continue;
                }

                Double3 q = Double3.Cross(s, e1);
                double v = Double3.Dot(ray, q) * inverse;
                if (v < 0 || u + v > 1) {
                    continue;
                }

                if (Double3.Dot(e2, q) * inverse > Epsilon) {
                    count++;
                }
            }

            return count;
        }

        // Turns the cut segments of one shell on one plane into cap triangles.
        private void CloseCut(Piece piece, in CutPlane plane, List<Double3> segments) {
            var welder = new PointWelder();
            var edges = new HashSet<long>();
            var adjacency = new List<List<int>>();
            for (int k = 0; k < segments.Count; k += 2) {
                int a = welder.Add(segments[k]);
                int b = welder.Add(segments[k + 1]);
                while (adjacency.Count < welder.Count) {
                    adjacency.Add(new List<int>(2));
                }

                // Double-sided geometry cuts the same segment twice.
                if (a == b || !edges.Add(((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b))) {
                    continue;
                }

                adjacency[a].Add(b);
                adjacency[b].Add(a);
            }

            Double3 axisU = Double3.Cross(plane.normal, Math.Abs(plane.normal.y) < 0.9 ? new Double3(0, 1, 0) : new Double3(1, 0, 0)).Normalized;
            Double3 axisV = Double3.Cross(plane.normal, axisU);
            var flat = new List<Double2>(welder.Count);
            foreach (Double3 p in welder.Points) {
                flat.Add(new Double2(Double3.Dot(p, axisU), Double3.Dot(p, axisV)));
            }

            var loops = new List<List<int>>();
            var visited = new bool[welder.Count];
            var component = new List<int>();
            var queue = new Queue<int>();
            for (int start = 0; start < welder.Count; start++) {
                if (visited[start] || adjacency[start].Count == 0) {
                    continue;
                }

                component.Clear();
                visited[start] = true;
                queue.Enqueue(start);
                bool closed = true;
                while (queue.Count > 0) {
                    int current = queue.Dequeue();
                    component.Add(current);
                    closed &= adjacency[current].Count == 2;
                    foreach (int next in adjacency[current]) {
                        if (!visited[next]) {
                            visited[next] = true;
                            queue.Enqueue(next);
                        }
                    }
                }

                // An open chain means the shell isn't quite watertight here (a non-manifold
                // corner); there's no outline to fill, so that bit stays uncapped.
                if (closed && component.Count >= 3) {
                    loops.Add(WalkLoop(adjacency, start));
                }
            }

            var triangles = new List<int>();
            if (loops.Count > 0 && !CapTriangulator.Triangulate(flat, loops, triangles)) {
                // Touching or self-intersecting loops: fill each one on its own, holes ignored.
                foreach (List<int> loop in loops) {
                    CapTriangulator.Triangulate(flat, new List<List<int>> { loop }, triangles);
                }
            }

            if (triangles.Count == 0) {
                return;
            }

            // Counter-clockwise in (u, v) with Cross(u, v) = normal: the cap faces out of the cell.
            Vector3 normal = LocalNormal(plane.normal);
            Vector3 tangentDirection = LocalDirection(axisU);
            var tangent = new Vector4(tangentDirection.x, tangentDirection.y, tangentDirection.z, 1f);
            var capVertex = new int[welder.Count];
            for (int k = 0; k < capVertex.Length; k++) {
                capVertex[k] = -1;
            }

            List<int> interior = chunk.submeshes[InteriorSubmesh];
            for (int k = 0; k < triangles.Count; k += 3) {
                int a = CapVertex(triangles[k], capVertex, welder, flat, normal, tangent);
                int b = CapVertex(triangles[k + 1], capVertex, welder, flat, normal, tangent);
                int c = CapVertex(triangles[k + 2], capVertex, welder, flat, normal, tangent);
                AddTriangle(interior, piece, a, b, c);
            }
        }

        private static List<int> WalkLoop(List<List<int>> adjacency, int start) {
            var loop = new List<int>();
            int previous = -1;
            int current = start;
            do {
                loop.Add(current);
                List<int> next = adjacency[current];
                int step = next[0] != previous ? next[0] : next[1];
                previous = current;
                current = step;
            } while (current != start && loop.Count <= adjacency.Count);

            return loop;
        }

        private int CapVertex(int point, int[] capVertex, PointWelder welder, List<Double2> flat, Vector3 normal, Vector4 tangent) {
            if (capVertex[point] >= 0) {
                return capVertex[point];
            }

            capVertex[point] = positions.Count;
            positions.Add(welder.Points[point]);
            chunk.normals.Add(normal);
            chunk.tangents.Add(tangent);
            chunk.uvs.Add(new Vector2((float)(flat[point].x * settings.interiorUvScale), (float)(flat[point].y * settings.interiorUvScale)));
            return capVertex[point];
        }

        private void Finish() {
            double area = 0;
            Double3 weighted = default;
            for (int s = 0; s < chunk.submeshes.Length; s++) {
                List<int> list = chunk.submeshes[s];
                for (int k = 0; k < list.Count; k += 3) {
                    Double3 a = positions[list[k]], b = positions[list[k + 1]], c = positions[list[k + 2]];
                    double triangleArea = Double3.Cross(b - a, c - a).Magnitude * 0.5;
                    area += triangleArea;
                    weighted += (a + b + c) * (triangleArea / 3.0);
                }
            }

            if (area < 1e-12) {
                return;
            }

            Double3 center = weighted / area;
            chunk.IsEmpty = false;
            chunk.pivot = ToLocal(center);
            foreach (Double3 p in positions) {
                chunk.vertices.Add(ToLocal(p) - chunk.pivot);
            }

            foreach (CutPlane plane in planes) {
                bool any = false;
                Double3 min = default, max = default;
                foreach (Double3 p in positions) {
                    if (Double3.Dot(plane.normal, p) - plane.offset < -settings.bondDistance) {
                        continue;
                    }

                    min = any ? Min(min, p) : p;
                    max = any ? Max(max, p) : p;
                    any = true;
                }

                if (any) {
                    chunk.nearFaces[plane.tag] = (min, max);
                }
            }

            BuildColliders(center);
        }

        // One convex collider per part of the chunk, so a chunk holding a post and the plank next
        // to it doesn't get one hull that fills the gap. Too many parts: one hull for all of them.
        private void BuildColliders(Double3 center) {
            var solid = new List<Piece>();
            var all = new List<int>();
            foreach (Piece piece in pieces.Values) {
                if (piece.triangles.Count == 0) {
                    continue;
                }

                all.AddRange(piece.triangles);
                Bounds(piece.triangles, out Double3 min, out Double3 max);
                Double3 size = max - min;
                chunk.volume += PieceVolume(piece, center, size);
                double largest = Math.Max(size.x, Math.Max(size.y, size.z));
                if (largest >= settings.minColliderSize && Thickness(piece.triangles) >= FlatColliderThickness * 0.5) {
                    solid.Add(piece);
                }
            }

            if (solid.Count > 0 && solid.Count <= settings.maxColliders) {
                foreach (Piece piece in solid) {
                    AddCollider(piece.triangles);
                }
            } else {
                AddCollider(all);
            }

            // Every chunk needs something to collide with, or its debris falls through the floor.
            if (chunk.colliderVertices.Count == 0) {
                Bounds(all, out Double3 min, out Double3 max);
                AddBoxCollider(min, max);
            }
        }

        private void AddBoxCollider(Double3 min, Double3 max) {
            Double3 pad = new Double3(FlatColliderThickness, FlatColliderThickness, FlatColliderThickness) * 0.5;
            min -= pad;
            max += pad;
            var vertices = new List<Vector3>(8);
            for (int k = 0; k < 8; k++) {
                var corner = new Double3((k & 1) == 0 ? min.x : max.x, (k & 2) == 0 ? min.y : max.y, (k & 4) == 0 ? min.z : max.z);
                vertices.Add(ToLocal(corner) - chunk.pivot);
            }

            chunk.colliderVertices.Add(vertices);
            chunk.colliderTriangles.Add(new List<int> { 0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4, 2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5 });
        }

        private void AddCollider(List<int> triangles) {
            var lookup = new Dictionary<Vector3Int, int>();
            var points = new List<Double3>();
            var indices = new List<int>(triangles.Count);
            foreach (int index in triangles) {
                Double3 p = positions[index];
                var key = new Vector3Int((int)Math.Round(p.x * 1e5), (int)Math.Round(p.y * 1e5), (int)Math.Round(p.z * 1e5));
                if (!lookup.TryGetValue(key, out int welded)) {
                    welded = points.Count;
                    points.Add(p);
                    lookup.Add(key, welded);
                }

                indices.Add(welded);
            }

            // PhysX can't hull a flat set of points: give it a little depth along its normal.
            if (FlatNormal(points, out Double3 normal, out double thickness, out bool line)) {
                if (line) {
                    return;
                }

                if (thickness < FlatColliderThickness * 0.5) {
                    int count = points.Count;
                    Double3 offset = normal * (FlatColliderThickness * 0.5);
                    for (int k = 0; k < count; k++) {
                        points.Add(points[k] + offset);
                        points[k] -= offset;
                    }

                    int triangleCount = indices.Count;
                    for (int k = 0; k < triangleCount; k++) {
                        indices.Add(indices[k] + count);
                    }
                }
            }

            var vertices = new List<Vector3>(points.Count);
            foreach (Double3 p in points) {
                vertices.Add(ToLocal(p) - chunk.pivot);
            }

            chunk.colliderVertices.Add(vertices);
            chunk.colliderTriangles.Add(indices);
        }

        // Signed volume of the part's closed surface. An open part has no exact volume, so it's
        // kept within a sensible share of its bounds.
        private double PieceVolume(Piece piece, Double3 reference, Double3 size) {
            double volume = 0;
            List<int> list = piece.triangles;
            for (int k = 0; k < list.Count; k += 3) {
                Double3 a = positions[list[k]] - reference, b = positions[list[k + 1]] - reference, c = positions[list[k + 2]] - reference;
                volume += Double3.Dot(a, Double3.Cross(b, c)) / 6.0;
            }

            double box = size.x * size.y * size.z;
            return Math.Max(0.1 * box, Math.Min(Math.Abs(volume), box));
        }

        // Plane through three far-apart points, and how far the rest stray from it.
        private static bool FlatNormal(List<Double3> points, out Double3 normal, out double thickness, out bool line) {
            normal = default;
            thickness = 0;
            line = false;
            if (points.Count == 0) {
                line = true;
                return true;
            }

            Double3 a = points[0];
            Double3 b = Farthest(points, a);
            Double3 axis = (b - a).Normalized;
            Double3 c = a;
            double best = -1;
            foreach (Double3 p in points) {
                Double3 d = p - a;
                double off = (d - axis * Double3.Dot(d, axis)).SqrMagnitude;
                if (off > best) {
                    best = off;
                    c = p;
                }
            }

            Double3 cross = Double3.Cross(b - a, c - a);
            if (cross.Magnitude < 1e-10) {
                line = true;
                return true;
            }

            normal = cross.Normalized;
            foreach (Double3 p in points) {
                thickness = Math.Max(thickness, Math.Abs(Double3.Dot(p - a, normal)));
            }

            return true;
        }

        private double Thickness(List<int> triangles) {
            var points = new List<Double3>(triangles.Count);
            foreach (int index in triangles) {
                points.Add(positions[index]);
            }

            FlatNormal(points, out _, out double thickness, out bool line);
            return line ? 0 : thickness;
        }

        private static Double3 Farthest(List<Double3> points, Double3 from) {
            Double3 best = from;
            double distance = -1;
            foreach (Double3 p in points) {
                double d = (p - from).SqrMagnitude;
                if (d > distance) {
                    distance = d;
                    best = p;
                }
            }

            return best;
        }

        private void Bounds(List<int> triangles, out Double3 min, out Double3 max) {
            min = positions[triangles[0]];
            max = min;
            foreach (int index in triangles) {
                min = Min(min, positions[index]);
                max = Max(max, positions[index]);
            }
        }

        private void AddTriangle(List<int> target, Piece piece, int a, int b, int c, List<int> sheet = null) {
            if (a == b || b == c || a == c || Double3.Cross(positions[b] - positions[a], positions[c] - positions[a]).SqrMagnitude < 1e-24) {
                return;
            }

            target.Add(a);
            target.Add(b);
            target.Add(c);
            piece.triangles.Add(a);
            piece.triangles.Add(b);
            piece.triangles.Add(c);
            if (sheet != null) {
                sheet.Add(a);
                sheet.Add(b);
                sheet.Add(c);
            }
        }

        private int SourceVertex(int index) {
            if (sourceToChunk.TryGetValue(index, out int vertex)) {
                return vertex;
            }

            vertex = positions.Count;
            positions.Add(source.positions[index]);
            chunk.normals.Add(source.normals[index]);
            chunk.tangents.Add(source.tangents[index]);
            chunk.uvs.Add(source.uvs[index]);
            sourceToChunk.Add(index, vertex);
            return vertex;
        }

        private int VertexOf(in ClipVertex v) {
            if (v.source >= 0) {
                return SourceVertex(v.source);
            }

            int vertex = positions.Count;
            positions.Add(v.position);
            chunk.normals.Add(v.normal.normalized);
            Vector3 direction = new Vector3(v.tangent.x, v.tangent.y, v.tangent.z).normalized;
            chunk.tangents.Add(new Vector4(direction.x, direction.y, direction.z, v.tangent.w < 0f ? -1f : 1f));
            chunk.uvs.Add(v.uv);
            return vertex;
        }

        private ClipVertex FromSource(int index) {
            return new ClipVertex {
                position = source.positions[index],
                normal = source.normals[index],
                tangent = source.tangents[index],
                uv = source.uvs[index],
                source = index,
                edge = -1
            };
        }

        private static ClipVertex Lerp(in ClipVertex a, in ClipVertex b, double t) {
            t = Math.Max(0, Math.Min(1, t));
            float f = (float)t;
            return new ClipVertex {
                position = a.position + (b.position - a.position) * t,
                normal = Vector3.LerpUnclamped(a.normal, b.normal, f),
                tangent = Vector4.LerpUnclamped(a.tangent, b.tangent, f),
                uv = Vector2.LerpUnclamped(a.uv, b.uv, f),
                source = -1,
                edge = -1
            };
        }

        private CutPlane PlaneOf(int tag) {
            foreach (CutPlane plane in planes) {
                if (plane.tag == tag) {
                    return plane;
                }
            }

            throw new InvalidOperationException($"No bisector toward cell {tag}.");
        }

        private Vector3 ToLocal(Double3 p) {
            return new Vector3((float)(p.x / source.scale.x), (float)(p.y / source.scale.y), (float)(p.z / source.scale.z));
        }

        // Normals go from scaled space to local space with the inverse transpose, i.e. times scale.
        private Vector3 LocalNormal(Double3 n) {
            return new Vector3((float)(n.x * source.scale.x), (float)(n.y * source.scale.y), (float)(n.z * source.scale.z)).normalized;
        }

        private Vector3 LocalDirection(Double3 d) {
            return new Vector3((float)(d.x / source.scale.x), (float)(d.y / source.scale.y), (float)(d.z / source.scale.z)).normalized;
        }

        private static bool Overlaps(Double3 aMin, Double3 aMax, Double3 bMin, Double3 bMax) {
            return aMin.x <= bMax.x && aMax.x >= bMin.x && aMin.y <= bMax.y && aMax.y >= bMin.y && aMin.z <= bMax.z && aMax.z >= bMin.z;
        }

        private static Double3 Min(Double3 a, Double3 b) => new Double3(Math.Min(a.x, b.x), Math.Min(a.y, b.y), Math.Min(a.z, b.z));
        private static Double3 Max(Double3 a, Double3 b) => new Double3(Math.Max(a.x, b.x), Math.Max(a.y, b.y), Math.Max(a.z, b.z));

        // Merges points that two triangles computed separately along their shared edge, which
        // differ only by rounding.
        private sealed class PointWelder {
            private const double CellSize = 1e-6;
            private const double ToleranceSq = 1e-14;
            private readonly Dictionary<(long, long, long), List<int>> grid = new Dictionary<(long, long, long), List<int>>();

            public readonly List<Double3> Points = new List<Double3>();

            public int Count => Points.Count;

            public int Add(Double3 p) {
                long x = (long)Math.Floor(p.x / CellSize), y = (long)Math.Floor(p.y / CellSize), z = (long)Math.Floor(p.z / CellSize);
                for (long dz = -1; dz <= 1; dz++) {
                    for (long dy = -1; dy <= 1; dy++) {
                        for (long dx = -1; dx <= 1; dx++) {
                            if (!grid.TryGetValue((x + dx, y + dy, z + dz), out List<int> bucket)) {
                                continue;
                            }

                            foreach (int index in bucket) {
                                if ((Points[index] - p).SqrMagnitude < ToleranceSq) {
                                    return index;
                                }
                            }
                        }
                    }
                }

                if (!grid.TryGetValue((x, y, z), out List<int> own)) {
                    own = new List<int>(1);
                    grid.Add((x, y, z), own);
                }

                own.Add(Points.Count);
                Points.Add(p);
                return Points.Count - 1;
            }
        }
    }
}
