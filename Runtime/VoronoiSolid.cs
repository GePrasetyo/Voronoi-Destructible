using System;
using System.Collections.Generic;
using UnityEngine;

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

        protected override string Describe() => $"{shapeMesh.name}, {shape.volume:0.###} m^3, {seedCount} seeds";

        protected override Material[] ChunkMaterials() {
            Material surface = meshRenderer.sharedMaterial;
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
