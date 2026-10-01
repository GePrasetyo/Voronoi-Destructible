using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Random = UnityEngine.Random;

namespace VoronoiDestruction {
    // Load-time Voronoi fracture, shared by every fracturable shape.
    // Subclasses only generate the chunks (2D cells on a plane, or 3D cells in a volume).
    // During play a hit never creates geometry: it only detaches existing chunks, then a BFS
    // over the support graph finds the chunks that lost their path to an anchor and drops them.
    public abstract class VoronoiFracture : MonoBehaviour {
        [Header("Fracture")]
        [Tooltip("0 = regular grid of seeds, 1 = each seed anywhere inside its grid cell.")]
        [SerializeField, Range(0.05f, 1f)] private float jitter = 0.85f;
        [Tooltip("Same seed and same size give identical chunks on every client.")]
        [SerializeField] private int seed = 1234;
        [SerializeField] private bool fractureOnStart = true;

        [Header("Chunks")]
        [SerializeField, Min(0.01f)] private float chunkHealth = 1f;
        [Tooltip("Seconds before a single broken chunk is removed.")]
        [SerializeField, Min(0.5f)] private float debrisLifetime = 8f;
        [Tooltip("Seconds before a loose island (a group of chunks that lost support) is removed. 0 = keep it.")]
        [SerializeField, Min(0f)] private float islandLifetime = 0f;

        [Header("Debug")]
        [SerializeField] private bool drawSupportGraph = true;

        // One generated chunk. A null render mesh means the cell came out empty.
        protected struct ChunkBuild {
            public Mesh render;
            public Mesh collider;
            public Vector3 pivot;
            public float mass;
            public bool anchored;
        }

        private class Chunk {
            public Vector3 pivot;
            public float mass;
            public float health;
            public bool anchored;
            public bool attached;
            public GameObject gameObject;
            public readonly List<int> neighbors = new List<int>(8);
        }

        private static readonly List<VoronoiFracture> active = new List<VoronoiFracture>();

        private Chunk[] chunks = new Chunk[0];
        private bool[] visited = new bool[0];
        private readonly List<ChunkBuild> builds = new List<ChunkBuild>();
        private readonly List<(int a, int b)> bonds = new List<(int a, int b)>();
        private readonly Queue<int> queue = new Queue<int>();
        private readonly List<int> broken = new List<int>();

        public static IReadOnlyList<VoronoiFracture> Active => active;
        public int ChunkCount => chunks.Length;

        protected int Seed => seed;
        protected float Jitter => jitter;

        // Tangents are only used for normal mapping, and computing them is a real share of the
        // mesh build, so chunk meshes only get them when a chunk material has a normal map.
        protected bool NeedsTangents { get; private set; }

        // Fills one ChunkBuild per Voronoi cell (pivot in local space) and the bonds between them.
        protected abstract bool GenerateChunks(List<ChunkBuild> output, List<(int a, int b)> bondPairs);
        protected abstract Material[] ChunkMaterials();

        protected virtual string Describe() => "";

        protected virtual void OnFractured() {
        }

        protected virtual float DamageDistance(Vector3 pivot, Vector3 worldPoint) {
            return Vector3.Distance(transform.TransformPoint(pivot), worldPoint);
        }

        protected virtual Vector3 GizmoPoint(Vector3 pivot) => pivot;

        protected virtual void DrawEditModeGizmo() {
        }

        protected virtual void DrawPreviewGizmo() {
        }

        protected virtual void OnEnable() => active.Add(this);
        protected virtual void OnDisable() => active.Remove(this);

        protected virtual void Start() {
            if (fractureOnStart) {
                Fracture();
            }
        }

        public void Reseed(int newSeed) {
            seed = newSeed;
            Fracture();
        }

        [ContextMenu("Fracture")]
        public void Fracture() {
            if (!Application.isPlaying) {
                Debug.LogWarning($"[{GetType().Name}] Fracture runs in Play mode. Select the object in Edit mode to preview the pattern.", this);
                return;
            }

            ClearChunks();
            var timer = Stopwatch.StartNew();
            Material[] materials = ChunkMaterials();
            NeedsTangents = UsesNormalMap(materials);
            builds.Clear();
            bonds.Clear();
            if (!GenerateChunks(builds, bonds) || builds.Count == 0) {
                Debug.LogWarning($"[{GetType().Name}] {name}: nothing to fracture.", this);
                return;
            }

            chunks = new Chunk[builds.Count];
            visited = new bool[builds.Count];

            for (int i = 0; i < builds.Count; i++) {
                ChunkBuild build = builds[i];
                var chunk = new Chunk {
                    pivot = build.pivot,
                    mass = Mathf.Max(0.01f, build.mass),
                    health = chunkHealth,
                    anchored = build.anchored,
                    attached = build.render != null
                };
                chunks[i] = chunk;
                if (chunk.attached) {
                    chunk.gameObject = CreateChunkObject(i, build, materials);
                }
            }

            foreach (var (a, b) in bonds) {
                chunks[a].neighbors.Add(b);
                chunks[b].neighbors.Add(a);
            }

            OnFractured();
            timer.Stop();
            Debug.Log($"[{GetType().Name}] {name}: {Describe()} -> {chunks.Length} chunks, {bonds.Count} bonds in {timer.Elapsed.TotalMilliseconds:0.00} ms " +
                      "(Voronoi, meshes and colliders)", this);
        }

        public bool IsAttached(int index) => index >= 0 && index < chunks.Length && chunks[index].attached;

        // directHit always takes full damage, even if its centroid is outside the radius.
        public void ApplyDamage(Vector3 worldPoint, Vector3 direction, float radius, float damage, float impulse, int directHit = -1) {
            broken.Clear();
            for (int i = 0; i < chunks.Length; i++) {
                Chunk chunk = chunks[i];
                if (!chunk.attached) {
                    continue;
                }

                float falloff = i == directHit ? 1f : 1f - DamageDistance(chunk.pivot, worldPoint) / radius;
                if (falloff <= 0f) {
                    continue;
                }

                chunk.health -= damage * falloff;
                if (chunk.health <= 0f) {
                    broken.Add(i);
                }
            }

            if (broken.Count == 0) {
                return;
            }

            foreach (int i in broken) {
                chunks[i].attached = false;
                SpawnDebris(chunks[i], worldPoint, direction, impulse);
            }

            DropUnsupportedChunks();
        }

        // Built-in and URP name the normal map _BumpMap, HDRP names it _NormalMap.
        private static bool UsesNormalMap(Material[] materials) {
            foreach (Material material in materials) {
                if (material != null && (HasTexture(material, "_BumpMap") || HasTexture(material, "_NormalMap"))) {
                    return true;
                }
            }

            return false;
        }

        private static bool HasTexture(Material material, string property) {
            return material.HasProperty(property) && material.GetTexture(property) != null;
        }

        // The chunks replace the source mesh, so hide it and its colliders.
        protected void HideSourceMesh() {
            if (TryGetComponent(out MeshRenderer sourceRenderer)) {
                sourceRenderer.enabled = false;
            }

            foreach (Collider sourceCollider in GetComponents<Collider>()) {
                sourceCollider.enabled = false;
            }
        }

        // Support graph check: BFS from every anchored chunk through intact bonds.
        // Any attached chunk the search can't reach has nothing holding it up.
        private void DropUnsupportedChunks() {
            Array.Clear(visited, 0, visited.Length);
            queue.Clear();

            for (int i = 0; i < chunks.Length; i++) {
                if (chunks[i].attached && chunks[i].anchored) {
                    visited[i] = true;
                    queue.Enqueue(i);
                }
            }

            Flood(null);

            // Group the unreached chunks into connected islands; each falls as one rigid body.
            var island = new List<int>();
            for (int i = 0; i < chunks.Length; i++) {
                if (!chunks[i].attached || visited[i]) {
                    continue;
                }

                island.Clear();
                visited[i] = true;
                queue.Enqueue(i);
                Flood(island);
                SpawnIsland(island);
            }
        }

        private void Flood(List<int> collected) {
            while (queue.Count > 0) {
                int current = queue.Dequeue();
                collected?.Add(current);
                foreach (int next in chunks[current].neighbors) {
                    if (chunks[next].attached && !visited[next]) {
                        visited[next] = true;
                        queue.Enqueue(next);
                    }
                }
            }
        }

        private void SpawnDebris(Chunk chunk, Vector3 hitPoint, Vector3 direction, float impulse) {
            Transform piece = chunk.gameObject.transform;
            piece.SetParent(null, true);

            Vector3 away = piece.position - hitPoint;
            away = away.sqrMagnitude > 1e-6f ? away.normalized : direction;

            Rigidbody body = AddBody(chunk.gameObject, chunk.mass);
            body.AddForce((direction.normalized + away) * (0.5f * impulse), ForceMode.VelocityChange);
            body.AddTorque(Random.insideUnitSphere * impulse, ForceMode.VelocityChange);
            Destroy(chunk.gameObject, debrisLifetime);
        }

        private void SpawnIsland(List<int> island) {
            var root = new GameObject($"{name}_Island");
            Vector3 center = Vector3.zero;
            float mass = 0f;
            foreach (int i in island) {
                center += chunks[i].gameObject.transform.position * chunks[i].mass;
                mass += chunks[i].mass;
            }

            root.transform.SetPositionAndRotation(center / mass, transform.rotation);
            foreach (int i in island) {
                chunks[i].attached = false;
                chunks[i].gameObject.transform.SetParent(root.transform, true);
            }

            AddBody(root, mass);
            if (islandLifetime > 0f) {
                Destroy(root, islandLifetime);
            }
        }

        private static Rigidbody AddBody(GameObject target, float mass) {
            var body = target.AddComponent<Rigidbody>();
            body.mass = mass;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            return body;
        }

        // Chunks keep identity local rotation so they can leave a non-uniformly scaled parent
        // without picking up shear.
        private GameObject CreateChunkObject(int index, ChunkBuild build, Material[] materials) {
            var go = new GameObject($"Chunk_{index}");
            go.layer = gameObject.layer;
            go.transform.SetParent(transform, false);
            go.transform.localPosition = build.pivot;

            // Convex is exact here: every Voronoi cell is convex.
            var meshCollider = go.AddComponent<MeshCollider>();
            meshCollider.convex = true;
            meshCollider.sharedMesh = build.collider;

            go.AddComponent<MeshFilter>().sharedMesh = build.render;
            go.AddComponent<MeshRenderer>().sharedMaterials = materials;
            go.AddComponent<FractureChunk>().Init(this, index, build.render, build.collider);
            return go;
        }

        private void ClearChunks() {
            foreach (Chunk chunk in chunks) {
                if (chunk.attached && chunk.gameObject != null) {
                    Destroy(chunk.gameObject);
                }
            }

            chunks = new Chunk[0];
            visited = new bool[0];
            bonds.Clear();
        }

        private void OnDrawGizmos() {
            Gizmos.matrix = transform.localToWorldMatrix;
            if (!Application.isPlaying) {
                DrawEditModeGizmo();
                return;
            }

            if (!drawSupportGraph) {
                return;
            }

            Gizmos.color = new Color(0.5f, 0.47f, 0.87f);
            foreach (var (a, b) in bonds) {
                if (chunks[a].attached && chunks[b].attached) {
                    Gizmos.DrawLine(GizmoPoint(chunks[a].pivot), GizmoPoint(chunks[b].pivot));
                }
            }

            foreach (Chunk chunk in chunks) {
                if (!chunk.attached) {
                    continue;
                }

                Vector3 p = GizmoPoint(chunk.pivot);
                if (chunk.anchored) {
                    Gizmos.color = new Color(0.11f, 0.62f, 0.46f);
                    Gizmos.DrawCube(p, Vector3.one * 0.08f);
                } else {
                    Gizmos.color = new Color(0.5f, 0.47f, 0.87f);
                    Gizmos.DrawSphere(p, 0.035f);
                }
            }
        }

        // Edit-mode preview of the fracture pattern for the current settings.
        private void OnDrawGizmosSelected() {
            if (Application.isPlaying) {
                return;
            }

            Gizmos.matrix = transform.localToWorldMatrix;
            Gizmos.color = new Color(0.5f, 0.47f, 0.87f);
            DrawPreviewGizmo();
        }
    }
}
