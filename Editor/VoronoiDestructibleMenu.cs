using UnityEditor;
using UnityEngine;

namespace VoronoiDestruction.EditorTools {
    public static class VoronoiDestructibleMenu {
        // Adds VoronoiPanel to flat meshes and VoronoiSolid to everything else.
        [MenuItem("Tools/Voronoi Destruction/Make Selected Destructible")]
        public static void MakeSelectedDestructible() {
            foreach (GameObject go in Selection.gameObjects) {
                if (!go.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null || go.GetComponent<VoronoiFracture>() != null) {
                    continue;
                }

                Vector3 size = filter.sharedMesh.bounds.size;
                float thinnest = Mathf.Min(size.x, Mathf.Min(size.y, size.z));
                float widest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
                if (thinnest < widest * 0.01f) {
                    Undo.AddComponent<VoronoiPanel>(go);
                } else {
                    Undo.AddComponent<VoronoiSolid>(go);
                }
            }
        }

        [MenuItem("Tools/Voronoi Destruction/Make Selected Destructible", true)]
        private static bool CanMakeSelectedDestructible() {
            foreach (GameObject go in Selection.gameObjects) {
                if (go.GetComponent<MeshFilter>() != null) {
                    return true;
                }
            }

            return false;
        }
    }
}
