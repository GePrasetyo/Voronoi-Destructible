using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Jobs;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace VoronoiDestruction {
    // Runs every fracture in progress, once per frame: polls their jobs, and spends one shared main-thread budget on the
    // work that must happen there (reading the shape, meshes from the jobs' data, chunk objects, the finish), first come
    // first served. Fractures started together (a level's worth) then cost a few milliseconds a frame between them, not a
    // frame each.
    [AddComponentMenu("")]
    [DefaultExecutionOrder(-1000)]
    internal sealed class FractureScheduler : MonoBehaviour {
        // Main-thread steps that can't be split.
        internal enum Work {
            Start,
            Collect,
            Finish
        }

        private static FractureScheduler instance;
        private static readonly List<VoronoiFracture> running = new List<VoronoiFracture>();
        private static readonly List<(JobHandle handle, Action free)> leftovers = new List<(JobHandle handle, Action free)>();
        private static readonly Stopwatch clock = new Stopwatch();
        // What each kind of step cost per chunk the last time it ran (per fracture for the start): the estimate for the next.
        private static readonly double[] costPerChunk = new double[3];
        private static bool workedThisFrame;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() {
            instance = null;
            running.Clear();
            leftovers.Clear();
            Array.Clear(costPerChunk, 0, costPerChunk.Length);
        }

        // Room left this frame for a small piece of work (one chunk object). The frame's first piece always may run, so a
        // budget of 0 still makes progress.
        public static bool HasBudget => !workedThisFrame || clock.Elapsed.TotalMilliseconds < VoronoiFracture.FrameBudgetMilliseconds;

        // A step that can't be split runs if its estimate (cost per chunk last time, times this fracture's chunks) still
        // fits what is left of the budget. The frame's first piece of work always may, so a step longer than the whole
        // budget still gets done, alone in its frame.
        public static bool Fits(Work work, int chunks) {
            return !workedThisFrame || clock.Elapsed.TotalMilliseconds + costPerChunk[(int)work] * Math.Max(1, chunks) <= VoronoiFracture.FrameBudgetMilliseconds;
        }

        public static void Ran(Work work, double milliseconds, int chunks) {
            costPerChunk[(int)work] = milliseconds / Math.Max(1, chunks);
            workedThisFrame = true;
        }

        public static void Ran() => workedThisFrame = true;

        public static void Add(VoronoiFracture fracture) {
            if (!running.Contains(fracture)) {
                running.Add(fracture);
            }

            if (instance == null) {
                // Lives as long as there may be fractures to run, whatever loads and unloads: one for the whole run. Not
                // DontSave: leaving Play mode destroys it, and with it what it still holds.
                var go = new GameObject("[Voronoi Fracture Scheduler]") { hideFlags = HideFlags.HideInHierarchy };
                DontDestroyOnLoad(go);
                instance = go.AddComponent<FractureScheduler>();
            }
        }

        public static void Remove(VoronoiFracture fracture) => running.Remove(fracture);

        // An abandoned fracture's jobs aren't waited for on the main thread: `free` runs once they finish. With no
        // scheduler left (the run is ending) they are finished now.
        public static void FreeWhenDone(JobHandle handle, Action free) {
            if (instance == null || handle.IsCompleted) {
                handle.Complete();
                free();
                return;
            }

            leftovers.Add((handle, free));
        }

        private void Update() {
            clock.Restart();
            workedThisFrame = false;
            FreeLeftovers(false);
            for (int i = 0; i < running.Count;) {
                VoronoiFracture fracture = running[i];
                if (fracture == null) {
                    running.RemoveAt(i);
                    continue;
                }

                bool done;
                try {
                    done = fracture.Step();
                } catch (Exception exception) {
                    // One failing fracture must not hold up the others: it is abandoned, the rest go on.
                    Debug.LogException(exception, fracture);
                    try {
                        fracture.Abandon();
                    } catch (Exception cleanup) {
                        Debug.LogException(cleanup, fracture);
                    }

                    done = true;
                }

                if (done) {
                    running.Remove(fracture);
                    continue;
                }

                i++;
            }
        }

        private void OnDestroy() {
            if (instance == this) {
                FreeLeftovers(true);
                instance = null;
            }
        }

        private static void FreeLeftovers(bool all) {
            for (int i = leftovers.Count - 1; i >= 0; i--) {
                (JobHandle handle, Action free) = leftovers[i];
                if (!all && !handle.IsCompleted) {
                    continue;
                }

                leftovers.RemoveAt(i);
                try {
                    handle.Complete();
                    free();
                } catch (Exception exception) {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
