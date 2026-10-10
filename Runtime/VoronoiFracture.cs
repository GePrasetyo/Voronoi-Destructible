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

        [Header("Physics")]
        [Tooltip("Keep the object's own colliders while no chunk has broken off; the chunk colliders take over at the first break. " +
                 "A loose prop then simulates as one simple shape instead of a compound of every chunk hull.")]
        [SerializeField] private bool solidUntilBroken;
        [Tooltip("Layer a chunk moves to when it breaks off (-1: keeps the object's layer). Lets debris skip collisions that don't matter.")]
        [SerializeField] private int debrisLayer = -1;
        [Tooltip("Interpolate broken chunks' rendering between physics steps (smoother, but costs per piece).")]
        [SerializeField] private bool interpolateDebris = true;
        [Tooltip("Continuous collision for broken chunks (stops fast pieces tunnelling, costs per piece). Off: discrete.")]
        [SerializeField] private bool continuousDebris = true;
        [Tooltip("A broken chunk keeps only its largest collider (chunks of a model can carry several).")]
        [SerializeField] private bool singleHullDebris;

        [Header("Rendering")]
        [Tooltip("Draw all attached chunks as one merged mesh (2 draw calls for the whole object) instead of one renderer per chunk. " +
                 "A chunk only gets its own renderer once it breaks off.")]
        [SerializeField] private bool mergeAttachedChunks = true;

        [Header("Debug")]
        [SerializeField] private bool drawSupportGraph = true;

        // One generated chunk. A null render mesh means the cell came out empty.
        protected struct ChunkBuild {
            public Mesh render;
            public Mesh collider;
            // Several convex colliders, used instead of `collider` when set: one chunk of a model can
            // hold separate parts (a plank and a post), and one hull around both would fill the gap.
            public Mesh[] colliders;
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
            public MeshRenderer renderer;
            public int mergedPart = -1;
            public readonly List<int> neighbors = new List<int>(8);
        }

        private static readonly List<VoronoiFracture> active = new List<VoronoiFracture>();

        /// <summary>
        /// Most broken chunks alive at once across every fracture (0: no limit). Past it the oldest piece goes first, so a
        /// big blast can't fill the scene with physics bodies.
        /// </summary>
        public static int MaxLiveDebris = 0;

        private static readonly Queue<GameObject> liveDebris = new Queue<GameObject>();

        private Chunk[] chunks = new Chunk[0];
        private bool[] visited = new bool[0];
        private readonly List<ChunkBuild> builds = new List<ChunkBuild>();
        private readonly List<(int a, int b)> bonds = new List<(int a, int b)>();
        private readonly Queue<int> queue = new Queue<int>();
        private readonly List<int> broken = new List<int>();

        private Material[] chunkMaterials;
        private readonly List<Collider> sourceColliders = new List<Collider>();
        private bool split = true;
        private MergedChunkMesh merged;
        private MeshRenderer mergedRenderer;

        public static IReadOnlyList<VoronoiFracture> Active => active;
        public int ChunkCount => chunks.Length;

        /// <summary>True once the chunk colliders are live (always, unless <c>solidUntilBroken</c> keeps the object whole until a first break).</summary>
        public bool IsSplit => split;

        /// <summary>Raised when the chunk colliders take over from the object's own (colliders changed: recompute anything cached from them).</summary>
        public event Action Split;

        /// <summary>
        /// Raised when <see cref="Fracture"/> has built the chunks, their merged mesh and their colliders: the renderers
        /// and colliders that make up the object were replaced (recompute anything cached from them).
        /// </summary>
        public event Action Fractured;

        // Can be flipped at runtime to compare: attached chunks are then drawn one renderer each.
        public bool UseMergedMesh {
            get => mergeAttachedChunks;
            set {
                mergeAttachedChunks = value;
                ApplyRenderMode();
            }
        }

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

            chunkMaterials = materials;
            BuildMergedMesh();
            ApplyRenderMode();
            OnFractured();
            // After the shape hid its source (colliders included): a solid-until-broken object takes them back.
            ApplyColliderMode();
            timer.Stop();
            Debug.Log($"[{GetType().Name}] {name}: {Describe()} -> {chunks.Length} chunks, {bonds.Count} bonds in {timer.Elapsed.TotalMilliseconds:0.00} ms " +
                      "(Voronoi, meshes and colliders)", this);
            Fractured?.Invoke();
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

            SplitColliders();
            foreach (int i in broken) {
                chunks[i].attached = false;
                SpawnDebris(chunks[i], worldPoint, direction, impulse);
            }

            DropUnsupportedChunks();
        }

        private static bool UsesNormalMap(Material[] materials) {
            foreach (Material material in materials) {
                if (material != null && material.HasProperty("_BumpMap") && material.GetTexture("_BumpMap") != null) {
                    return true;
                }
            }

            return false;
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
            // The piece leaves the merged mesh (a hole appears there) and draws itself from now on.
            HideFromMergedMesh(chunk);
            chunk.renderer.enabled = true;

            Transform piece = chunk.gameObject.transform;
            piece.SetParent(null, true);

            Vector3 away = piece.position - hitPoint;
            away = away.sqrMagnitude > 1e-6f ? away.normalized : direction;

            PrepareDebris(chunk.gameObject);
            Rigidbody body = AddBody(chunk.gameObject, chunk.mass, interpolateDebris, continuousDebris);
            body.AddForce((direction.normalized + away) * (0.5f * impulse), ForceMode.VelocityChange);
            body.AddTorque(Random.insideUnitSphere * impulse, ForceMode.VelocityChange);
            Destroy(chunk.gameObject, debrisLifetime);
            TrackDebris(chunk.gameObject);
        }

        /// <summary>A breaking chunk moves to the debris layer and, if asked, keeps only its largest collider.</summary>
        private void PrepareDebris(GameObject piece) {
            if (debrisLayer >= 0) {
                piece.layer = debrisLayer;
            }

            if (!singleHullDebris) {
                return;
            }

            MeshCollider[] hulls = piece.GetComponents<MeshCollider>();
            if (hulls.Length < 2) {
                return;
            }

            MeshCollider largest = hulls[0];
            float largestSize = Size(largest);
            for (int i = 1; i < hulls.Length; i++) {
                float size = Size(hulls[i]);
                if (size > largestSize) {
                    largest = hulls[i];
                    largestSize = size;
                }
            }

            foreach (MeshCollider hull in hulls) {
                hull.enabled = hull == largest;
            }
        }

        private static float Size(MeshCollider hull) {
            Mesh mesh = hull.sharedMesh;
            return mesh != null ? mesh.bounds.size.sqrMagnitude : 0f;
        }

        /// <summary>Counts a broken chunk against <see cref="MaxLiveDebris"/>, removing the oldest pieces past it.</summary>
        private static void TrackDebris(GameObject piece) {
            if (MaxLiveDebris <= 0) {
                return;
            }

            liveDebris.Enqueue(piece);
            while (liveDebris.Count > MaxLiveDebris) {
                GameObject oldest = liveDebris.Dequeue();
                if (oldest != null) {
                    Destroy(oldest);
                }
            }

            // Pieces that already expired leave the front of the queue.
            while (liveDebris.Count > 0 && liveDebris.Peek() == null) {
                liveDebris.Dequeue();
            }
        }

        /// <summary>Whole while intact (<c>solidUntilBroken</c>): the object's own colliders stand in for the chunks'.</summary>
        private void ApplyColliderMode() {
            sourceColliders.Clear();
            split = !solidUntilBroken;
            if (split) {
                return;
            }

            foreach (Collider own in GetComponents<Collider>()) {
                sourceColliders.Add(own);
                own.enabled = true;
            }

            SetChunkCollidersEnabled(false);
        }

        /// <summary>The first break: the chunk colliders take over from the object's own.</summary>
        private void SplitColliders() {
            if (split) {
                return;
            }

            split = true;
            foreach (Collider own in sourceColliders) {
                if (own != null) {
                    own.enabled = false;
                }
            }

            SetChunkCollidersEnabled(true);
            Split?.Invoke();
        }

        private void SetChunkCollidersEnabled(bool enabled) {
            foreach (Chunk chunk in chunks) {
                if (chunk.gameObject == null) {
                    continue;
                }

                foreach (Collider hull in chunk.gameObject.GetComponents<Collider>()) {
                    hull.enabled = enabled;
                }
            }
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
                HideFromMergedMesh(chunks[i]);
            }

            // The island leaves the object's merged mesh as a whole. It moves on its own, so it gets
            // a merged mesh of its own: built once here, because islands don't break any further.
            if (mergeAttachedChunks) {
                var parts = new List<Mesh>(island.Count);
                var matrices = new List<Matrix4x4>(island.Count);
                foreach (int i in island) {
                    Transform piece = chunks[i].gameObject.transform;
                    parts.Add(chunks[i].gameObject.GetComponent<MeshFilter>().sharedMesh);
                    matrices.Add(Matrix4x4.TRS(piece.localPosition, piece.localRotation, piece.localScale));
                }

                var islandMesh = new MergedChunkMesh(parts, matrices, $"{name}_IslandMerged");
                root.AddComponent<MeshFilter>().sharedMesh = islandMesh.Mesh;
                root.AddComponent<MeshRenderer>().sharedMaterials = chunkMaterials;
                root.AddComponent<OwnedMesh>().mesh = islandMesh.Mesh;
            } else {
                foreach (int i in island) {
                    chunks[i].renderer.enabled = true;
                }
            }

            SplitColliders();
            AddBody(root, mass, true, true);
            if (islandLifetime > 0f) {
                Destroy(root, islandLifetime);
            }
        }

        private static Rigidbody AddBody(GameObject target, float mass, bool interpolate, bool continuous) {
            var body = target.AddComponent<Rigidbody>();
            body.mass = mass;
            body.interpolation = interpolate ? RigidbodyInterpolation.Interpolate : RigidbodyInterpolation.None;
            body.collisionDetectionMode = continuous ? CollisionDetectionMode.ContinuousSpeculative : CollisionDetectionMode.Discrete;
            return body;
        }

        // Chunks keep identity local rotation so they can leave a non-uniformly scaled parent
        // without picking up shear.
        private GameObject CreateChunkObject(int index, ChunkBuild build, Material[] materials) {
            var go = new GameObject($"Chunk_{index}");
            go.layer = gameObject.layer;
            go.transform.SetParent(transform, false);
            go.transform.localPosition = build.pivot;

            // Convex is exact for cells of a convex shape: every Voronoi cell is convex.
            Mesh[] colliderMeshes = build.colliders ?? new[] { build.collider };
            foreach (Mesh colliderMesh in colliderMeshes) {
                var meshCollider = go.AddComponent<MeshCollider>();
                meshCollider.convex = true;
                meshCollider.sharedMesh = colliderMesh;
            }

            go.AddComponent<MeshFilter>().sharedMesh = build.render;
            MeshRenderer chunkRenderer = go.AddComponent<MeshRenderer>();
            chunkRenderer.sharedMaterials = materials;
            chunks[index].renderer = chunkRenderer;
            go.AddComponent<FractureChunk>().Init(this, index, build.render, colliderMeshes);
            return go;
        }

        // One mesh holding every attached chunk, built once per fracture.
        private void BuildMergedMesh() {
            var parts = new List<Mesh>(chunks.Length);
            var matrices = new List<Matrix4x4>(chunks.Length);
            foreach (Chunk chunk in chunks) {
                if (!chunk.attached) {
                    continue;
                }

                chunk.mergedPart = parts.Count;
                parts.Add(chunk.gameObject.GetComponent<MeshFilter>().sharedMesh);
                matrices.Add(Matrix4x4.Translate(chunk.pivot));
            }

            merged = new MergedChunkMesh(parts, matrices, $"{name}_Merged");
            var go = new GameObject("MergedChunks");
            go.layer = gameObject.layer;
            go.transform.SetParent(transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = merged.Mesh;
            mergedRenderer = go.AddComponent<MeshRenderer>();
            mergedRenderer.sharedMaterials = chunkMaterials;
            go.AddComponent<OwnedMesh>().mesh = merged.Mesh;
        }

        // Attached chunks are drawn either by the merged mesh or one renderer each, never both.
        private void ApplyRenderMode() {
            if (mergedRenderer != null) {
                mergedRenderer.enabled = mergeAttachedChunks;
            }

            bool drawEach = !mergeAttachedChunks || mergedRenderer == null;
            foreach (Chunk chunk in chunks) {
                if (chunk.attached && chunk.renderer != null) {
                    chunk.renderer.enabled = drawEach;
                }
            }
        }

        private void HideFromMergedMesh(Chunk chunk) {
            if (merged != null && chunk.mergedPart >= 0) {
                merged.Hide(chunk.mergedPart);
                chunk.mergedPart = -1;
            }
        }

        private void ClearChunks() {
            foreach (Chunk chunk in chunks) {
                if (chunk.attached && chunk.gameObject != null) {
                    Destroy(chunk.gameObject);
                }
            }

            if (mergedRenderer != null) {
                Destroy(mergedRenderer.gameObject);
            }

            merged = null;
            mergedRenderer = null;
            sourceColliders.Clear();
            split = true;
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
