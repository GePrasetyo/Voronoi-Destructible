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

        private Camera cam;

        private void Awake() {
            cam = GetComponent<Camera>();
        }

        private void Update() {
            if (ReadClick(out Vector2 position, out bool explosive)) {
                if (explosive) {
                    Fire(position, blastRadius, blastDamage, blastImpulse);
                } else {
                    Fire(position, bulletRadius, bulletDamage, bulletImpulse);
                }
            }

            // R rebuilds with the same seed (identical chunks), N picks a new seed.
            ReadKeys(out bool rebuild, out bool reseed);
            if (rebuild) {
                foreach (VoronoiFracture target in VoronoiFracture.Active) {
                    target.Fracture();
                }
            } else if (reseed) {
                foreach (VoronoiFracture target in VoronoiFracture.Active) {
                    target.Reseed(Random.Range(0, int.MaxValue));
                }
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

        private static void ReadKeys(out bool rebuild, out bool reseed) {
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            Keyboard keyboard = Keyboard.current;
            rebuild = keyboard != null && keyboard.rKey.wasPressedThisFrame;
            reseed = keyboard != null && keyboard.nKey.wasPressedThisFrame;
#elif ENABLE_LEGACY_INPUT_MANAGER
            rebuild = Input.GetKeyDown(KeyCode.R);
            reseed = Input.GetKeyDown(KeyCode.N);
#else
            rebuild = false;
            reseed = false;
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

            GUI.Label(new Rect(12, 12, 520, 22), "LMB: bullet   RMB: explosive   R: rebuild (same seed)   N: new seed");
            GUI.Label(new Rect(12, 32, 520, 22), "Turn on Gizmos in the Game view to see the support graph.");
        }
    }
}
