using UnityEngine;

namespace VoronoiDestruction {
    public class FractureChunk : MonoBehaviour {
        private Mesh renderMesh;
        private Mesh colliderMesh;

        public VoronoiFracture Owner { get; private set; }
        public int Index { get; private set; }

        public void Init(VoronoiFracture owner, int index, Mesh render, Mesh collider) {
            Owner = owner;
            Index = index;
            renderMesh = render;
            colliderMesh = collider;
        }

        private void OnDestroy() {
            if (renderMesh != null) {
                Destroy(renderMesh);
            }

            if (colliderMesh != null && colliderMesh != renderMesh) {
                Destroy(colliderMesh);
            }
        }
    }
}
