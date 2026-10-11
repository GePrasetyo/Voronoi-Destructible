using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace VoronoiDestruction {
    // Runs every fracture in progress, once per frame: polls their jobs, and spends one shared main-thread budget on the
    // work that must happen there (meshes from the jobs' data, chunk objects), first come first served. Fractures started
    // together (a level's worth) then cost a few milliseconds a frame between them, not a frame each.
    [AddComponentMenu("")]
    [DefaultExecutionOrder(-1000)]
    internal sealed class FractureScheduler : MonoBehaviour {
        private static FractureScheduler instance;
        private static readonly List<VoronoiFracture> running = new List<VoronoiFracture>();
        private static readonly Stopwatch clock = new Stopwatch();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() {
            instance = null;
            running.Clear();
        }

        public static void Add(VoronoiFracture fracture) {
            if (!running.Contains(fracture)) {
                running.Add(fracture);
            }

            if (instance == null) {
                // Lives as long as there may be fractures to run, whatever loads and unloads: one for the whole run.
                var go = new GameObject("[Voronoi Fracture Scheduler]") { hideFlags = HideFlags.HideAndDontSave };
                DontDestroyOnLoad(go);
                instance = go.AddComponent<FractureScheduler>();
            }
        }

        public static void Remove(VoronoiFracture fracture) => running.Remove(fracture);

        private void Update() {
            clock.Restart();
            double budget = VoronoiFracture.FrameBudgetMilliseconds;
            for (int i = 0; i < running.Count;) {
                VoronoiFracture fracture = running[i];
                if (fracture == null) {
                    running.RemoveAt(i);
                    continue;
                }

                // Polling a job costs nothing: every fracture gets it. Main-thread work only while budget remains.
                bool spend = clock.Elapsed.TotalMilliseconds < budget;
                if (fracture.Step(spend, clock, budget)) {
                    running.Remove(fracture);
                    continue;
                }

                i++;
            }
        }
    }
}
