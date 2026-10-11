using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace VoronoiDestruction.EditorTools {
    // Before a player build, bakes every prefab fracture with Bake In Build on whose bake is missing or out of date, so the
    // build ships current chunks. Content built separately (Addressables) needs its bakes current before that build: run
    // Tools > Voronoi Destruction > Bake Fractures Marked Bake In Build first.
    internal sealed class FractureBakeBuildStep : IPreprocessBuildWithReport {
        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report) {
            int baked = FractureBaker.BakeAllMarked();
            if (baked > 0) {
                Debug.Log($"[FractureBakeBuildStep] Baked {baked} fractures for the build.");
            }
        }
    }
}
