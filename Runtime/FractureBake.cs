using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    /// <summary>
    /// A fracture computed ahead, in the editor (or by the build, for objects with Bake In Build on): every chunk's render
    /// and collider mesh, pivot, mass and anchoring, and the bonds between chunks, saved as an asset with the meshes inside
    /// it. A fracture whose settings still give the same <see cref="Key"/> uses it instead of computing the cut at load;
    /// one whose settings changed (or that was never baked) fractures at runtime as usual.
    /// </summary>
    public sealed class FractureBake : ScriptableObject {
        [SerializeField] private Hash128 key;
        [SerializeField] private Mesh[] renderMeshes = new Mesh[0];
        [SerializeField] private Mesh[] colliderMeshes = new Mesh[0];
        [SerializeField] private Vector3[] pivots = new Vector3[0];
        [SerializeField] private float[] masses = new float[0];
        [SerializeField] private bool[] anchored = new bool[0];
        [SerializeField] private Vector2Int[] bonds = new Vector2Int[0];

        /// <summary>The settings the chunks were baked from (see <see cref="VoronoiFracture.BakeKey"/>).</summary>
        public Hash128 Key => key;

        public int ChunkCount => renderMeshes.Length;

        // Fills a bake from computed chunks (editor). Empty cells keep a null render mesh.
        internal void Set(Hash128 bakeKey, Mesh[] renders, Mesh[] colliders, Vector3[] chunkPivots, float[] chunkMasses, bool[] chunkAnchored, Vector2Int[] chunkBonds) {
            key = bakeKey;
            renderMeshes = renders;
            colliderMeshes = colliders;
            pivots = chunkPivots;
            masses = chunkMasses;
            anchored = chunkAnchored;
            bonds = chunkBonds;
        }

        internal Mesh RenderMesh(int index) => renderMeshes[index];
        internal Mesh ColliderMesh(int index) => colliderMeshes[index];
        internal Vector3 Pivot(int index) => pivots[index];
        internal float Mass(int index) => masses[index];
        internal bool Anchored(int index) => anchored[index];

        internal void AddBonds(List<(int a, int b)> output) {
            foreach (Vector2Int bond in bonds) {
                output.Add((bond.x, bond.y));
            }
        }
    }
}
