using UnityEngine;

namespace VoronoiDestruction {
    // A solid wall whose size is only known at runtime (for example, built by the player).
    // Pivot is at the bottom center; the front face looks toward -Z.
    [DisallowMultipleComponent]
    public class VoronoiWall : PlanarFracture {
        [Header("Wall (size set at runtime by the player)")]
        [SerializeField] private Vector2 size = new Vector2(4f, 3f);
        [SerializeField, Min(0.01f)] private float thickness = 0.25f;
        [Tooltip("kg per cubic meter.")]
        [SerializeField, Min(1f)] private float density = 1000f;
        [SerializeField] private Material surfaceMaterial;
        [SerializeField] private Material interiorMaterial;
        [SerializeField, Min(0.01f)] private float uvScale = 1f;

        protected override void HashPlanarInputs(ref Hash128 hash) {
            hash.Append(size.x);
            hash.Append(size.y);
            hash.Append(thickness);
            hash.Append(density);
            hash.Append(uvScale);
        }

        // Entry point for player-built walls: size comes from gameplay, not from an asset.
        public void Build(Vector2 newSize, float newThickness) {
            size = newSize;
            thickness = newThickness;
            Fracture();
        }

        protected override bool TryGetLayout(out FractureLayout result) {
            result = new FractureLayout {
                origin = Vector3.zero,
                axisU = Vector3.right,
                axisV = Vector3.up,
                normal = Vector3.back,
                bounds = new Rect(-size.x * 0.5f, 0f, size.x, size.y),
                scaleU = 1f,
                scaleV = 1f,
                frontDepth = thickness * 0.5f
            };
            return size.x > 0f && size.y > 0f;
        }

        protected override void BuildChunkMeshes(Vector2[] polygon, Vector2 centroid, in FractureLayout plane, out Mesh render, out Mesh collider) {
            render = ChunkMesh.Build(polygon, centroid, plane, thickness, true, true, UvMap.Planar(uvScale), NeedsTangents);
            collider = ChunkMesh.WeldedCollider(render);
        }

        protected override float ChunkMass(float planeArea, in FractureLayout plane) => planeArea * thickness * density;

        protected override Material[] ChunkMaterials() {
            return new[] { surfaceMaterial, interiorMaterial != null ? interiorMaterial : surfaceMaterial };
        }

        protected override void DrawEditModeGizmo() {
            Gizmos.color = new Color(1f, 1f, 1f, 0.35f);
            Gizmos.DrawWireCube(new Vector3(0f, size.y * 0.5f, 0f), new Vector3(size.x, size.y, thickness));
        }
    }
}
