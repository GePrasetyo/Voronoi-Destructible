using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace VoronoiDestruction.Jobs {
    // What the main thread needs of one chunk besides its meshes.
    internal struct SolidChunkInfo {
        public float3 pivot;
        public float mass;
        public bool anchored;
        // False when the cell came out empty (no mesh, no chunk object).
        public bool valid;
        public Bounds renderBounds;
        public Bounds colliderBounds;
    }

    // The source mesh of a solid, in scaled space, flattened for jobs: its plane groups with their triangles, and each
    // triangle's neighbours (triangles sharing a vertex), as ConvexShape keeps them.
    internal struct SolidShapeData : System.IDisposable {
        public NativeArray<double3> vertices;
        public NativeArray<float3> normals;
        public NativeArray<float2> uvs;
        public NativeArray<int> triangles;
        public NativeArray<int2> groupTriangleRanges;
        public NativeArray<int> groupTriangles;
        public NativeArray<int2> neighborRanges;
        public NativeArray<int> neighbors;

        public void Dispose() {
            vertices.Dispose();
            normals.Dispose();
            uvs.Dispose();
            triangles.Dispose();
            groupTriangleRanges.Dispose();
            groupTriangles.Dispose();
            neighborRanges.Dispose();
            neighbors.Dispose();
        }
    }

    // One cell into one chunk: its render mesh (faces on the original surface take the source mesh's normals and UVs and
    // go to submesh 0; faces made by the cut are flat-shaded, planar-mapped, submesh 1), its collider mesh (the unique
    // corners, for a convex hull), its pivot (the cell's centroid), mass, anchoring and bonds to the cells it touches.
    // The same output as SolidChunkMesh.Build and ChunkMesh.WeldedCollider, written straight into mesh data.
    [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.Standard)]
    internal struct SolidChunkMeshJob : IJobParallelFor {
        // The vertex layouts the job writes: position, normal, (tangent,) uv; positions only for colliders and empty cells.
        public static NativeArray<VertexAttributeDescriptor> Layout(bool normals, bool tangents, Allocator allocator) {
            var layout = new NativeArray<VertexAttributeDescriptor>(normals ? (tangents ? 4 : 3) : 1, allocator);
            layout[0] = new VertexAttributeDescriptor(VertexAttribute.Position);
            if (normals) {
                layout[1] = new VertexAttributeDescriptor(VertexAttribute.Normal);
                if (tangents) {
                    layout[2] = new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4);
                }

                layout[layout.Length - 1] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2);
            }

            return layout;
        }

        [ReadOnly] public NativeStream.Reader cells;
        [ReadOnly] public SolidShapeData shape;
        public float3 scale;
        public float interiorUvScale;
        public bool computeTangents;
        public double density;

        // Anchoring: a chunk reaching the object's lowest (highest) world point is held in place.
        public float4x4 localToWorld;
        public bool anchorBottom;
        public bool anchorTop;
        public float objectBottom;
        public float objectTop;
        public float anchorTolerance;

        // Vertex layouts, made on the main thread (a job can't make the managed array the params overload would).
        [ReadOnly] public NativeArray<VertexAttributeDescriptor> renderLayout;
        [ReadOnly] public NativeArray<VertexAttributeDescriptor> tangentLayout;
        [ReadOnly] public NativeArray<VertexAttributeDescriptor> positionLayout;

        public Mesh.MeshDataArray renderMeshes;
        public Mesh.MeshDataArray colliderMeshes;
        [WriteOnly] public NativeArray<SolidChunkInfo> chunks;
        // Per cell: the indices of the cells it shares a face with (each bond is reported from both sides).
        public NativeStream.Writer bonds;

        [StructLayout(LayoutKind.Sequential)]
        private struct Vertex {
            public float3 position;
            public float3 normal;
            public float2 uv;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TangentVertex {
            public float3 position;
            public float3 normal;
            public float4 tangent;
            public float2 uv;
        }

        public void Execute(int index) {
            int count = cells.BeginForEachIndex(index);
            int faceCount = count > 0 ? cells.Read<int>() : 0;
            var faceNormals = new NativeList<double3>(faceCount, Allocator.Temp);
            var faceTags = new NativeList<int>(faceCount, Allocator.Temp);
            var faceStarts = new NativeList<int>(faceCount, Allocator.Temp);
            var facePoints = new NativeList<double3>(faceCount * 8, Allocator.Temp);
            for (int f = 0; f < faceCount; f++) {
                faceNormals.Add(cells.Read<double3>());
                faceTags.Add(cells.Read<int>());
                int points = cells.Read<int>();
                faceStarts.Add(facePoints.Length);
                for (int k = 0; k < points; k++) {
                    facePoints.Add(cells.Read<double3>());
                }
            }

            cells.EndForEachIndex();
            faceStarts.Add(facePoints.Length);

            bonds.BeginForEachIndex(index);
            if (faceCount < 4) {
                chunks[index] = default;
                WriteEmpty(renderMeshes[index], positionLayout);
                WriteEmpty(colliderMeshes[index], positionLayout);
            } else {
                double volume = VolumeAndCentroid(faceStarts, facePoints, out double3 centroid);
                float3 pivot = ToLocal(centroid);
                bool anchored = anchorBottom || anchorTop ? IsAnchored(facePoints) : false;
                BuildMeshes(renderMeshes[index], colliderMeshes[index], faceNormals, faceTags, faceStarts, facePoints, pivot, out Bounds renderBounds, out Bounds colliderBounds);
                chunks[index] = new SolidChunkInfo {
                    pivot = pivot,
                    mass = (float)(volume * density),
                    anchored = anchored,
                    valid = true,
                    renderBounds = renderBounds,
                    colliderBounds = colliderBounds
                };

                for (int f = 0; f < faceCount; f++) {
                    if (faceTags[f] >= 0 && Area(faceStarts[f], faceStarts[f + 1], facePoints) > 1e-8) {
                        bonds.Write(faceTags[f]);
                    }
                }
            }

            bonds.EndForEachIndex();
            faceNormals.Dispose();
            faceTags.Dispose();
            faceStarts.Dispose();
            facePoints.Dispose();
        }

        private float3 ToLocal(double3 p) => new float3((float)(p.x / scale.x), (float)(p.y / scale.y), (float)(p.z / scale.z));

        private bool IsAnchored(NativeList<double3> points) {
            float bottom = float.MaxValue, top = float.MinValue;
            for (int i = 0; i < points.Length; i++) {
                float y = math.transform(localToWorld, ToLocal(points[i])).y;
                bottom = math.min(bottom, y);
                top = math.max(top, y);
            }

            return (anchorBottom && bottom <= objectBottom + anchorTolerance) || (anchorTop && top >= objectTop - anchorTolerance);
        }

        private static double Area(int start, int end, NativeList<double3> points) {
            double3 sum = default;
            for (int i = start + 1; i < end - 1; i++) {
                sum += math.cross(points[i] - points[start], points[i + 1] - points[start]);
            }

            return math.length(sum) * 0.5;
        }

        private static double VolumeAndCentroid(NativeList<int> starts, NativeList<double3> points, out double3 centroid) {
            double3 reference = default;
            for (int i = 0; i < points.Length; i++) {
                reference += points[i];
            }

            reference /= math.max(1, points.Length);
            double volume = 0;
            double3 weighted = default;
            for (int f = 0; f < starts.Length - 1; f++) {
                int start = starts[f], end = starts[f + 1];
                for (int i = start + 1; i < end - 1; i++) {
                    double3 a = points[start], b = points[i], c = points[i + 1];
                    double tetra = math.abs(math.dot(a - reference, math.cross(b - reference, c - reference))) / 6.0;
                    volume += tetra;
                    weighted += (reference + a + b + c) * (tetra * 0.25);
                }
            }

            centroid = volume > 1e-18 ? weighted / volume : reference;
            return volume;
        }

        private void BuildMeshes(Mesh.MeshData mesh, Mesh.MeshData collider, NativeList<double3> faceNormals, NativeList<int> faceTags, NativeList<int> faceStarts,
                                 NativeList<double3> facePoints, float3 pivot, out Bounds bounds, out Bounds colliderBounds) {
            int vertexCount = facePoints.Length;
            var positions = new NativeArray<float3>(vertexCount, Allocator.Temp);
            var normals = new NativeArray<float3>(vertexCount, Allocator.Temp);
            var uvs = new NativeArray<float2>(vertexCount, Allocator.Temp);
            var surface = new NativeList<int>(vertexCount * 3, Allocator.Temp);
            var interior = new NativeList<int>(vertexCount * 3, Allocator.Temp);

            for (int f = 0; f < faceNormals.Length; f++) {
                int start = faceStarts[f], end = faceStarts[f + 1], count = end - start;
                if (count < 3) {
                    continue;
                }

                double3 faceNormal = faceNormals[f];
                bool isSurface = faceTags[f] <= -2;
                // Normals go from scaled space to local space with the inverse transpose, i.e. times scale.
                float3 flatNormal = math.normalize(new float3((float)(faceNormal.x * scale.x), (float)(faceNormal.y * scale.y), (float)(faceNormal.z * scale.z)));
                double3 basisU = math.normalize(math.cross(faceNormal, math.abs(faceNormal.y) < 0.9 ? new double3(0, 1, 0) : new double3(1, 0, 0)));
                double3 basisV = math.cross(faceNormal, basisU);

                for (int k = start; k < end; k++) {
                    double3 p = facePoints[k];
                    positions[k] = ToLocal(p) - pivot;
                    float3 normal = flatNormal;
                    float2 uv = new float2((float)math.dot(p, basisU), (float)math.dot(p, basisV)) * interiorUvScale;
                    if (isSurface) {
                        SampleSurface(-faceTags[f] - 2, p, ref normal, ref uv);
                    }

                    normals[k] = normal;
                    uvs[k] = uv;
                }

                // Clipping doesn't track winding, so orient each face from its outward normal (Unity front faces:
                // Cross(b - a, c - a) points at the viewer).
                float3 newell = default;
                for (int k = 0; k < count; k++) {
                    newell += math.cross(positions[start + k], positions[start + (k + 1) % count]);
                }

                bool reverse = math.dot(newell, flatNormal) < 0f;
                NativeList<int> target = isSurface ? surface : interior;
                for (int k = 1; k < count - 1; k++) {
                    target.Add(start);
                    target.Add(start + (reverse ? k + 1 : k));
                    target.Add(start + (reverse ? k : k + 1));
                }
            }

            bounds = BoundsOf(positions);
            int indexCount = surface.Length + interior.Length;
            if (computeTangents) {
                var tangents = new NativeArray<float4>(vertexCount, Allocator.Temp);
                Tangents(positions, normals, uvs, surface, tangents);
                Tangents(positions, normals, uvs, interior, tangents);
                mesh.SetVertexBufferParams(vertexCount, tangentLayout);
                NativeArray<TangentVertex> data = mesh.GetVertexData<TangentVertex>();
                for (int i = 0; i < vertexCount; i++) {
                    data[i] = new TangentVertex { position = positions[i], normal = normals[i], tangent = tangents[i], uv = uvs[i] };
                }

                tangents.Dispose();
            } else {
                mesh.SetVertexBufferParams(vertexCount, renderLayout);
                NativeArray<Vertex> data = mesh.GetVertexData<Vertex>();
                for (int i = 0; i < vertexCount; i++) {
                    data[i] = new Vertex { position = positions[i], normal = normals[i], uv = uvs[i] };
                }
            }

            mesh.SetIndexBufferParams(indexCount, IndexFormat.UInt32);
            NativeArray<int> indices = mesh.GetIndexData<int>();
            for (int i = 0; i < surface.Length; i++) {
                indices[i] = surface[i];
            }

            for (int i = 0; i < interior.Length; i++) {
                indices[surface.Length + i] = interior[i];
            }

            mesh.subMeshCount = 2;
            const MeshUpdateFlags flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontNotifyMeshUsers;
            mesh.SetSubMesh(ChunkMesh.SurfaceSubmesh, new SubMeshDescriptor(0, surface.Length) { bounds = bounds, vertexCount = vertexCount }, flags);
            mesh.SetSubMesh(ChunkMesh.InteriorSubmesh, new SubMeshDescriptor(surface.Length, interior.Length) { bounds = bounds, vertexCount = vertexCount }, flags);
            BuildCollider(collider, positions, surface, interior, positionLayout, out colliderBounds);

            positions.Dispose();
            normals.Dispose();
            uvs.Dispose();
            surface.Dispose();
            interior.Dispose();
        }

        // Positions only, duplicate corners merged (as ChunkMesh.WeldedCollider): the render mesh repeats every corner once
        // per face, and PhysX only needs the unique points to build the convex hull.
        private static void BuildCollider(Mesh.MeshData mesh, NativeArray<float3> positions, NativeList<int> surface, NativeList<int> interior,
                                          NativeArray<VertexAttributeDescriptor> layout, out Bounds bounds) {
            var lookup = new NativeHashMap<int3, int>(positions.Length, Allocator.Temp);
            var unique = new NativeList<float3>(positions.Length / 3 + 1, Allocator.Temp);
            var remap = new NativeArray<int>(positions.Length, Allocator.Temp);
            for (int i = 0; i < positions.Length; i++) {
                float3 v = positions[i];
                var key = new int3((int)math.round(v.x * 1e5f), (int)math.round(v.y * 1e5f), (int)math.round(v.z * 1e5f));
                if (!lookup.TryGetValue(key, out int at)) {
                    at = unique.Length;
                    unique.Add(v);
                    lookup.Add(key, at);
                }

                remap[i] = at;
            }

            var welded = new NativeList<int>(surface.Length + interior.Length, Allocator.Temp);
            AddWelded(surface, remap, welded);
            AddWelded(interior, remap, welded);

            mesh.SetVertexBufferParams(unique.Length, layout);
            mesh.GetVertexData<float3>().CopyFrom(unique.AsArray());
            mesh.SetIndexBufferParams(welded.Length, IndexFormat.UInt32);
            mesh.GetIndexData<int>().CopyFrom(welded.AsArray());
            bounds = BoundsOf(unique.AsArray());
            mesh.subMeshCount = 1;
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, welded.Length) { bounds = bounds, vertexCount = unique.Length },
                MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontNotifyMeshUsers);

            lookup.Dispose();
            unique.Dispose();
            remap.Dispose();
            welded.Dispose();
        }

        private static void AddWelded(NativeList<int> triangles, NativeArray<int> remap, NativeList<int> welded) {
            for (int t = 0; t < triangles.Length; t += 3) {
                int a = remap[triangles[t]], b = remap[triangles[t + 1]], c = remap[triangles[t + 2]];
                if (a != b && b != c && a != c) {
                    welded.Add(a);
                    welded.Add(b);
                    welded.Add(c);
                }
            }
        }

        private static Bounds BoundsOf(NativeArray<float3> positions) {
            if (positions.Length == 0) {
                return default;
            }

            float3 min = positions[0], max = positions[0];
            for (int i = 1; i < positions.Length; i++) {
                min = math.min(min, positions[i]);
                max = math.max(max, positions[i]);
            }

            return new Bounds((min + max) * 0.5f, max - min);
        }

        private static void WriteEmpty(Mesh.MeshData mesh, NativeArray<VertexAttributeDescriptor> layout) {
            mesh.SetVertexBufferParams(0, layout);
            mesh.SetIndexBufferParams(0, IndexFormat.UInt32);
            mesh.subMeshCount = 0;
        }

        // Per-vertex tangents from each triangle's UV gradient, made orthogonal to the normal (faces never share vertices,
        // so each vertex only sums its own face's triangles).
        private static void Tangents(NativeArray<float3> positions, NativeArray<float3> normals, NativeArray<float2> uvs, NativeList<int> indices,
                                     NativeArray<float4> tangents) {
            var sumU = new NativeArray<float3>(positions.Length, Allocator.Temp);
            var sumV = new NativeArray<float3>(positions.Length, Allocator.Temp);
            for (int t = 0; t < indices.Length; t += 3) {
                int a = indices[t], b = indices[t + 1], c = indices[t + 2];
                float3 e1 = positions[b] - positions[a], e2 = positions[c] - positions[a];
                float2 d1 = uvs[b] - uvs[a], d2 = uvs[c] - uvs[a];
                float det = d1.x * d2.y - d2.x * d1.y;
                if (math.abs(det) < 1e-12f) {
                    continue;
                }

                float r = 1f / det;
                float3 u = (e1 * d2.y - e2 * d1.y) * r;
                float3 v = (e2 * d1.x - e1 * d2.x) * r;
                sumU[a] += u;
                sumU[b] += u;
                sumU[c] += u;
                sumV[a] += v;
                sumV[b] += v;
                sumV[c] += v;
            }

            for (int t = 0; t < indices.Length; t++) {
                int i = indices[t];
                float3 n = normals[i];
                float3 u = sumU[i] - n * math.dot(n, sumU[i]);
                u = math.lengthsq(u) > 1e-12f ? math.normalize(u) : math.normalize(math.cross(n, math.abs(n.y) < 0.9f ? new float3(0, 1, 0) : new float3(1, 0, 0)));
                float w = math.dot(math.cross(n, u), sumV[i]) < 0f ? -1f : 1f;
                tangents[i] = new float4(u, w);
            }

            sumU.Dispose();
            sumV.Dispose();
        }

        // Normal and UV of the original surface at a point on one of its planes, as ConvexShape.SampleSurface: the closest
        // point on the plane's own triangles, else on their neighbours (some meshes aren't perfectly convex).
        private void SampleSurface(int group, double3 p, ref float3 normal, ref float2 uv) {
            int2 range = shape.groupTriangleRanges[group];
            int bestTriangle = shape.groupTriangles[range.x];
            double bestDistance = double.MaxValue;
            double3 best = new double3(1, 0, 0);
            for (int i = range.x; i < range.x + range.y; i++) {
                Consider(shape.groupTriangles[i], p, 0, ref bestTriangle, ref bestDistance, ref best);
            }

            if (bestDistance > 1e-14) {
                for (int i = range.x; i < range.x + range.y; i++) {
                    int2 neighborRange = shape.neighborRanges[shape.groupTriangles[i] / 3];
                    for (int n = neighborRange.x; n < neighborRange.x + neighborRange.y; n++) {
                        Consider(shape.neighbors[n], p, 1e-12, ref bestTriangle, ref bestDistance, ref best);
                    }
                }
            }

            float3 w = (float3)best;
            int ia = shape.triangles[bestTriangle], ib = shape.triangles[bestTriangle + 1], ic = shape.triangles[bestTriangle + 2];
            if (shape.normals.Length == shape.vertices.Length) {
                normal = math.normalizesafe(shape.normals[ia] * w.x + shape.normals[ib] * w.y + shape.normals[ic] * w.z);
            }

            if (shape.uvs.Length == shape.vertices.Length) {
                uv = shape.uvs[ia] * w.x + shape.uvs[ib] * w.y + shape.uvs[ic] * w.z;
            }
        }

        private void Consider(int t, double3 p, double mustBeCloserBy, ref int bestTriangle, ref double bestDistance, ref double3 best) {
            double3 a = shape.vertices[shape.triangles[t]], b = shape.vertices[shape.triangles[t + 1]], c = shape.vertices[shape.triangles[t + 2]];
            double3 weights = ClosestOnTriangle(p, a, b, c);
            double distance = math.lengthsq(p - (a * weights.x + b * weights.y + c * weights.z));
            if (distance < bestDistance - mustBeCloserBy) {
                bestDistance = distance;
                bestTriangle = t;
                best = weights;
            }
        }

        // Closest point on triangle abc to p, as barycentric weights (Ericson, Real-Time Collision Detection 5.1.5).
        private static double3 ClosestOnTriangle(double3 p, double3 a, double3 b, double3 c) {
            double3 ab = b - a, ac = c - a, ap = p - a;
            double d1 = math.dot(ab, ap), d2 = math.dot(ac, ap);
            if (d1 <= 0 && d2 <= 0) {
                return new double3(1, 0, 0);
            }

            double3 bp = p - b;
            double d3 = math.dot(ab, bp), d4 = math.dot(ac, bp);
            if (d3 >= 0 && d4 <= d3) {
                return new double3(0, 1, 0);
            }

            double vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0) {
                double v = d1 / (d1 - d3);
                return new double3(1 - v, v, 0);
            }

            double3 cp = p - c;
            double d5 = math.dot(ab, cp), d6 = math.dot(ac, cp);
            if (d6 >= 0 && d5 <= d6) {
                return new double3(0, 0, 1);
            }

            double vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0) {
                double w = d2 / (d2 - d6);
                return new double3(1 - w, 0, w);
            }

            double va = d3 * d6 - d5 * d4;
            if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
                double w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return new double3(0, 1 - w, w);
            }

            double denominator = 1.0 / (va + vb + vc);
            double bv = vb * denominator;
            double bw = vc * denominator;
            return new double3(1 - bv - bw, bv, bw);
        }
    }
}
