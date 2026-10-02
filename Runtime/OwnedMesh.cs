using UnityEngine;

namespace VoronoiDestruction {
    // Destroys a runtime-created mesh together with the GameObject that shows it.
    public class OwnedMesh : MonoBehaviour {
        public Mesh mesh;

        private void OnDestroy() {
            if (mesh != null) {
                Destroy(mesh);
            }
        }
    }
}
