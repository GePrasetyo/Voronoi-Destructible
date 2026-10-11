using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using VoronoiDestruction.Jobs;

namespace VoronoiDestruction {
    // 3D Voronoi fracture of a solid convex mesh: Unity's Cube, Sphere, Capsule and Cylinder
    // (all convex). A non-convex mesh is treated as its convex shape. Flat meshes like Quad and
    // Plane have no volume; use VoronoiPanel for those.
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public class VoronoiSolid : VoronoiFracture {
        [Header("Solid fracture")]
        [Tooltip("Keeps chunk size constant: bigger objects get more chunks, not bigger chunks.")]
        [SerializeField, Min(1f)] private float chunksPerCubicMeter = 25f;
        [Tooltip("kg per cubic meter.")]
        [SerializeField, Min(1f)] private float density = 1000f;
        [SerializeField] private Material interiorMaterial;
        [SerializeField, Min(0.01f)] private float interiorUvScale = 1f;

        [Header("Support")]
        [Tooltip("Chunks at the object's lowest point (world Y) are held in place, like a pillar standing on the ground. " +
                 "With no anchors, the first hit turns the rest into a loose rigid body.")]
        [SerializeField] private bool anchorBottom;
        [Tooltip("Chunks at the object's highest point (world Y) are held in place, like something hanging from a ceiling.")]
        [SerializeField] private bool anchorTop;

        private MeshFilter meshFilter;
        private MeshRenderer meshRenderer;
        private ConvexShape shape;
        private Mesh shapeMesh;
        private Vector3 shapeScale;
        private int seedCount;

        private int previewKey;
        private ConvexCell[] previewCells;
        private Vector3 previewScale;

        protected override void OnEnable() {
            meshFilter = GetComponent<MeshFilter>();
            meshRenderer = GetComponent<MeshRenderer>();
            base.OnEnable();
        }

        protected override bool GenerateChunks(List<ChunkBuild> output, List<(int a, int b)> bondPairs) {
            Vector3 scale = WorldScale();
            if (!TryGetShape(scale, out ConvexShape convex)) {
                return false;
            }

            List<Double3> seeds = GenerateSeeds(convex);
            seedCount = seeds.Count;
            ConvexCell[] cells = ConvexVoronoi3D.ComputeCells(seeds, convex);

            WorldHeightRange(convex.vertices, scale, out float objectBottom, out float objectTop);
            float tolerance = Mathf.Max(0.01f, (objectTop - objectBottom) * 0.02f);
            var pairs = new HashSet<long>();

            for (int i = 0; i < cells.Length; i++) {
                ConvexCell cell = cells[i];
                if (cell.faces.Count < 4) {
                    output.Add(default);
                    continue;
                }

                double volume = cell.VolumeAndCentroid(out Double3 centroid);
                Vector3 pivot = ToLocal(centroid, scale);
                Mesh mesh = SolidChunkMesh.Build(cell, convex, scale, pivot, interiorUvScale, NeedsTangents);

                bool anchored = false;
                if (anchorBottom || anchorTop) {
                    var points = new List<Double3>();
                    foreach (CellFace face in cell.faces) {
                        points.AddRange(face.points);
                    }

                    WorldHeightRange(points, scale, out float chunkBottom, out float chunkTop);
                    anchored = (anchorBottom && chunkBottom <= objectBottom + tolerance) || (anchorTop && chunkTop >= objectTop - tolerance);
                }

                output.Add(new ChunkBuild { render = mesh, collider = ChunkMesh.WeldedCollider(mesh), pivot = pivot, mass = (float)(volume * density), anchored = anchored });

                foreach (CellFace face in cell.faces) {
                    if (face.tag >= 0 && face.Area() > 1e-8) {
                        pairs.Add((long)Math.Min(i, face.tag) * cells.Length + Math.Max(i, face.tag));
                    }
                }
            }

            foreach (long key in pairs) {
                bondPairs.Add(((int)(key / cells.Length), (int)(key % cells.Length)));
            }

            return true;
        }

        // The same cut and chunks as GenerateChunks, on worker threads: the cells (SolidCellsJob), then each cell's render and
        // collider mesh data, pivot, mass, anchoring and bonds (SolidChunkMeshJob).
        protected override ChunkJob ScheduleChunks() {
            Vector3 scale = WorldScale();
            if (!TryGetShape(scale, out ConvexShape convex)) {
                return null;
            }

            List<Double3> seedList = GenerateSeeds(convex);
            seedCount = seedList.Count;
            WorldHeightRange(convex.vertices, scale, out float objectBottom, out float objectTop);
            return new SolidJob(convex, seedList, scale, interiorUvScale, NeedsTangents, density, transform.localToWorldMatrix,
                anchorBottom, anchorTop, objectBottom, objectTop, Mathf.Max(0.01f, (objectTop - objectBottom) * 0.02f));
        }

        private sealed class SolidJob : ChunkJob {
            private readonly int count;
            private NativeArray<double3> seeds;
            private NativeArray<ShapePlane> planes;
            private SolidShapeData shape;
            private NativeStream cells;
            private NativeStream bondStream;
            private NativeArray<SolidChunkInfo> chunkInfos;
            private NativeArray<UnityEngine.Rendering.VertexAttributeDescriptor> renderLayout;
            private NativeArray<UnityEngine.Rendering.VertexAttributeDescriptor> tangentLayout;
            private NativeArray<UnityEngine.Rendering.VertexAttributeDescriptor> positionLayout;
            private Mesh.MeshDataArray renderData;
            private Mesh.MeshDataArray colliderData;
            private bool renderDataOwned;
            private bool colliderDataOwned;

            public SolidJob(ConvexShape convex, List<Double3> seedList, Vector3 scale, float interiorUvScale, bool tangents, float density,
                            Matrix4x4 localToWorld, bool anchorBottom, bool anchorTop, float objectBottom, float objectTop, float tolerance) {
                count = seedList.Count;
                seeds = new NativeArray<double3>(count, Allocator.Persistent);
                for (int i = 0; i < count; i++) {
                    seeds[i] = new double3(seedList[i].x, seedList[i].y, seedList[i].z);
                }

                planes = new NativeArray<ShapePlane>(convex.groups.Count, Allocator.Persistent);
                for (int g = 0; g < convex.groups.Count; g++) {
                    ConvexShape.PlaneGroup group = convex.groups[g];
                    planes[g] = new ShapePlane { normal = new double3(group.normal.x, group.normal.y, group.normal.z), offset = group.offset };
                }

                shape = Flatten(convex);
                cells = new NativeStream(count, Allocator.Persistent);
                bondStream = new NativeStream(count, Allocator.Persistent);
                chunkInfos = new NativeArray<SolidChunkInfo>(count, Allocator.Persistent);
                renderLayout = SolidChunkMeshJob.Layout(true, false, Allocator.Persistent);
                tangentLayout = SolidChunkMeshJob.Layout(true, true, Allocator.Persistent);
                positionLayout = SolidChunkMeshJob.Layout(false, false, Allocator.Persistent);
                renderData = Mesh.AllocateWritableMeshData(count);
                colliderData = Mesh.AllocateWritableMeshData(count);
                renderDataOwned = true;
                colliderDataOwned = true;
                CellCount = count;

                Double3 padding = (convex.max - convex.min) * 0.01 + new Double3(1e-4, 1e-4, 1e-4);
                Double3 boxMin = convex.min - padding, boxMax = convex.max + padding;
                JobHandle cut = new SolidCellsJob {
                    seeds = seeds,
                    planes = planes,
                    boxMin = new double3(boxMin.x, boxMin.y, boxMin.z),
                    boxMax = new double3(boxMax.x, boxMax.y, boxMax.z),
                    cells = cells.AsWriter()
                }.Schedule(count, 1);
                Handle = new SolidChunkMeshJob {
                    cells = cells.AsReader(),
                    shape = shape,
                    scale = scale,
                    interiorUvScale = interiorUvScale,
                    computeTangents = tangents,
                    density = density,
                    localToWorld = localToWorld,
                    anchorBottom = anchorBottom,
                    anchorTop = anchorTop,
                    objectBottom = objectBottom,
                    objectTop = objectTop,
                    anchorTolerance = tolerance,
                    renderLayout = renderLayout,
                    tangentLayout = tangentLayout,
                    positionLayout = positionLayout,
                    renderMeshes = renderData,
                    colliderMeshes = colliderData,
                    chunks = chunkInfos,
                    bonds = bondStream.AsWriter()
                }.Schedule(count, 1, cut);
            }

            public override void Collect(List<ChunkBuild> output, List<(int a, int b)> bondPairs) {
                var renders = new Mesh[count];
                var colliders = new Mesh[count];
                for (int i = 0; i < count; i++) {
                    renders[i] = new Mesh { name = "VoronoiSolidChunk" };
                    colliders[i] = new Mesh { name = "VoronoiChunkCollider" };
                }

                const UnityEngine.Rendering.MeshUpdateFlags flags = UnityEngine.Rendering.MeshUpdateFlags.DontRecalculateBounds |
                                                                    UnityEngine.Rendering.MeshUpdateFlags.DontValidateIndices;
                // Each array is given up before it is applied: one that fails is leaked rather than freed twice.
                renderDataOwned = false;
                Mesh.ApplyAndDisposeWritableMeshData(renderData, renders, flags);
                colliderDataOwned = false;
                Mesh.ApplyAndDisposeWritableMeshData(colliderData, colliders, flags);

                for (int i = 0; i < count; i++) {
                    SolidChunkInfo info = chunkInfos[i];
                    if (!info.valid) {
                        Discard(renders[i]);
                        Discard(colliders[i]);
                        output.Add(default);
                        continue;
                    }

                    renders[i].bounds = info.renderBounds;
                    colliders[i].bounds = info.colliderBounds;
                    output.Add(new ChunkBuild { render = renders[i], collider = colliders[i], pivot = info.pivot, mass = info.mass, anchored = info.anchored });
                }

                // Each shared face is reported by both of its cells: one bond per pair, in a fixed order.
                var pairs = new SortedSet<long>();
                NativeStream.Reader reader = bondStream.AsReader();
                for (int i = 0; i < count; i++) {
                    int bonds = reader.BeginForEachIndex(i);
                    for (int k = 0; k < bonds; k++) {
                        int j = reader.Read<int>();
                        pairs.Add((long)Math.Min(i, j) * count + Math.Max(i, j));
                    }

                    reader.EndForEachIndex();
                }

                foreach (long key in pairs) {
                    bondPairs.Add(((int)(key / count), (int)(key % count)));
                }
            }

            public override void Dispose() {
                if (renderDataOwned) {
                    renderData.Dispose();
                    renderDataOwned = false;
                }

                if (colliderDataOwned) {
                    colliderData.Dispose();
                    colliderDataOwned = false;
                }

                seeds.Dispose();
                planes.Dispose();
                renderLayout.Dispose();
                tangentLayout.Dispose();
                positionLayout.Dispose();
                shape.Dispose();
                cells.Dispose();
                bondStream.Dispose();
                chunkInfos.Dispose();
            }

            private static SolidShapeData Flatten(ConvexShape convex) {
                int vertexCount = convex.vertices.Length;
                var data = new SolidShapeData {
                    vertices = new NativeArray<double3>(vertexCount, Allocator.Persistent),
                    normals = new NativeArray<float3>(convex.normals.Length == vertexCount ? vertexCount : 0, Allocator.Persistent),
                    uvs = new NativeArray<float2>(convex.uvs.Length == vertexCount ? vertexCount : 0, Allocator.Persistent),
                    triangles = new NativeArray<int>(convex.triangles, Allocator.Persistent),
                    groupTriangleRanges = new NativeArray<int2>(convex.groups.Count, Allocator.Persistent)
                };

                for (int i = 0; i < vertexCount; i++) {
                    data.vertices[i] = new double3(convex.vertices[i].x, convex.vertices[i].y, convex.vertices[i].z);
                }

                for (int i = 0; i < data.normals.Length; i++) {
                    data.normals[i] = convex.normals[i];
                }

                for (int i = 0; i < data.uvs.Length; i++) {
                    data.uvs[i] = convex.uvs[i];
                }

                var groupTriangles = new List<int>();
                for (int g = 0; g < convex.groups.Count; g++) {
                    List<int> triangles = convex.groups[g].triangles;
                    data.groupTriangleRanges[g] = new int2(groupTriangles.Count, triangles.Count);
                    groupTriangles.AddRange(triangles);
                }

                data.groupTriangles = new NativeArray<int>(groupTriangles.ToArray(), Allocator.Persistent);

                int triangleCount = convex.triangles.Length / 3;
                data.neighborRanges = new NativeArray<int2>(triangleCount, Allocator.Persistent);
                var neighbors = new List<int>();
                for (int t = 0; t < triangleCount; t++) {
                    List<int> around = convex.NeighborsOf(t);
                    data.neighborRanges[t] = new int2(neighbors.Count, around.Count);
                    neighbors.AddRange(around);
                }

                data.neighbors = new NativeArray<int>(neighbors.ToArray(), Allocator.Persistent);
                return data;
            }
        }

        protected override string Describe() => shape != null ? $"{shapeMesh.name}, {shape.volume:0.###} m^3, {seedCount} seeds" : name;

        protected override void HashInputs(ref Hash128 hash) {
            Vector3 scale = WorldScale();
            TryGetShape(scale, out _);
            HashMesh(ref hash, meshFilter != null ? meshFilter.sharedMesh : GetComponent<MeshFilter>().sharedMesh);
            hash.Append(chunksPerCubicMeter);
            hash.Append(density);
            hash.Append(interiorUvScale);
            hash.Append(anchorBottom ? 1 : 0);
            hash.Append(anchorTop ? 1 : 0);
            if (anchorBottom || anchorTop) {
                HashRotation(ref hash, transform.rotation);
            }
        }

        protected override Material[] ChunkMaterials() {
            Material surface = (meshRenderer != null ? meshRenderer : GetComponent<MeshRenderer>()).sharedMaterial;
            return new[] { surface, interiorMaterial != null ? interiorMaterial : surface };
        }

        protected override void OnFractured() => HideSourceMesh();

        protected override void DrawPreviewGizmo() {
            Vector3 scale = WorldScale();
            if (!TryGetShape(scale, out ConvexShape convex)) {
                return;
            }

            int key = HashCode.Combine(shapeMesh, scale, chunksPerCubicMeter, Jitter, Seed);
            if (previewCells == null || key != previewKey) {
                previewCells = ConvexVoronoi3D.ComputeCells(GenerateSeeds(convex), convex);
                previewKey = key;
                previewScale = scale;
            }

            foreach (ConvexCell cell in previewCells) {
                foreach (CellFace face in cell.faces) {
                    if (face.IsSurface) {
                        continue;
                    }

                    for (int i = 0; i < face.points.Count; i++) {
                        Gizmos.DrawLine(ToLocal(face.points[i], previewScale), ToLocal(face.points[(i + 1) % face.points.Count], previewScale));
                    }
                }
            }
        }

        private bool TryGetShape(Vector3 scale, out ConvexShape convex) {
            convex = null;
            Mesh mesh = meshFilter != null ? meshFilter.sharedMesh : GetComponent<MeshFilter>().sharedMesh;
            if (mesh == null) {
                return false;
            }

            if (!mesh.isReadable) {
                if (Application.isPlaying) {
                    Debug.LogWarning($"[VoronoiSolid] {name}: enable Read/Write on '{mesh.name}' so its vertices can be read.", this);
                }

                return false;
            }

            if (shape == null || mesh != shapeMesh || scale != shapeScale) {
                shape = ConvexShape.FromMesh(mesh, scale);
                shapeMesh = mesh;
                shapeScale = scale;
            }

            if (shape.volume < 1e-6) {
                if (Application.isPlaying) {
                    Debug.LogWarning($"[VoronoiSolid] {name}: '{mesh.name}' is flat. Use VoronoiPanel for Quad and Plane.", this);
                }

                return false;
            }

            convex = shape;
            return true;
        }

        // Jittered 3D grid over the bounds, sized so the cells inside the shape add up to the
        // target count. Every grid cell consumes its random numbers, so the result only depends
        // on the seed and the shape.
        private List<Double3> GenerateSeeds(ConvexShape convex) {
            var random = new System.Random(Seed);
            int target = Mathf.Max(2, Mathf.RoundToInt((float)convex.volume * chunksPerCubicMeter));
            double cellSize = Math.Pow(convex.volume / target, 1.0 / 3.0);
            Double3 size = convex.max - convex.min;
            int nx = Math.Max(1, (int)Math.Round(size.x / cellSize));
            int ny = Math.Max(1, (int)Math.Round(size.y / cellSize));
            int nz = Math.Max(1, (int)Math.Round(size.z / cellSize));
            var step = new Double3(size.x / nx, size.y / ny, size.z / nz);
            double margin = Math.Min(step.x, Math.Min(step.y, step.z)) * 0.02;

            var seeds = new List<Double3>();
            for (int z = 0; z < nz; z++) {
                for (int y = 0; y < ny; y++) {
                    for (int x = 0; x < nx; x++) {
                        double jx = (random.NextDouble() - 0.5) * Jitter;
                        double jy = (random.NextDouble() - 0.5) * Jitter;
                        double jz = (random.NextDouble() - 0.5) * Jitter;
                        var p = new Double3(convex.min.x + (x + 0.5 + jx) * step.x, convex.min.y + (y + 0.5 + jy) * step.y, convex.min.z + (z + 0.5 + jz) * step.z);
                        if (convex.Contains(p, margin)) {
                            seeds.Add(p);
                        }
                    }
                }
            }

            if (seeds.Count == 0) {
                seeds.Add((convex.min + convex.max) * 0.5);
            }

            return seeds;
        }

        private Vector3 WorldScale() {
            Vector3 s = transform.lossyScale;
            return new Vector3(Mathf.Max(1e-4f, Mathf.Abs(s.x)), Mathf.Max(1e-4f, Mathf.Abs(s.y)), Mathf.Max(1e-4f, Mathf.Abs(s.z)));
        }

        private static Vector3 ToLocal(Double3 p, Vector3 scale) {
            return new Vector3((float)(p.x / scale.x), (float)(p.y / scale.y), (float)(p.z / scale.z));
        }

        private void WorldHeightRange(IReadOnlyList<Double3> points, Vector3 scale, out float bottom, out float top) {
            bottom = float.MaxValue;
            top = float.MinValue;
            foreach (Double3 p in points) {
                float y = transform.TransformPoint(ToLocal(p, scale)).y;
                bottom = Mathf.Min(bottom, y);
                top = Mathf.Max(top, y);
            }
        }
    }
}
