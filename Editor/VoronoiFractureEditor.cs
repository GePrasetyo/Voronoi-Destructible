using UnityEditor;
using UnityEngine;

namespace VoronoiDestruction.EditorTools {
    // Every fracture shape's inspector, plus its bake: whether it has one and whether it still matches the settings.
    [CustomEditor(typeof(VoronoiFracture), true)]
    [CanEditMultipleObjects]
    public sealed class VoronoiFractureEditor : Editor {
        public override void OnInspectorGUI() {
            DrawDefaultInspector();
            if (targets.Length != 1 || Application.isPlaying) {
                return;
            }

            var fracture = (VoronoiFracture)target;
            EditorGUILayout.Space();
            string status = fracture.Bake == null ? "Not baked: fractures at load (on worker threads)."
                : fracture.HasCurrentBake ? $"Baked: {fracture.Bake.ChunkCount} chunks, no fracture work at load."
                : "Bake out of date (settings changed): fractures at load until baked again.";
            EditorGUILayout.HelpBox(status, fracture.Bake != null && !fracture.HasCurrentBake ? MessageType.Warning : MessageType.Info);
            using (new EditorGUILayout.HorizontalScope()) {
                if (GUILayout.Button(fracture.Bake == null ? "Bake Chunks" : "Bake Again")) {
                    FractureBaker.Bake(fracture);
                }

                using (new EditorGUI.DisabledScope(fracture.Bake == null)) {
                    if (GUILayout.Button("Clear Bake")) {
                        serializedObject.FindProperty("bake").objectReferenceValue = null;
                        serializedObject.ApplyModifiedProperties();
                    }
                }
            }
        }
    }
}
