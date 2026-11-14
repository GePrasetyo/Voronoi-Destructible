using System;
using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    /// <summary>
    /// A fracture computed ahead, in the editor (or by the build, for objects with Bake In Build on): every chunk's render
    /// and collider meshes, pivot, mass and anchoring, and the bonds between chunks, saved as an asset with the meshes inside
    /// it. A fracture whose settings still give the same <see cref="Key"/> uses it instead of computing the cut at load;
    /// one whose settings changed (or that was never baked) fractures at runtime as usual. A chunk has one collider (a cell
    /// of a convex shape), or several for a shape whose chunks can hold separate parts (a model's, <see cref="VoronoiProp"/>).
    /// </summary>
    public sealed class FractureBake : ScriptableObject {
        [SerializeField] private Hash128 key;
        [SerializeField] private Mesh[] renderMeshes = new Mesh[0];
        [SerializeField] private Mesh[] colliderMeshes = new Mesh[0];
        // Where each chunk's colliders start in colliderMeshes (one entry per chunk, then the end), for a shape whose
        // chunks can hold several; empty when every chunk has one, at its own index.
        [SerializeField] private int[] colliderStarts = new int[0];
        [SerializeField] private Vector3[] pivots = new Vector3[0];
        [SerializeField] private float[] masses = new float[0];
        [SerializeField] private bool[] anchored = new bool[0];
        [SerializeField] private Vector2Int[] bonds = new Vector2Int[0];

        /// <summary>The settings the chunks were baked from (see <see cref="VoronoiFracture.BakeKey"/>).</summary>
        public Hash128 Key => key;

        public int ChunkCount => renderMeshes.Length;

        // Fills a bake from computed chunks (editor): each chunk's colliders, several each when colliderSets. Empty cells
        // keep a null render mesh and no colliders.
        internal void Set(Hash128 bakeKey, Mesh[] renders, Mesh[][] colliders, bool colliderSets, Vector3[] chunkPivots, float[] chunkMasses, bool[] chunkAnchored, Vector2Int[] chunkBonds) {
            key = bakeKey;
            renderMeshes = renders;
            if (colliderSets) {
                var flat = new List<Mesh>();
                colliderStarts = new int[colliders.Length + 1];
                for (int i = 0; i < colliders.Length; i++) {
                    colliderStarts[i] = flat.Count;
                    flat.AddRange(colliders[i]);
                }

                colliderStarts[colliders.Length] = flat.Count;
                colliderMeshes = flat.ToArray();
            } else {
                colliderStarts = new int[0];
                colliderMeshes = new Mesh[colliders.Length];
                for (int i = 0; i < colliders.Length; i++) {
                    colliderMeshes[i] = colliders[i].Length > 0 ? colliders[i][0] : null;
                }
            }

            pivots = chunkPivots;
            masses = chunkMasses;
            anchored = chunkAnchored;
            bonds = chunkBonds;
        }

        // The chunks can hold several colliders each (ColliderSet), rather than one each (ColliderMesh).
        internal bool HasColliderSets => colliderStarts.Length > 0;

        internal Mesh RenderMesh(int index) => renderMeshes[index];
        internal Mesh ColliderMesh(int index) => colliderMeshes[index];
        internal Vector3 Pivot(int index) => pivots[index];
        internal float Mass(int index) => masses[index];
        internal bool Anchored(int index) => anchored[index];

        // A chunk's colliders, in a bake whose chunks can hold several.
        internal Mesh[] ColliderSet(int index) {
            int start = colliderStarts[index];
            var set = new Mesh[colliderStarts[index + 1] - start];
            Array.Copy(colliderMeshes, start, set, 0, set.Length);
            return set;
        }

        internal void AddBonds(List<(int a, int b)> output) {
            foreach (Vector2Int bond in bonds) {
                output.Add((bond.x, bond.y));
            }
        }
    }
}
