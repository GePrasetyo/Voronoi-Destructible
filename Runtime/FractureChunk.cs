using UnityEngine;

namespace VoronoiDestruction {
    public class FractureChunk : MonoBehaviour {
        private Mesh renderMesh;
        private Mesh[] colliderMeshes;
        // False for a baked chunk: its meshes are assets the bake owns.
        private bool ownsMeshes;
        // The render mesh handed to whoever draws the piece on as it leaves (LeavingPiece.TakeMesh): not destroyed here.
        private Mesh given;

        public VoronoiFracture Owner { get; private set; }
        public int Index { get; private set; }

        public void Init(VoronoiFracture owner, int index, Mesh render, Mesh[] colliders, bool owns = true) {
            Owner = owner;
            Index = index;
            renderMesh = render;
            colliderMeshes = colliders;
            ownsMeshes = owns;
        }

        /// <summary>Hands over the render mesh: true when this chunk made it (the taker destroys it), false for a bake's.</summary>
        internal bool GiveUp(Mesh mesh) {
            if (!ownsMeshes || mesh == null || mesh != renderMesh) {
                return false;
            }

            given = mesh;
            return true;
        }

        private void OnDestroy() {
            if (!ownsMeshes) {
                return;
            }

            if (renderMesh != null && renderMesh != given) {
                Destroy(renderMesh);
            }

            if (colliderMeshes == null) {
                return;
            }

            foreach (Mesh colliderMesh in colliderMeshes) {
                if (colliderMesh != null && colliderMesh != renderMesh && colliderMesh != given) {
                    Destroy(colliderMesh);
                }
            }
        }
    }
}
