using Unity.Profiling;
using UnityEngine;
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace VoronoiDestruction {
    [RequireComponent(typeof(Camera))]
    public class DestructionShooter : MonoBehaviour {
        [Header("Bullet (left mouse)")]
        [SerializeField] private float bulletRadius = 0.25f;
        [SerializeField] private float bulletDamage = 1f;
        [SerializeField] private float bulletImpulse = 4f;

        [Header("Explosive (right mouse)")]
        [SerializeField] private float blastRadius = 1.1f;
        [SerializeField] private float blastDamage = 2.5f;
        [SerializeField] private float blastImpulse = 7f;

        [SerializeField] private float range = 100f;
        [SerializeField] private LayerMask hitMask = ~0;
        [SerializeField] private bool showHelp = true;

        // Unity 6 reports draw calls per kind; their sum is the frame's total. Counters an older
        // Unity doesn't have are simply not valid and count as 0.
        private static readonly string[] DrawCallCounters = {
            "Standard Draw Calls Count", "Standard Instanced Draw Calls Count", "Standard Indirect Draw Calls Count",
            "SRP Batcher Draw Calls Count", "BRG Draw Calls Count", "BRG Indirect Draw Calls Count"
        };

        private static readonly string[] BreakdownCounters = {
            "Standard Draw Calls Count", "SRP Batcher Draw Calls Count", "BRG Draw Calls Count",
            "Dynamic Batched Draw Calls Count", "Dynamic Batches Count", "Static Batched Draw Calls Count", "Instanced Batched Draw Calls Count"
        };

        private Camera cam;
        private bool merged = true;
        private ProfilerRecorder[] drawCallRecorders;
        private ProfilerRecorder[] breakdownRecorders;
        private ProfilerRecorder setPassRecorder;

        // Every counter by name, for checking where draw calls come from.
        public string Breakdown {
            get {
                var text = new System.Text.StringBuilder();
                for (int i = 0; i < BreakdownCounters.Length; i++) {
                    text.Append($"{BreakdownCounters[i]}: {(breakdownRecorders[i].Valid ? breakdownRecorders[i].LastValue : -1)}; ");
                }

                return text.ToString();
            }
        }

        // Render counters for the last frame. In the Editor they also include the Scene view if it's open.
        public long DrawCalls {
            get {
                long total = 0;
                foreach (ProfilerRecorder recorder in drawCallRecorders) {
                    if (recorder.Valid) {
                        total += recorder.LastValue;
                    }
                }

                return total;
            }
        }

        public long SetPassCalls => setPassRecorder.Valid ? setPassRecorder.LastValue : -1;

        private void Awake() {
            cam = GetComponent<Camera>();
        }

        private void OnEnable() {
            drawCallRecorders = new ProfilerRecorder[DrawCallCounters.Length];
            for (int i = 0; i < DrawCallCounters.Length; i++) {
                drawCallRecorders[i] = ProfilerRecorder.StartNew(ProfilerCategory.Render, DrawCallCounters[i]);
            }

            setPassRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            breakdownRecorders = new ProfilerRecorder[BreakdownCounters.Length];
            for (int i = 0; i < BreakdownCounters.Length; i++) {
                breakdownRecorders[i] = ProfilerRecorder.StartNew(ProfilerCategory.Render, BreakdownCounters[i]);
            }
        }

        private void OnDisable() {
            foreach (ProfilerRecorder recorder in drawCallRecorders) {
                recorder.Dispose();
            }

            foreach (ProfilerRecorder recorder in breakdownRecorders) {
                recorder.Dispose();
            }

            setPassRecorder.Dispose();
        }

        private void Update() {
            if (ReadClick(out Vector2 position, out bool explosive)) {
                if (explosive) {
                    Fire(position, blastRadius, blastDamage, blastImpulse);
                } else {
                    Fire(position, bulletRadius, bulletDamage, bulletImpulse);
                }
            }

            // R rebuilds with the same seed (identical chunks), N picks a new seed,
            // M switches between one merged mesh per object and one renderer per chunk.
            ReadKeys(out bool rebuild, out bool reseed, out bool toggleMerged);
            if (rebuild) {
                foreach (VoronoiFracture target in VoronoiFracture.Active) {
                    target.Fracture();
                }
            } else if (reseed) {
                foreach (VoronoiFracture target in VoronoiFracture.Active) {
                    target.Reseed(Random.Range(0, int.MaxValue));
                }
            } else if (toggleMerged) {
                SetMerged(!merged);
            }
        }

        public void SetMerged(bool value) {
            merged = value;
            foreach (VoronoiFracture target in VoronoiFracture.Active) {
                target.UseMergedMesh = value;
            }
        }

        // The demo runs with either the Input System package or the legacy Input Manager,
        // whichever the project has enabled.
        private static bool ReadClick(out Vector2 position, out bool explosive) {
            position = default;
            explosive = false;
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            Mouse mouse = Mouse.current;
            if (mouse == null) {
                return false;
            }

            position = mouse.position.ReadValue();
            if (mouse.leftButton.wasPressedThisFrame) {
                return true;
            }

            explosive = mouse.rightButton.wasPressedThisFrame;
            return explosive;
#elif ENABLE_LEGACY_INPUT_MANAGER
            position = Input.mousePosition;
            if (Input.GetMouseButtonDown(0)) {
                return true;
            }

            explosive = Input.GetMouseButtonDown(1);
            return explosive;
#else
            return false;
#endif
        }

        private static void ReadKeys(out bool rebuild, out bool reseed, out bool toggleMerged) {
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            Keyboard keyboard = Keyboard.current;
            rebuild = keyboard != null && keyboard.rKey.wasPressedThisFrame;
            reseed = keyboard != null && keyboard.nKey.wasPressedThisFrame;
            toggleMerged = keyboard != null && keyboard.mKey.wasPressedThisFrame;
#elif ENABLE_LEGACY_INPUT_MANAGER
            rebuild = Input.GetKeyDown(KeyCode.R);
            reseed = Input.GetKeyDown(KeyCode.N);
            toggleMerged = Input.GetKeyDown(KeyCode.M);
#else
            rebuild = false;
            reseed = false;
            toggleMerged = false;
#endif
        }

        private void Fire(Vector2 screenPosition, float radius, float damage, float impulse) {
            Ray ray = cam.ScreenPointToRay(screenPosition);
            if (!Physics.Raycast(ray, out RaycastHit hit, range, hitMask, QueryTriggerInteraction.Ignore)) {
                return;
            }

            if (hit.collider.TryGetComponent(out FractureChunk chunk) && chunk.Owner != null && chunk.Owner.IsAttached(chunk.Index)) {
                chunk.Owner.ApplyDamage(hit.point, ray.direction, radius, damage, impulse, chunk.Index);
            } else if (hit.rigidbody != null) {
                hit.rigidbody.AddForceAtPosition(ray.direction * impulse, hit.point, ForceMode.VelocityChange);
            }
        }

        private void OnGUI() {
            if (!showHelp) {
                return;
            }

            GUI.Label(new Rect(12, 12, 700, 22), "LMB: bullet   RMB: explosive   R: rebuild (same seed)   N: new seed   M: merged mesh on/off");
            GUI.Label(new Rect(12, 32, 700, 22), $"Merged mesh: {(merged ? "ON" : "OFF")}   Draw calls: {DrawCalls}   SetPass calls: {SetPassCalls}");
            GUI.Label(new Rect(12, 52, 700, 22), "Turn on Gizmos in the Game view to see the support graph.");
        }
    }
}
