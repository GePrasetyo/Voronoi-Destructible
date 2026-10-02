using UnityEditor;
using UnityEngine;

namespace VoronoiDestruction.EditorTools {
    public static class VoronoiDestructibleMenu {
        private const string BuiltinResources = "Library/unity default resources";

        // Flat meshes get VoronoiPanel and Unity's built-in solids get VoronoiSolid. Anything else
        // (an imported model, or an object whose meshes sit on its children) gets VoronoiProp.
        [MenuItem("Tools/Voronoi Destruction/Make Selected Destructible")]
        public static void MakeSelectedDestructible() {
            foreach (GameObject go in Selection.gameObjects) {
                if (go.GetComponent<VoronoiFracture>() != null) {
                    continue;
                }

                MeshRenderer[] renderers = go.GetComponentsInChildren<MeshRenderer>();
                if (!go.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null || renderers.Length > 1) {
                    if (renderers.Length > 0) {
                        AddProp(go, renderers);
                    }

                    continue;
                }

                Vector3 size = filter.sharedMesh.bounds.size;
                float thinnest = Mathf.Min(size.x, Mathf.Min(size.y, size.z));
                float widest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
                if (thinnest < widest * 0.01f) {
                    Undo.AddComponent<VoronoiPanel>(go);
                } else if (AssetDatabase.GetAssetPath(filter.sharedMesh) == BuiltinResources) {
                    Undo.AddComponent<VoronoiSolid>(go);
                } else {
                    AddProp(go, renderers);
                }
            }
        }

        [MenuItem("Tools/Voronoi Destruction/Make Selected Destructible", true)]
        private static bool CanMakeSelectedDestructible() {
            foreach (GameObject go in Selection.gameObjects) {
                if (go.GetComponentInChildren<MeshRenderer>() != null) {
                    return true;
                }
            }

            return false;
        }

        // VoronoiProp reads the meshes' triangles at load time, so it can't use meshes without Read/Write.
        private static void AddProp(GameObject go, MeshRenderer[] renderers) {
            Undo.AddComponent<VoronoiProp>(go);
            foreach (MeshRenderer meshRenderer in renderers) {
                if (meshRenderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh != null && !filter.sharedMesh.isReadable) {
                    Debug.LogWarning($"[VoronoiDestruction] {go.name}: turn on Read/Write in the import settings of " +
                                     $"'{AssetDatabase.GetAssetPath(filter.sharedMesh)}', or VoronoiProp leaves '{filter.sharedMesh.name}' out.", go);
                }
            }
        }
    }
}
