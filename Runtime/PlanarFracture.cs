using System;
using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    // 2D Voronoi on a plane, then each cell is turned into a flat or extruded chunk.
    // Used by walls (extruded) and flat meshes like Quad and Plane.
    public abstract class PlanarFracture : VoronoiFracture {
        [Header("Planar fracture")]
        [Tooltip("Keeps chunk size constant: bigger surfaces get more chunks, not bigger chunks.")]
        [SerializeField, Min(0.1f)] private float chunksPerSquareMeter = 4f;

        [Header("Support")]
        [Tooltip("Edges of the fracture plane that are held in place. Left/right = U min/max, bottom/top = V min/max.")]
        [SerializeField] private bool anchorBottom = true;
        [SerializeField] private bool anchorLeft;
        [SerializeField] private bool anchorRight;
        [SerializeField] private bool anchorTop;

        protected override void HashInputs(ref Hash128 hash) {
            hash.Append(chunksPerSquareMeter);
            hash.Append(anchorBottom ? 1 : 0);
            hash.Append(anchorLeft ? 1 : 0);
            hash.Append(anchorRight ? 1 : 0);
            hash.Append(anchorTop ? 1 : 0);
            HashPlanarInputs(ref hash);
        }

        // Each planar shape adds its own settings (its size, thickness, mesh, mass).
        protected abstract void HashPlanarInputs(ref Hash128 hash);

        private FractureLayout layout;
        private readonly List<VoronoiBond> voronoiBonds = new List<VoronoiBond>();
        private int previewKey;
        private Vector2[][] previewCells;

        // Plane placement in local space, recomputed at every fracture.
        protected abstract bool TryGetLayout(out FractureLayout result);
        protected abstract void BuildChunkMeshes(Vector2[] polygon, Vector2 centroid, in FractureLayout plane, out Mesh render, out Mesh collider);
        protected abstract float ChunkMass(float planeArea, in FractureLayout plane);

        protected void SetAnchors(bool bottom, bool left, bool right, bool top) {
            anchorBottom = bottom;
            anchorLeft = left;
            anchorRight = right;
            anchorTop = top;
        }

        protected override bool GenerateChunks(List<ChunkBuild> output, List<(int a, int b)> bondPairs) {
            if (!TryGetLayout(out layout)) {
                return false;
            }

            Vector2[][] cells = Voronoi2D.ComputeCells(GenerateSeeds(layout), layout.bounds, voronoiBonds);
            foreach (Vector2[] polygon in cells) {
                if (polygon.Length < 3) {
                    output.Add(default);
                    continue;
                }

                Vector2 centroid = ChunkMesh.Centroid(polygon, out float area);
                BuildChunkMeshes(polygon, centroid, layout, out Mesh render, out Mesh collider);
                output.Add(new ChunkBuild {
                    render = render,
                    collider = collider,
                    pivot = layout.ToLocal(centroid),
                    mass = ChunkMass(area, layout),
                    anchored = TouchesAnchor(polygon, layout.bounds)
                });
            }

            foreach (VoronoiBond bond in voronoiBonds) {
                bondPairs.Add((bond.a, bond.b));
            }

            return true;
        }

        protected override string Describe() => $"{layout.WorldWidth:0.##} x {layout.WorldHeight:0.##} m";

        // Measured along the plane, so the hit's depth on the front face doesn't matter.
        protected override float DamageDistance(Vector3 pivot, Vector3 worldPoint) {
            return layout.WorldDistance(layout.ToPlane(pivot), layout.ToPlane(transform.InverseTransformPoint(worldPoint)));
        }

        protected override Vector3 GizmoPoint(Vector3 pivot) => layout.ToLocal(layout.ToPlane(pivot), layout.frontDepth + 0.02f);

        protected override void DrawPreviewGizmo() {
            if (!TryGetLayout(out FractureLayout plane)) {
                return;
            }

            int key = HashCode.Combine(plane.bounds, plane.scaleU, plane.scaleV, chunksPerSquareMeter, Jitter, Seed);
            if (previewCells == null || key != previewKey) {
                previewCells = Voronoi2D.ComputeCells(GenerateSeeds(plane), plane.bounds, new List<VoronoiBond>());
                previewKey = key;
            }

            float depth = plane.frontDepth + 0.005f;
            foreach (Vector2[] cell in previewCells) {
                for (int i = 0; i < cell.Length; i++) {
                    Gizmos.DrawLine(plane.ToLocal(cell[i], depth), plane.ToLocal(cell[(i + 1) % cell.Length], depth));
                }
            }
        }

        // Jittered grid: one seed per grid cell keeps chunk sizes even and seeds never overlap.
        // The grid is laid out in world meters so scaled objects get evenly sized chunks too.
        private List<Vector2> GenerateSeeds(in FractureLayout plane) {
            var random = new System.Random(Seed);
            Rect bounds = plane.bounds;
            float worldWidth = plane.WorldWidth;
            float worldHeight = plane.WorldHeight;
            int target = Mathf.Max(1, Mathf.RoundToInt(worldWidth * worldHeight * chunksPerSquareMeter));
            int columns = Mathf.Max(1, Mathf.RoundToInt(Mathf.Sqrt(target * worldWidth / worldHeight)));
            int rows = Mathf.Max(1, Mathf.RoundToInt((float)target / columns));
            float cellWidth = bounds.width / columns;
            float cellHeight = bounds.height / rows;

            var seeds = new List<Vector2>(columns * rows);
            for (int y = 0; y < rows; y++) {
                for (int x = 0; x < columns; x++) {
                    float jx = ((float)random.NextDouble() - 0.5f) * Jitter;
                    float jy = ((float)random.NextDouble() - 0.5f) * Jitter;
                    seeds.Add(new Vector2(bounds.xMin + (x + 0.5f + jx) * cellWidth, bounds.yMin + (y + 0.5f + jy) * cellHeight));
                }
            }

            return seeds;
        }

        private bool TouchesAnchor(Vector2[] polygon, Rect bounds) {
            for (int i = 0; i < polygon.Length; i++) {
                Vector2 a = polygon[i];
                Vector2 b = polygon[(i + 1) % polygon.Length];
                if (!ChunkMesh.IsOnOutline(a, b, bounds) || (b - a).sqrMagnitude < 1e-8f) {
                    continue;
                }

                float midX = (a.x + b.x) * 0.5f;
                float midY = (a.y + b.y) * 0.5f;
                if ((anchorBottom && Mathf.Abs(midY - bounds.yMin) < 1e-4f) ||
                    (anchorTop && Mathf.Abs(midY - bounds.yMax) < 1e-4f) ||
                    (anchorLeft && Mathf.Abs(midX - bounds.xMin) < 1e-4f) ||
                    (anchorRight && Mathf.Abs(midX - bounds.xMax) < 1e-4f)) {
                    return true;
                }
            }

            return false;
        }
    }
}
