using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    /// <summary>
    /// A broken piece on its way out (<see cref="VoronoiFracture.PieceLeaving"/>), as it looks in the moment before it is
    /// destroyed: a loose chunk, or a fallen island with its merged mesh or its chunks.
    /// </summary>
    public readonly struct LeavingPiece {
        public LeavingPiece(GameObject piece) {
            GameObject = piece;
        }

        public GameObject GameObject { get; }

        /// <summary>Fills <paramref name="output"/> with the renderers drawing the piece now (enabled, on active objects).</summary>
        public void GetRenderers(List<MeshRenderer> output) {
            GameObject.GetComponentsInChildren(false, output);
            output.RemoveAll(renderer => !renderer.enabled);
        }

        /// <summary>
        /// The mesh <paramref name="renderer"/> draws, kept alive past the piece. True when the piece made it at runtime: the
        /// caller owns it now and destroys it when done. False when it belongs to a bake (an asset): never destroy it.
        /// </summary>
        public bool TakeMesh(MeshRenderer renderer, out Mesh mesh) {
            mesh = renderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
            if (mesh == null) {
                return false;
            }

            if (renderer.TryGetComponent(out FractureChunk chunk)) {
                return chunk.GiveUp(mesh);
            }

            if (renderer.TryGetComponent(out OwnedMesh owned) && owned.mesh == mesh) {
                owned.mesh = null;
                return true;
            }

            return false;
        }
    }
}
