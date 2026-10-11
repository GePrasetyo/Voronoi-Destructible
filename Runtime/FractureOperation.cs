using System;
using UnityEngine;

namespace VoronoiDestruction {
    /// <summary>
    /// A fracture in progress, from <see cref="VoronoiFracture.FractureAsync"/>. The cut and the chunk meshes are computed
    /// on worker threads, the chunk colliders are cooked on worker threads, and the chunk objects are then made a few per
    /// frame within <see cref="VoronoiFracture.FrameBudgetMilliseconds"/>. Yield it in a coroutine, poll
    /// <see cref="IsDone"/>, listen to <see cref="Completed"/>, or call <see cref="Complete"/> to finish it right away.
    /// </summary>
    public sealed class FractureOperation : CustomYieldInstruction {
        private Action<FractureOperation> completed;

        internal FractureOperation(VoronoiFracture fracture) {
            Fracture = fracture;
        }

        public VoronoiFracture Fracture { get; }

        /// <summary>
        /// The fracture is over: its chunks are all made, or it ended without them (<see cref="Cancelled"/>: the object was
        /// destroyed or fractured again, it had nothing to fracture, or a step failed).
        /// </summary>
        public bool IsDone { get; private set; }

        /// <summary>Done without its chunks: the object was destroyed or fractured again first, it had nothing to fracture, or a step failed.</summary>
        public bool Cancelled { get; private set; }

        public override bool keepWaiting => !IsDone;

        /// <summary>Raised once, when the fracture is done (at once if it already is).</summary>
        public event Action<FractureOperation> Completed {
            add {
                if (IsDone) {
                    value?.Invoke(this);
                } else {
                    completed += value;
                }
            }
            remove => completed -= value;
        }

        /// <summary>Finishes the fracture now, on this frame: waits for its jobs and makes every remaining chunk.</summary>
        public void Complete() {
            if (!IsDone && Fracture != null) {
                Fracture.FinishNow(this);
            }
        }

        internal void Finish(bool cancelled) {
            if (IsDone) {
                return;
            }

            IsDone = true;
            Cancelled = cancelled;
            Action<FractureOperation> callback = completed;
            completed = null;
            callback?.Invoke(this);
        }
    }
}
