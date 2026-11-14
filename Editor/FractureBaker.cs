using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace VoronoiDestruction.EditorTools {
    /// <summary>
    /// Bakes fractures ahead (see <see cref="FractureBake"/>): computes an object's chunks in the editor, the same way a
    /// fracture does at load, and saves them in one asset (the chunk meshes inside it) next to the object's prefab or
    /// scene. The object then uses the bake while its settings still match.
    /// </summary>
    public static class FractureBaker {
        private const string MenuRoot = "Tools/Voronoi Destruction/";

        /// <summary>
        /// Bakes <paramref name="fracture"/> into its bake asset (made in <paramref name="folder"/>, by default beside its prefab
        /// or scene, if it has none) and assigns it. Null when it can't be baked.
        /// </summary>
        public static FractureBake Bake(VoronoiFracture fracture, string folder = null) {
            VoronoiFracture.BakeResult result = fracture.ComputeForBake();
            if (result == null) {
                Debug.LogWarning($"[FractureBaker] {fracture.name}: nothing to bake (it makes no chunks).", fracture);
                return null;
            }

            FractureBake bake = fracture.Bake;
            string path = bake != null ? AssetDatabase.GetAssetPath(bake) : null;
            if (string.IsNullOrEmpty(path)) {
                bake = ScriptableObject.CreateInstance<FractureBake>();
                path = AssetDatabase.GenerateUniqueAssetPath(Path.Combine(folder ?? FolderOf(fracture),$"{BakeName(fracture)}.asset").Replace('\\', '/'));
                AssetDatabase.CreateAsset(bake, path);
            } else {
                // The previous chunks go: the bake holds exactly the meshes of its latest chunks.
                foreach (Object part in AssetDatabase.LoadAllAssetRepresentationsAtPath(path)) {
                    if (part is Mesh) {
                        Object.DestroyImmediate(part, true);
                    }
                }
            }

            for (int i = 0; i < result.renders.Length; i++) {
                AddMesh(result.renders[i], bake, $"Chunk_{i}");
                Mesh[] colliders = result.colliders[i];
                for (int k = 0; k < colliders.Length; k++) {
                    AddMesh(colliders[k], bake, result.colliderSets ? $"Chunk_{i}_Collider_{k}" : $"Chunk_{i}_Collider");
                }
            }

            bake.Set(result.key, result.renders, result.colliders, result.colliderSets, result.pivots, result.masses, result.anchored, result.bonds);
            EditorUtility.SetDirty(bake);
            // Only the bake: other assets the project has changed and not saved stay as they are.
            AssetDatabase.SaveAssetIfDirty(bake);

            var serialized = new SerializedObject(fracture);
            serialized.FindProperty("bake").objectReferenceValue = bake;
            serialized.ApplyModifiedProperties();
            Debug.Log($"[FractureBaker] {fracture.name}: {result.renders.Length} chunks baked into {path}.", bake);
            return bake;
        }

        /// <summary>Bakes every prefab fracture with Bake In Build on whose bake is missing or out of date; the number baked.</summary>
        [MenuItem(MenuRoot + "Bake Fractures Marked Bake In Build")]
        public static int BakeAllMarked() {
            int baked = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:Prefab")) {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.StartsWith("Assets/")) {
                    continue;
                }

                GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                bool due = false;
                foreach (VoronoiFracture fracture in asset.GetComponentsInChildren<VoronoiFracture>(true)) {
                    due |= fracture.BakeInBuild && !fracture.HasCurrentBake;
                }

                if (!due) {
                    continue;
                }

                GameObject contents = PrefabUtility.LoadPrefabContents(path);
                try {
                    foreach (VoronoiFracture fracture in contents.GetComponentsInChildren<VoronoiFracture>(true)) {
                        if (fracture.BakeInBuild && !fracture.HasCurrentBake && Bake(fracture, Path.GetDirectoryName(path)) != null) {
                            baked++;
                        }
                    }

                    PrefabUtility.SaveAsPrefabAsset(contents, path);
                } finally {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
            }

            Debug.Log($"[FractureBaker] {baked} fractures baked.");
            return baked;
        }

        [MenuItem(MenuRoot + "Bake Selected Fractures")]
        private static void BakeSelected() {
            foreach (GameObject selected in Selection.gameObjects) {
                foreach (VoronoiFracture fracture in selected.GetComponentsInChildren<VoronoiFracture>(true)) {
                    Bake(fracture);
                }
            }
        }

        private static void AddMesh(Mesh mesh, FractureBake bake, string name) {
            if (mesh == null) {
                return;
            }

            mesh.name = name;
            AssetDatabase.AddObjectToAsset(mesh, bake);
        }

        // Beside the prefab being edited, the prefab asset, or the scene; else the Assets folder.
        private static string FolderOf(VoronoiFracture fracture) {
            PrefabStage stage = PrefabStageUtility.GetPrefabStage(fracture.gameObject);
            string path = stage != null ? stage.assetPath
                : PrefabUtility.IsPartOfPrefabAsset(fracture) ? AssetDatabase.GetAssetPath(fracture)
                : fracture.gameObject.scene.path;
            if (string.IsNullOrEmpty(path)) {
                // A prefab opened with LoadPrefabContents: its scene is a preview scene with no path.
                path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(fracture.gameObject);
            }

            return string.IsNullOrEmpty(path) ? "Assets" : Path.GetDirectoryName(path);
        }

        private static string BakeName(VoronoiFracture fracture) {
            Transform root = fracture.transform.root;
            return root == fracture.transform ? $"{fracture.name}_Fracture" : $"{root.name}_{fracture.name}_Fracture";
        }
    }
}
