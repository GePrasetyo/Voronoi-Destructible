using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    // Ends broken pieces' lifetimes for every fracture, checked once per frame. A piece then leaves through
    // VoronoiFracture.Leave, the same way the live-debris cap or a restore takes it, so PieceLeaving hears of every piece.
    // Pieces outlive the object they broke from, so the clock is no fracture's: one for the whole run.
    [AddComponentMenu("")]
    internal sealed class PieceClock : MonoBehaviour {
        private static PieceClock instance;
        private static readonly List<(GameObject piece, float expiry)> pieces = new List<(GameObject piece, float expiry)>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() {
            instance = null;
            pieces.Clear();
        }

        public static void Add(GameObject piece, float lifetime) {
            if (instance == null) {
                // Not DontSave: leaving Play mode destroys it.
                var go = new GameObject("[Voronoi Piece Clock]") { hideFlags = HideFlags.HideInHierarchy };
                DontDestroyOnLoad(go);
                instance = go.AddComponent<PieceClock>();
            }

            pieces.Add((piece, Time.time + lifetime));
        }

        private void Update() {
            float now = Time.time;
            for (int i = pieces.Count - 1; i >= 0; i--) {
                (GameObject piece, float expiry) = pieces[i];
                // Gone already (pushed out, cleared, or unloaded with its scene), or its time is up.
                if (piece != null && now < expiry) {
                    continue;
                }

                pieces[i] = pieces[pieces.Count - 1];
                pieces.RemoveAt(pieces.Count - 1);
                VoronoiFracture.Leave(piece);
            }
        }

        private void OnDestroy() {
            if (instance == this) {
                instance = null;
                pieces.Clear();
            }
        }
    }
}
