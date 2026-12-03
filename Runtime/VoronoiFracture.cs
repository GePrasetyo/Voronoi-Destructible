using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Random = UnityEngine.Random;
#if UNITY_6000_2_OR_NEWER
using MeshId = UnityEngine.EntityId;
#else
using MeshId = System.Int32;
#endif

namespace VoronoiDestruction {
    // Load-time Voronoi fracture, shared by every fracturable shape.
    // Subclasses only generate the chunks (2D cells on a plane, or 3D cells in a volume).
    // During play a hit never creates geometry: it only detaches existing chunks, then a BFS
    // over the support graph finds the chunks that lost their path to an anchor and drops them.
    //
    // A fracture runs in the background by default (FractureAsync): shapes that schedule jobs (ScheduleChunks) compute
    // the cut and the chunk meshes on worker threads, every chunk collider is cooked on worker threads, and the chunk
    // objects are made a few per frame within FrameBudgetMilliseconds. Fracture() does the same work at once.
    public abstract class VoronoiFracture : MonoBehaviour {
        [Header("Fracture")]
        [Tooltip("0 = regular grid of seeds, 1 = each seed anywhere inside its grid cell.")]
        [SerializeField, Range(0.05f, 1f)] private float jitter = 0.85f;
        [Tooltip("Same seed and same size give identical chunks on every client.")]
        [SerializeField] private int seed = 1234;
        [SerializeField] private bool fractureOnStart = true;
        [Tooltip("Fracture on worker threads, making the chunk objects a few per frame (no hitch). Off: all in the frame it starts.")]
        [SerializeField] private bool fractureInBackground = true;

        [Header("Bake")]
        [Tooltip("Chunks computed ahead (in the editor, or by the build). Used while this object's settings still match them; " +
                 "otherwise the fracture runs at load as usual.")]
        [SerializeField] private FractureBake bake;
        [Tooltip("The build bakes this prefab's chunks before building, so it never computes its cut at load.")]
        [SerializeField] private bool bakeInBuild;

        [Header("Chunks")]
        [SerializeField, Min(0.01f)] private float chunkHealth = 1f;
        [Tooltip("Seconds before a single broken chunk is removed.")]
        [SerializeField, Min(0.5f)] private float debrisLifetime = 8f;
        [Tooltip("Seconds before a loose island (a group of chunks that lost support) is removed. 0 = keep it.")]
        [SerializeField, Min(0f)] private float islandLifetime = 0f;
        [Tooltip("With no anchored chunk (a loose object, like a crate), the biggest connected group of attached chunks stays as the " +
                 "object and only the smaller groups fall. Off: with nothing anchored, every group falls.")]
        [SerializeField] private bool keepBiggestGroup;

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
        [Tooltip("What a chunk's original surface becomes once it breaks off (a loose chunk, or an island that falls), so an object " +
                 "drawn as something else while it stands (see-through, a stand-in for a real wall) shows solid stuff in its pieces. " +
                 "The faces the fracture made keep the interior material. Empty: a loose piece keeps the object's surface.")]
        [SerializeField] private Material looseSurfaceMaterial;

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
            // The meshes belong to a FractureBake asset: chunks use them, never destroy them.
            public bool shared;
        }

        // Chunks computed for a FractureBake (editor).
        internal sealed class BakeResult {
            public Hash128 key;
            public Mesh[] renders;
            // Each chunk's colliders (none for an empty cell).
            public Mesh[][] colliders;
            // The shape's chunks can hold several colliders each (ChunkBuild.colliders), not one each.
            public bool colliderSets;
            public Vector3[] pivots;
            public float[] masses;
            public bool[] anchored;
            public Vector2Int[] bonds;
        }

        private class Chunk {
            public Vector3 pivot;
            public float mass;
            public float health;
            public bool anchored;
            public bool attached;
            // Where the chunk's mesh sits while it is part of the object, in the object's own space.
            public Bounds restBounds;
            public GameObject gameObject;
            public MeshRenderer renderer;
            public int mergedPart = -1;
            public readonly List<int> neighbors = new List<int>(8);
        }

        // A fracture computed on worker threads: its jobs, then, once they are done, the chunks they made (main thread).
        protected abstract class ChunkJob : IDisposable {
            public JobHandle Handle;
            // How many cells the job computes (what its Collect costs scale with).
            public int CellCount;

            // Main thread, once Handle is complete: one ChunkBuild per cell (a null render mesh for an empty cell) and the bonds.
            public abstract void Collect(List<ChunkBuild> output, List<(int a, int b)> bondPairs);

            // Frees the job's native memory; also called when the fracture is abandoned before Collect.
            public abstract void Dispose();
        }

        private enum Stage {
            None,
            Starting,
            Computing,
            Cooking,
            Creating
        }

        // The cooking a MeshCollider asks for by default: chunk colliders are cooked ahead with the same options, so
        // assigning them cooks nothing on the main thread.
        private const MeshColliderCookingOptions CookingOptions = MeshColliderCookingOptions.CookForFasterSimulation |
                                                                  MeshColliderCookingOptions.EnableMeshCleaning |
                                                                  MeshColliderCookingOptions.WeldColocatedVertices |
                                                                  MeshColliderCookingOptions.UseFastMidphase;

        /// <summary>
        /// Main-thread time (ms) per frame that background fractures share for the work that must happen there: reading the
        /// shape, meshes from the jobs' data, the chunk objects and the finish. A step that can't be split runs only when it
        /// should still fit (by what such steps cost per chunk, times this fracture's chunks); one bigger than the whole
        /// budget runs alone in its frame.
        /// </summary>
        public static float FrameBudgetMilliseconds = 2f;

        private static readonly List<VoronoiFracture> active = new List<VoronoiFracture>();

        /// <summary>
        /// Most broken chunks alive at once across every fracture (0: no limit). Past it the oldest piece goes first, so a
        /// big blast can't fill the scene with physics bodies.
        /// </summary>
        public static int MaxLiveDebris = 0;

        /// <summary>
        /// Raised as a broken piece (a loose chunk or a fallen island) leaves, right before it is destroyed: its lifetime ran
        /// out, <see cref="MaxLiveDebris"/> pushed it out, or <see cref="Restore"/> cleared it. It still stands as it looked;
        /// a handler that draws it on past this moment (a dissolve) takes the meshes it needs with
        /// <see cref="LeavingPiece.TakeMesh"/>. Not raised when a scene unloads with its pieces in it.
        /// </summary>
        public static event Action<LeavingPiece> PieceLeaving;

        private static readonly Queue<GameObject> liveDebris = new Queue<GameObject>();

        private Chunk[] chunks = new Chunk[0];
        private bool[] visited = new bool[0];
        private readonly List<ChunkBuild> builds = new List<ChunkBuild>();
        private readonly List<(int a, int b)> bonds = new List<(int a, int b)>();
        private readonly Queue<int> queue = new Queue<int>();
        private readonly List<int> broken = new List<int>();

        private FractureOperation operation;
        private Stage stage;
        private ChunkJob chunkJob;
        private JobHandle cookHandle;
        private NativeArray<MeshId> cookMeshes;
        private int created;
        // The chunks being made: live (in `chunks`) only once all of them are, so nothing hits a half-made fracture.
        private Chunk[] building = new Chunk[0];
        private Material[] pendingMaterials;
        private readonly Stopwatch wallClock = new Stopwatch();
        private double mainThreadMs;
        private double collectMs;
        private double finishMs;
        // The fracture under way took its chunks from the bake.
        private bool fromBake;

        private Material[] chunkMaterials;
        // What a chunk draws with once it breaks off: chunkMaterials with the loose surface in every surface slot.
        private Material[] looseMaterials;
        private readonly List<Collider> sourceColliders = new List<Collider>();
        // What broke off since the last fracture and may still be around: loose chunks and fallen islands.
        private readonly List<GameObject> brokenPieces = new List<GameObject>();
        // The body the object moved on as the current break began (pieces leaving it keep its motion).
        private Rigidbody movingBody;
        private bool broke;
        private bool split = true;
        private MergedChunkMesh merged;
        private MeshRenderer mergedRenderer;
        private uint shaderUserValue;

        public static IReadOnlyList<VoronoiFracture> Active => active;
        public int ChunkCount => chunks.Length;

        /// <summary>Chunks computed ahead; used while <see cref="BakeKey"/> still matches theirs.</summary>
        public FractureBake Bake {
            get => bake;
            set => bake = value;
        }

        /// <summary>The build bakes this prefab's chunks (see <see cref="FractureBake"/>).</summary>
        public bool BakeInBuild {
            get => bakeInBuild;
            set => bakeInBuild = value;
        }

        /// <summary>The bake is there and still matches this object's settings.</summary>
        public bool HasCurrentBake => bake != null && bake.Key == BakeKey();

        /// <summary>A background fracture is under way (see <see cref="FractureAsync"/>).</summary>
        public bool IsFracturing => operation != null && !operation.IsDone;

        /// <summary>True once the chunk colliders are live (always, unless <c>solidUntilBroken</c> keeps the object whole until a first break).</summary>
        public bool IsSplit => split;

        /// <summary>A chunk has broken off since the last fracture: <see cref="Restore"/> makes the object whole again.</summary>
        public bool HasBroken => broke;

        /// <summary>Raised when the chunk colliders take over from the object's own (colliders changed: recompute anything cached from them).</summary>
        public event Action Split;

        /// <summary>
        /// Raised when <see cref="Fracture"/> has built the chunks, their merged mesh and their colliders: the renderers
        /// and colliders that make up the object were replaced (recompute anything cached from them).
        /// </summary>
        public event Action Fractured;

        /// <summary>
        /// Raised when <see cref="ApplyDamage"/> has broken chunks off, after any group that lost its support fell: what
        /// <see cref="IsAttached"/> says changed. A fracture made again (<see cref="Fractured"/>) has every chunk attached.
        /// </summary>
        public event Action ChunksBroke;

        /// <summary>
        /// The shader user value (<see cref="MeshRenderer.SetShaderUserValue"/>) every renderer the fracture makes carries: its
        /// pieces, their merged mesh and the islands that fall. Setting it sets it on those already made too. A look a shader
        /// picks per object from it (a paint colour, a dead screen) stays on the pieces once the object breaks.
        /// </summary>
        public uint ShaderUserValue {
            get => shaderUserValue;
            set {
                shaderUserValue = value;
                if (mergedRenderer != null) {
                    mergedRenderer.SetShaderUserValue(value);
                }

                foreach (Chunk chunk in chunks) {
                    if (chunk.renderer != null) {
                        chunk.renderer.SetShaderUserValue(value);
                    }
                }

                foreach (GameObject piece in brokenPieces) {
                    if (piece != null && piece.TryGetComponent(out MeshRenderer island)) {
                        island.SetShaderUserValue(value);
                    }
                }
            }
        }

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

        // The object is about to be made again (Restore): what OnFractured hid shows again, so it stands whole, and solid,
        // until its new chunks take over, as it did before its first fracture.
        protected virtual void OnRestoring() => ShowSourceMesh();

        /// <summary>
        /// Everything that shapes the chunks: the shape, its settings, its world scale, the seed. A bake is used only while
        /// its key is this one.
        /// </summary>
        public Hash128 BakeKey() {
            var hash = new Hash128();
            hash.Append(GetType().FullName);
            hash.Append(seed);
            hash.Append(jitter);
            Vector3 scale = transform.lossyScale;
            hash.Append(Mathf.RoundToInt(scale.x * 1e4f));
            hash.Append(Mathf.RoundToInt(scale.y * 1e4f));
            hash.Append(Mathf.RoundToInt(scale.z * 1e4f));
            hash.Append(ChunksNeedTangents(ChunkMaterials()) ? 1 : 0);
            HashInputs(ref hash);
            return hash;
        }

        // Shapes add every setting their chunks depend on (a mesh, a size, a density, world-space anchoring).
        protected virtual void HashInputs(ref Hash128 hash) {
        }

        // A mesh by what a bake depends on and a player can still read: name, size and layout.
        protected static void HashMesh(ref Hash128 hash, Mesh mesh) {
            if (mesh == null) {
                hash.Append(0);
                return;
            }

            hash.Append(mesh.name);
            hash.Append(mesh.vertexCount);
            hash.Append(mesh.subMeshCount);
            Bounds bounds = mesh.bounds;
            hash.Append(Mathf.RoundToInt(bounds.center.x * 1e4f));
            hash.Append(Mathf.RoundToInt(bounds.center.y * 1e4f));
            hash.Append(Mathf.RoundToInt(bounds.center.z * 1e4f));
            hash.Append(Mathf.RoundToInt(bounds.size.x * 1e4f));
            hash.Append(Mathf.RoundToInt(bounds.size.y * 1e4f));
            hash.Append(Mathf.RoundToInt(bounds.size.z * 1e4f));
        }

        // A world rotation, for shapes whose anchoring goes by world height: which way is up, to 0.1 per axis (a few
        // degrees), so an object that settled on the ground, or whose pose came over the network, still counts as standing
        // as it was baked.
        protected static void HashRotation(ref Hash128 hash, Quaternion rotation) {
            Vector3 up = rotation * Vector3.up;
            hash.Append(Mathf.RoundToInt(up.x * 10f));
            hash.Append(Mathf.RoundToInt(up.y * 10f));
            hash.Append(Mathf.RoundToInt(up.z * 10f));
        }

        // Destroys a mesh made for a fracture, in Play mode or in the editor (a bake).
        protected static void Discard(UnityEngine.Object made) {
            if (made == null) {
                return;
            }

            if (Application.isPlaying) {
                Destroy(made);
            } else {
                DestroyImmediate(made);
            }
        }

        // Editor: computes the chunks now, the same way a fracture does, for a FractureBake. Null when nothing fractures.
        internal BakeResult ComputeForBake() {
            NeedsTangents = ChunksNeedTangents(ChunkMaterials());
            var output = new List<ChunkBuild>();
            var pairs = new List<(int a, int b)>();
            ChunkJob job = ScheduleChunks();
            if (job != null) {
                job.Handle.Complete();
                job.Collect(output, pairs);
                job.Dispose();
            } else if (!GenerateChunks(output, pairs)) {
                return null;
            }

            if (output.Count == 0) {
                return null;
            }

            var result = new BakeResult {
                key = BakeKey(),
                renders = new Mesh[output.Count],
                colliders = new Mesh[output.Count][],
                // A shape with several hulls per chunk (a model's parts) keeps them all, even where a chunk has one.
                colliderSets = output.Exists(build => build.colliders != null),
                pivots = new Vector3[output.Count],
                masses = new float[output.Count],
                anchored = new bool[output.Count],
                bonds = new Vector2Int[pairs.Count]
            };

            for (int i = 0; i < output.Count; i++) {
                ChunkBuild build = output[i];
                result.renders[i] = build.render;
                result.colliders[i] = build.colliders ?? (build.collider != null ? new[] { build.collider } : new Mesh[0]);
                result.pivots[i] = build.pivot;
                result.masses[i] = build.mass;
                result.anchored[i] = build.anchored;
            }

            for (int i = 0; i < pairs.Count; i++) {
                result.bonds[i] = new Vector2Int(pairs[i].a, pairs[i].b);
            }

            return result;
        }

        // Shapes that can compute their chunks on worker threads schedule the jobs here; null runs GenerateChunks on the main thread.
        protected virtual ChunkJob ScheduleChunks() => null;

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
            if (!fractureOnStart) {
                return;
            }

            if (fractureInBackground) {
                FractureAsync();
            } else {
                Fracture();
            }
        }

        protected virtual void OnDestroy() => Cancel();

        public void Reseed(int newSeed) {
            seed = newSeed;
            Fracture();
        }

        // Fractures now, in this frame: the same work as FractureAsync, finished at once.
        [ContextMenu("Fracture")]
        public void Fracture() {
            FractureOperation started = FractureAsync();
            started?.Complete();
        }

        /// <summary>
        /// Makes the object whole again, as if it had never broken: the pieces that broke off and are still around go, its own
        /// mesh and colliders stand in, whole and solid, and its chunks are made again the way its first fracture made them
        /// (the same seed and bake, so every peer restoring the same object gets the same chunks), in the background or at
        /// once as that fracture was set to, taking over when done. Null outside Play mode.
        /// </summary>
        public FractureOperation Restore() {
            if (!Application.isPlaying) {
                return null;
            }

            RemoveBrokenPieces();
            OnRestoring();
            FractureOperation started = FractureAsync();
            if (!fractureInBackground) {
                started?.Complete();
            }

            return started;
        }

        /// <summary>
        /// Fractures in the background: the cut and the chunk meshes on worker threads (for shapes that schedule jobs), the
        /// colliders cooked on worker threads, the chunk objects made a few per frame. Fracturing again, or destroying the
        /// object, cancels a fracture still under way; disabling it doesn't. Null outside Play mode.
        /// </summary>
        public FractureOperation FractureAsync() {
            if (!Application.isPlaying) {
                Debug.LogWarning($"[{GetType().Name}] Fracture runs in Play mode. Select the object in Edit mode to preview the pattern.", this);
                return null;
            }

            Cancel();
            ClearChunks();
            operation = new FractureOperation(this);
            wallClock.Restart();
            mainThreadMs = 0;
            collectMs = 0;
            finishMs = 0;
            builds.Clear();
            bonds.Clear();
            created = 0;
            // Reading the shape and scheduling its jobs is main-thread work too: it waits for room in a frame's budget.
            stage = Stage.Starting;
            FractureScheduler.Add(this);
            return operation;
        }

        // Reads the shape and starts its jobs, or takes the chunks from the bake; a shape without jobs computes its
        // chunks here, on the main thread.
        private void Begin() {
            pendingMaterials = ChunkMaterials();
            NeedsTangents = ChunksNeedTangents(pendingMaterials);
            fromBake = bake != null && bake.Key == BakeKey();
            if (fromBake) {
                LoadBake();
                ScheduleCooking();
                return;
            }

            if (bake != null) {
                Debug.LogWarning($"[{GetType().Name}] {name}: bake '{bake.name}' no longer matches this object's settings; fracturing at runtime. Bake it again.", this);
            }

            chunkJob = ScheduleChunks();
            if (chunkJob != null) {
                stage = Stage.Computing;
            } else if (GenerateChunks(builds, bonds) && builds.Count > 0) {
                ScheduleCooking();
            } else {
                NothingToFracture();
            }
        }

        private void NothingToFracture() {
            Debug.LogWarning($"[{GetType().Name}] {name}: nothing to fracture.", this);
            FractureOperation failed = operation;
            operation = null;
            stage = Stage.None;
            FractureScheduler.Remove(this);
            failed.Finish(true);
        }

        // Advances the fracture under way within the frame's shared budget (FractureScheduler); true once it is done or
        // gone. Steps that can't be split (the start, meshes from the jobs, the finish) run only while they still fit.
        internal bool Step() {
            if (operation == null || operation.IsDone) {
                return true;
            }

            long start = Stopwatch.GetTimestamp();
            switch (stage) {
                case Stage.Starting:
                    if (FractureScheduler.Fits(FractureScheduler.Work.Start, 1)) {
                        Begin();
                        Spent(FractureScheduler.Work.Start, start, 1);
                    }

                    return operation == null;
                case Stage.Computing:
                    int cells = chunkJob.CellCount;
                    if (chunkJob.Handle.IsCompleted && FractureScheduler.Fits(FractureScheduler.Work.Collect, cells)) {
                        CollectChunks();
                        Spent(FractureScheduler.Work.Collect, start, cells);
                    }

                    return operation == null;
                case Stage.Cooking:
                    if (cookHandle.IsCompleted) {
                        EndCooking();
                        mainThreadMs += MillisecondsSince(start);
                    }

                    return false;
                case Stage.Creating:
                    if (created < builds.Count) {
                        while (created < builds.Count && FractureScheduler.HasBudget) {
                            CreateChunk(created);
                            created++;
                            FractureScheduler.Ran();
                        }

                        mainThreadMs += MillisecondsSince(start);
                        return false;
                    }

                    int count = building.Length;
                    if (!FractureScheduler.Fits(FractureScheduler.Work.Finish, count)) {
                        return false;
                    }

                    // FinishFracture counts its own time (its log reports the total).
                    FinishFracture();
                    FractureScheduler.Ran(FractureScheduler.Work.Finish, MillisecondsSince(start), count);
                    // A Completed listener may have fractured it again: that one is still under way.
                    return operation == null;
                default:
                    return true;
            }
        }

        private void Spent(FractureScheduler.Work work, long start, int chunks) {
            double milliseconds = MillisecondsSince(start);
            mainThreadMs += milliseconds;
            FractureScheduler.Ran(work, milliseconds, chunks);
        }

        // FractureOperation.Complete: waits for the jobs and makes every remaining chunk now.
        internal void FinishNow(FractureOperation target) {
            if (target != operation) {
                return;
            }

            long start = Stopwatch.GetTimestamp();
            if (stage == Stage.Starting) {
                Begin();
            }

            if (stage == Stage.Computing) {
                CollectChunks();
            }

            if (operation == null) {
                return;
            }

            if (stage == Stage.Cooking) {
                EndCooking();
            }

            while (created < builds.Count) {
                CreateChunk(created);
                created++;
            }

            mainThreadMs += MillisecondsSince(start);
            FractureScheduler.Remove(this);
            FinishFracture();
        }

        // Called by the scheduler when a step threw: the fracture is abandoned so the others go on.
        internal void Abandon() => Cancel();

        private static double MillisecondsSince(long timestamp) {
            return (Stopwatch.GetTimestamp() - timestamp) * 1000.0 / Stopwatch.Frequency;
        }

        private void CollectChunks() {
            long start = Stopwatch.GetTimestamp();
            chunkJob.Handle.Complete();
            chunkJob.Collect(builds, bonds);
            collectMs = MillisecondsSince(start);
            chunkJob.Dispose();
            chunkJob = null;
            if (builds.Count == 0) {
                NothingToFracture();
                return;
            }

            ScheduleCooking();
        }

        // The chunks of the bake: its meshes are assets, shared by every object using the bake.
        private void LoadBake() {
            bool sets = bake.HasColliderSets;
            for (int i = 0; i < bake.ChunkCount; i++) {
                Mesh render = bake.RenderMesh(i);
                builds.Add(new ChunkBuild {
                    render = render,
                    collider = render != null && !sets ? bake.ColliderMesh(i) : null,
                    colliders = render != null && sets ? bake.ColliderSet(i) : null,
                    pivot = bake.Pivot(i),
                    mass = bake.Mass(i),
                    anchored = bake.Anchored(i),
                    shared = true
                });
            }

            bake.AddBonds(bonds);
        }

        // Every chunk collider is cooked on worker threads with the options its MeshCollider will ask for. A bake's meshes
        // are shared by every object using the bake: each is cooked once (SharedCooking), and the other objects wait for
        // that cooking instead of cooking it again.
        private void ScheduleCooking() {
            var meshes = new List<MeshId>(builds.Count);
            var shared = new List<Mesh>();
            JobHandle sharedReady = default;
            foreach (ChunkBuild build in builds) {
                if (build.render == null) {
                    continue;
                }

                if (build.colliders != null) {
                    foreach (Mesh collider in build.colliders) {
                        Cook(collider, build.shared, meshes, shared, ref sharedReady);
                    }
                } else {
                    Cook(build.collider, build.shared, meshes, shared, ref sharedReady);
                }
            }

            cookMeshes = new NativeArray<MeshId>(meshes.ToArray(), Allocator.Persistent);
            JobHandle cooking = new CookCollidersJob { meshes = cookMeshes }.Schedule(cookMeshes.Length, 1);
            foreach (Mesh mesh in shared) {
                SharedCooking.Started(mesh, cooking);
            }

            cookHandle = JobHandle.CombineDependencies(cooking, sharedReady);
            stage = Stage.Cooking;
        }

        // Adds a chunk collider to this fracture's cooking, unless it is a bake's mesh already cooked or being cooked: then
        // the fracture waits for that cooking instead.
        private static void Cook(Mesh collider, bool fromBake, List<MeshId> meshes, List<Mesh> shared, ref JobHandle sharedReady) {
            if (collider == null) {
                return;
            }

            if (!fromBake) {
                meshes.Add(IdOf(collider));
                return;
            }

            if (SharedCooking.TryGet(collider, out JobHandle done)) {
                sharedReady = JobHandle.CombineDependencies(sharedReady, done);
                return;
            }

            if (!shared.Contains(collider)) {
                shared.Add(collider);
                meshes.Add(IdOf(collider));
            }
        }

        private static MeshId IdOf(Mesh mesh) {
#if UNITY_6000_2_OR_NEWER
            return mesh.GetEntityId();
#else
            return mesh.GetInstanceID();
#endif
        }

        private void EndCooking() {
            cookHandle.Complete();
            if (cookMeshes.IsCreated) {
                cookMeshes.Dispose();
            }

            building = new Chunk[builds.Count];
            for (int i = 0; i < builds.Count; i++) {
                ChunkBuild build = builds[i];
                building[i] = new Chunk {
                    pivot = build.pivot,
                    mass = Mathf.Max(0.01f, build.mass),
                    health = chunkHealth,
                    anchored = build.anchored,
                    attached = build.render != null,
                    restBounds = build.render != null ? new Bounds(build.pivot + build.render.bounds.center, build.render.bounds.size) : default
                };
            }

            created = 0;
            stage = Stage.Creating;
        }

        private void CreateChunk(int index) {
            if (building[index].attached) {
                CreateChunkObject(index, builds[index], pendingMaterials);
            }
        }

        private void FinishFracture() {
            long start = Stopwatch.GetTimestamp();
            chunks = building;
            building = new Chunk[0];
            visited = new bool[chunks.Length];
            builds.Clear();
            FractureOperation done = operation;
            operation = null;
            stage = Stage.None;
            bool finished = false;
            try {
                foreach (var (a, b) in bonds) {
                    chunks[a].neighbors.Add(b);
                    chunks[b].neighbors.Add(a);
                }

                chunkMaterials = pendingMaterials;
                looseMaterials = LooseMaterials(chunkMaterials);
                pendingMaterials = null;
                BuildMergedMesh();
                ApplyRenderMode();
                OnFractured();
                // After the shape hid its source (colliders included): a solid-until-broken object takes them back.
                ApplyColliderMode();
                finished = true;
            } finally {
                // Made inactive, the chunks go live together: until now no raycast met them and they weren't part of the
                // object's rigidbody. Whatever failed above, they go live and the operation ends: an object left with its
                // source hidden and its chunks off would be worse.
                foreach (Chunk chunk in chunks) {
                    if (chunk.gameObject != null) {
                        chunk.gameObject.SetActive(true);
                    }
                }

                done.Finish(!finished);
            }

            finishMs = MillisecondsSince(start);
            mainThreadMs += finishMs;
            Debug.Log($"[{GetType().Name}] {name}: {(fromBake ? $"bake '{bake.name}'" : Describe())} -> {chunks.Length} chunks, {bonds.Count} bonds in {wallClock.Elapsed.TotalMilliseconds:0.00} ms, " +
                      $"{mainThreadMs:0.00} ms of it on the main thread (meshes from jobs {collectMs:0.00}, merge and finish {finishMs:0.00})", this);
            Fractured?.Invoke();
        }

        // Abandons a fracture under way without waiting for its jobs: the scheduler frees their memory and every chunk mesh
        // (the cooking may still be reading them) once they finish. Chunk objects made so far are destroyed; they never went
        // live, so their FractureChunk never frees anything itself.
        private void Cancel() {
            if (operation == null) {
                return;
            }

            ChunkJob job = chunkJob;
            NativeArray<MeshId> cooking = cookMeshes;
            JobHandle handle = job != null ? job.Handle : cookHandle;
            var meshes = new List<ChunkBuild>(builds);
            Chunk[] made = building;
            FractureOperation cancelled = operation;
            chunkJob = null;
            cookMeshes = default;
            cookHandle = default;
            building = new Chunk[0];
            builds.Clear();
            stage = Stage.None;
            operation = null;
            FractureScheduler.Remove(this);
            try {
                foreach (Chunk chunk in made) {
                    if (chunk.gameObject != null) {
                        Destroy(chunk.gameObject);
                    }
                }

                cancelled.Finish(true);
            } finally {
                FractureScheduler.FreeWhenDone(handle, () => {
                    job?.Dispose();
                    if (cooking.IsCreated) {
                        cooking.Dispose();
                    }

                    foreach (ChunkBuild build in meshes) {
                        DestroyBuild(build);
                    }
                });
            }
        }

        private static void DestroyBuild(ChunkBuild build) {
            if (build.shared) {
                return;
            }

            DestroyMesh(build.render);
            DestroyMesh(build.collider);
            if (build.colliders != null) {
                foreach (Mesh collider in build.colliders) {
                    DestroyMesh(collider);
                }
            }
        }

        private static void DestroyMesh(Mesh mesh) => Discard(mesh);

        // The cooking of the meshes bakes share (FractureBake assets): each mesh is cooked once while it is loaded, by the
        // first object to need it, and every other object using the bake waits for that cooking. Physics.BakeMesh must not
        // run on a mesh another job is cooking, or while a MeshCollider is being made from it: with several objects using
        // one bake (a level full of the same crate), each cooking the bake's meshes for itself crashed the engine.
        // Main thread only.
        private static class SharedCooking {
            private struct Cooking {
                // Kept to tell a mesh still loaded from one unloaded since (its cooked data went with it).
                public Mesh mesh;
                public JobHandle done;
            }

            private static readonly Dictionary<MeshId, Cooking> ByMesh = new Dictionary<MeshId, Cooking>();

            // The mesh is cooked, or being cooked (done when `done` is): nothing to cook.
            internal static bool TryGet(Mesh mesh, out JobHandle done) {
                if (ByMesh.TryGetValue(IdOf(mesh), out Cooking cooking) && cooking.mesh != null) {
                    done = cooking.done;
                    return true;
                }

                done = default;
                return false;
            }

            internal static void Started(Mesh mesh, JobHandle done) {
                ByMesh[IdOf(mesh)] = new Cooking { mesh = mesh, done = done };
            }

            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
            private static void ResetStatics() => ByMesh.Clear();
        }

        // A plain job (Physics.BakeMesh is an engine call Burst can't compile): it still runs on the worker threads.
        private struct CookCollidersJob : IJobParallelFor {
            [ReadOnly] public NativeArray<MeshId> meshes;

            public void Execute(int index) => Physics.BakeMesh(meshes[index], true, CookingOptions);
        }

        public bool IsAttached(int index) => index >= 0 && index < chunks.Length && chunks[index].attached;

        /// <summary>
        /// The box a chunk's mesh fills where it sits while it is part of the object, in the object's own space, whether or
        /// not it is still attached (where a broken one left a hole). Empty for an empty cell or an index out of range.
        /// </summary>
        public Bounds ChunkBounds(int index) => index >= 0 && index < chunks.Length ? chunks[index].restBounds : default;

        /// <summary>
        /// With no anchored chunk, the biggest connected group stays as the object and only smaller groups fall (a loose object
        /// keeps its body as pieces break off). Off: with nothing anchored, every group falls.
        /// </summary>
        public bool KeepBiggestGroup {
            get => keepBiggestGroup;
            set => keepBiggestGroup = value;
        }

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
            broke = true;
            movingBody = MovingBody();
            foreach (int i in broken) {
                chunks[i].attached = false;
                SpawnDebris(chunks[i], worldPoint, direction, impulse);
            }

            DropUnsupportedChunks();
            ChunksBroke?.Invoke();
        }

        // Chunk meshes carry tangents when any material they are drawn with, attached or loose, has a normal map.
        private bool ChunksNeedTangents(Material[] materials) {
            if (UsesNormalMap(looseSurfaceMaterial)) {
                return true;
            }

            foreach (Material material in materials) {
                if (UsesNormalMap(material)) {
                    return true;
                }
            }

            return false;
        }

        private static bool UsesNormalMap(Material material) {
            return material != null && material.HasProperty("_BumpMap") && material.GetTexture("_BumpMap") != null;
        }

        // The interior is the last slot (every shape's submesh order); every slot before it is the object's surface.
        private Material[] LooseMaterials(Material[] attached) {
            if (looseSurfaceMaterial == null || attached == null || attached.Length < 2) {
                return attached;
            }

            var loose = new Material[attached.Length];
            for (int i = 0; i < attached.Length - 1; i++) {
                loose[i] = looseSurfaceMaterial;
            }

            loose[attached.Length - 1] = attached[attached.Length - 1];
            return loose;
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

        // The object's own mesh and colliders show again (a restore, until the new chunks replace them).
        protected void ShowSourceMesh() {
            if (TryGetComponent(out MeshRenderer sourceRenderer)) {
                sourceRenderer.enabled = true;
            }

            foreach (Collider sourceCollider in GetComponents<Collider>()) {
                sourceCollider.enabled = true;
            }
        }

        // Support graph check: BFS from every anchored chunk through intact bonds.
        // Any attached chunk the search can't reach has nothing holding it up.
        private void DropUnsupportedChunks() {
            Array.Clear(visited, 0, visited.Length);
            queue.Clear();

            bool anchoredAny = false;
            for (int i = 0; i < chunks.Length; i++) {
                if (chunks[i].attached && chunks[i].anchored) {
                    visited[i] = true;
                    queue.Enqueue(i);
                    anchoredAny = true;
                }
            }

            Flood(null);
            if (!anchoredAny && keepBiggestGroup) {
                HoldBiggestGroup();
            }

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

        // A loose object: its biggest connected group (by mass) holds as an anchor would, and only the rest fall.
        private void HoldBiggestGroup() {
            var group = new List<int>();
            var biggest = new List<int>();
            float biggestMass = -1f;
            for (int i = 0; i < chunks.Length; i++) {
                if (!chunks[i].attached || visited[i]) {
                    continue;
                }

                group.Clear();
                visited[i] = true;
                queue.Enqueue(i);
                Flood(group);
                float mass = 0f;
                foreach (int index in group) {
                    mass += chunks[index].mass;
                }

                if (mass > biggestMass) {
                    biggestMass = mass;
                    (biggest, group) = (group, biggest);
                }
            }

            Array.Clear(visited, 0, visited.Length);
            foreach (int index in biggest) {
                visited[index] = true;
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
            // The piece leaves the merged mesh (a hole appears there) and draws itself from now on, as loose stuff.
            HideFromMergedMesh(chunk);
            chunk.renderer.sharedMaterials = looseMaterials;
            chunk.renderer.enabled = true;

            Transform piece = chunk.gameObject.transform;
            piece.SetParent(null, true);

            Vector3 away = piece.position - hitPoint;
            away = away.sqrMagnitude > 1e-6f ? away.normalized : direction;

            PrepareDebris(chunk.gameObject);
            Rigidbody body = AddBody(chunk.gameObject, chunk.mass, interpolateDebris, continuousDebris);
            InheritMotion(body, piece.position);
            body.AddForce((direction.normalized + away) * (0.5f * impulse), ForceMode.VelocityChange);
            body.AddTorque(Random.insideUnitSphere * impulse, ForceMode.VelocityChange);
            PieceClock.Add(chunk.gameObject, debrisLifetime);
            TrackDebris(chunk.gameObject);
            brokenPieces.Add(chunk.gameObject);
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
                Leave(liveDebris.Dequeue());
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
            broke = true;
            brokenPieces.Add(root);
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
                MeshRenderer islandRenderer = root.AddComponent<MeshRenderer>();
                islandRenderer.sharedMaterials = looseMaterials;
                islandRenderer.SetShaderUserValue(shaderUserValue);
                root.AddComponent<OwnedMesh>().mesh = islandMesh.Mesh;
            } else {
                foreach (int i in island) {
                    chunks[i].renderer.sharedMaterials = looseMaterials;
                    chunks[i].renderer.enabled = true;
                }
            }

            SplitColliders();
            InheritMotion(AddBody(root, mass, true, true), root.transform.position);
            if (islandLifetime > 0f) {
                PieceClock.Add(root, islandLifetime);
            }
        }

        /// <summary>The body the object moves on while it breaks (null: it stands still, or something else moves it).</summary>
        private Rigidbody MovingBody() {
            Rigidbody body = GetComponentInParent<Rigidbody>();
            return body != null && !body.isKinematic ? body : null;
        }

        /// <summary>A piece leaving a moving object (a thrown crate) keeps the motion the object had where the piece was.</summary>
        private void InheritMotion(Rigidbody piece, Vector3 position) {
            if (movingBody == null) {
                return;
            }

            piece.linearVelocity = movingBody.GetPointVelocity(position);
            piece.angularVelocity = movingBody.angularVelocity;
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
        private void CreateChunkObject(int index, ChunkBuild build, Material[] materials) {
            var go = new GameObject($"Chunk_{index}");
            // Inactive until the whole fracture is made (FinishFracture). Recorded at once, so a cancel finds it however far
            // it got.
            go.SetActive(false);
            building[index].gameObject = go;
            go.layer = gameObject.layer;
            go.transform.SetParent(transform, false);
            go.transform.localPosition = build.pivot;

            // Convex is exact for cells of a convex shape: every Voronoi cell is convex.
            Mesh[] colliderMeshes = build.colliders ?? new[] { build.collider };
            foreach (Mesh colliderMesh in colliderMeshes) {
                var meshCollider = go.AddComponent<MeshCollider>();
                meshCollider.convex = true;
                // The options the collider was cooked with on a worker thread: assigning it cooks nothing here.
                meshCollider.cookingOptions = CookingOptions;
                meshCollider.sharedMesh = colliderMesh;
            }

            go.AddComponent<MeshFilter>().sharedMesh = build.render;
            MeshRenderer chunkRenderer = go.AddComponent<MeshRenderer>();
            chunkRenderer.sharedMaterials = materials;
            chunkRenderer.SetShaderUserValue(shaderUserValue);
            building[index].renderer = chunkRenderer;
            go.AddComponent<FractureChunk>().Init(this, index, build.render, colliderMeshes, !build.shared);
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
            mergedRenderer.SetShaderUserValue(shaderUserValue);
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

        // The pieces that broke off go now (their meshes with them), instead of when their lifetime ends.
        private void RemoveBrokenPieces() {
            foreach (GameObject piece in brokenPieces) {
                Leave(piece);
            }

            brokenPieces.Clear();
        }

        /// <summary>A broken piece goes: <see cref="PieceLeaving"/> hears of it first, then it is destroyed.</summary>
        internal static void Leave(GameObject piece) {
            if (piece == null) {
                return;
            }

            try {
                PieceLeaving?.Invoke(new LeavingPiece(piece));
            } catch (Exception exception) {
                Debug.LogException(exception, piece);
            }

            Destroy(piece);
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
            broke = false;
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
