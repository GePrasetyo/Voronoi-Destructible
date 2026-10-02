using UnityEngine;

namespace VoronoiDestruction {
    public class FractureChunk : MonoBehaviour {
        private Mesh renderMesh;
        private Mesh[] colliderMeshes;

        public VoronoiFracture Owner { get; private set; }
        public int Index { get; private set; }

        public void Init(VoronoiFracture owner, int index, Mesh render, Mesh[] colliders) {
            Owner = owner;
            Index = index;
            renderMesh = render;
            colliderMeshes = colliders;
        }

        private void OnDestroy() {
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
