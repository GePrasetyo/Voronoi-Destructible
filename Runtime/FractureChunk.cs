using UnityEngine;

namespace VoronoiDestruction {
    public class FractureChunk : MonoBehaviour {
        private Mesh renderMesh;
        private Mesh[] colliderMeshes;
        // False for a baked chunk: its meshes are assets the bake owns.
        private bool ownsMeshes;

        public VoronoiFracture Owner { get; private set; }
        public int Index { get; private set; }

        public void Init(VoronoiFracture owner, int index, Mesh render, Mesh[] colliders, bool owns = true) {
            Owner = owner;
            Index = index;
            renderMesh = render;
            colliderMeshes = colliders;
            ownsMeshes = owns;
        }

        private void OnDestroy() {
            if (!ownsMeshes) {
                return;
            }

            if (renderMesh != null) {
                Destroy(renderMesh);
            }

            if (colliderMeshes == null) {
                return;
            }

            foreach (Mesh colliderMesh in colliderMeshes) {
                if (colliderMesh != null && colliderMesh != renderMesh) {
                    Destroy(colliderMesh);
                }
            }
        }
    }
}
