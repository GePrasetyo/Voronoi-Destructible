using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

namespace VoronoiDestruction {
    // Voronoi fracture for real models: any mesh, convex or not, closed or not, spread over any
    // number of child renderers and materials (an imported prop with LODs, decals and separate
    // parts). Chunks are cut out of the model's own triangles, so the surface keeps its UVs,
    // normal maps and materials; only the faces a cut creates use the interior material.
    // Meshes need Read/Write enabled in their import settings.
    [DisallowMultipleComponent]
    public class VoronoiProp : VoronoiFracture {
        [Header("Prop fracture")]
        [Tooltip("Rough chunk size in meters. Seeds sit on a grid of this size and are only kept near the model, " +
                 "so empty space (a window, the air around a cactus) gets no chunks.")]
        [SerializeField, Min(0.02f)] private float chunkSize = 0.25f;
        [Tooltip("kg per cubic meter.")]
        [SerializeField, Min(1f)] private float density = 600f;
        [SerializeField] private Material interiorMaterial;
        [SerializeField, Min(0.01f)] private float interiorUvScale = 1f;
        [Tooltip("Renderers to fracture. Empty = every active MeshRenderer under this object, and only LOD 0 when there's a LODGroup. " +
                 "Renderers left out (VFX, for example) stay as they are.")]
        [SerializeField] private List<MeshRenderer> renderers = new List<MeshRenderer>();

        [Header("Support")]
        [Tooltip("Chunks at the model's lowest point (world Y) are held in place, like a prop standing on the ground.")]
        [SerializeField] private bool anchorBottom = true;
        [Tooltip("Chunks at the model's highest point (world Y) are held in place, like something hanging from a ceiling.")]
        [SerializeField] private bool anchorTop;
        [Tooltip("Chunks this close across a crack hold each other up, so parts that only touch (a plank on a post) stay connected.")]
        [SerializeField, Min(0f)] private float bondDistance = 0.02f;

        [Header("Colliders")]
        [Tooltip("Each separate part inside a chunk gets its own convex collider, up to this many; past that the chunk gets one hull.")]
        [SerializeField, Range(1, 8)] private int maxCollidersPerChunk = 4;

        private List<MeshRenderer> sources;
        private readonly List<Renderer> hiddenRenderers = new List<Renderer>();
        private readonly List<Collider> hiddenColliders = new List<Collider>();
        private LODGroup lodGroup;
        private int sourceTriangles;
        private int seedCount;

        private int previewKey;
        private ConvexCell[] previewCells;
        private Vector3 previewScale;

        private void Awake() {
            CollectSources();
        }

        protected override bool GenerateChunks(List<ChunkBuild> output, List<(int a, int b)> bondPairs) {
            EnsureSources();

            Vector3 scale = WorldScale();
            if (!TryBuildSource(scale, out PropSource source)) {
                return false;
            }

            List<Double3> seeds = GenerateSeeds(source);
            seedCount = seeds.Count;
            ConvexCell[] cells = ComputeCells(source, seeds);
            var settings = new PropChunkSettings {
                interiorUvScale = interiorUvScale,
                bondDistance = bondDistance,
                minColliderSize = chunkSize * 0.15,
                maxColliders = maxCollidersPerChunk
            };

            // Cells don't share anything, so they're cut in parallel; the meshes are made on the main thread.
            var built = new PropChunk[cells.Length];
            Parallel.For(0, cells.Length, i => built[i] = PropChunkBuilder.Build(cells[i], source, settings));

            Matrix4x4 toWorld = transform.localToWorldMatrix;
            float objectBottom = float.MaxValue, objectTop = float.MinValue;
            foreach (Double3 p in source.positions) {
                float y = toWorld.MultiplyPoint3x4(ToLocal(p, scale)).y;
                objectBottom = Mathf.Min(objectBottom, y);
                objectTop = Mathf.Max(objectTop, y);
            }

            float tolerance = Mathf.Max(0.01f, (objectTop - objectBottom) * 0.02f);
            foreach (PropChunk chunk in built) {
                if (chunk.IsEmpty) {
                    output.Add(default);
                    continue;
                }

                float chunkBottom = float.MaxValue, chunkTop = float.MinValue;
                foreach (Vector3 v in chunk.vertices) {
                    float y = toWorld.MultiplyPoint3x4(chunk.pivot + v).y;
                    chunkBottom = Mathf.Min(chunkBottom, y);
                    chunkTop = Mathf.Max(chunkTop, y);
                }

                output.Add(new ChunkBuild {
                    render = CreateRenderMesh(chunk, source.hasTangents),
                    colliders = CreateColliderMeshes(chunk),
                    pivot = chunk.pivot,
                    mass = (float)(chunk.volume * density),
                    anchored = (anchorBottom && chunkBottom <= objectBottom + tolerance) || (anchorTop && chunkTop >= objectTop - tolerance)
                });
            }

            // Neighbouring cells hold each other up when both have geometry close to their shared
            // face in the same place: a cut through one part, or two parts touching across it.
            for (int i = 0; i < built.Length; i++) {
                if (built[i].IsEmpty) {
                    continue;
                }

                foreach (KeyValuePair<int, (Double3 min, Double3 max)> face in built[i].nearFaces) {
                    int j = face.Key;
                    if (j > i && !built[j].IsEmpty && built[j].nearFaces.TryGetValue(i, out (Double3 min, Double3 max) other) && Overlap(face.Value, other, bondDistance)) {
                        bondPairs.Add((i, j));
                    }
                }
            }

            return true;
        }

        protected override string Describe() => $"{sources.Count} meshes, {sourceTriangles} triangles, {seedCount} seeds";

        protected override void HashInputs(ref Hash128 hash) {
            EnsureSources();

            hash.Append(chunkSize);
            hash.Append(density);
            hash.Append(interiorUvScale);
            hash.Append(bondDistance);
            hash.Append(maxCollidersPerChunk);
            hash.Append(anchorBottom ? 1 : 0);
            hash.Append(anchorTop ? 1 : 0);
            // Every part of the model: its mesh, where it sits in this object, and which material slot each submesh draws.
            List<Material> materials = SurfaceMaterials();
            hash.Append(materials.Count);
            foreach (MeshRenderer sourceRenderer in sources) {
                Mesh mesh = MeshOf(sourceRenderer);
                HashMesh(ref hash, mesh);
                if (mesh == null) {
                    continue;
                }

                hash.Append(mesh.isReadable ? 1 : 0);
                // By the transforms between the part and this object as authored, not through world space: exactly the
                // same on every peer, wherever the object stands.
                for (Transform part = sourceRenderer.transform; part != null && part != transform; part = part.parent) {
                    Vector3 position = part.localPosition;
                    Quaternion rotation = part.localRotation;
                    Vector3 scale = part.localScale;
                    hash.Append(position.x);
                    hash.Append(position.y);
                    hash.Append(position.z);
                    hash.Append(rotation.x);
                    hash.Append(rotation.y);
                    hash.Append(rotation.z);
                    hash.Append(rotation.w);
                    hash.Append(scale.x);
                    hash.Append(scale.y);
                    hash.Append(scale.z);
                }

                Material[] shared = sourceRenderer.sharedMaterials;
                for (int s = 0; s < mesh.subMeshCount && s < shared.Length; s++) {
                    hash.Append(materials.IndexOf(shared[s]));
                }
            }

            if (anchorBottom || anchorTop) {
                HashRotation(ref hash, transform.rotation);
            }
        }

        protected override Material[] ChunkMaterials() {
            EnsureSources();

            List<Material> materials = SurfaceMaterials();
            materials.Add(interiorMaterial != null ? interiorMaterial : materials.Count > 0 ? materials[0] : null);
            return materials.ToArray();
        }

        protected override void OnRestoring() => SetSourceShown(true);

        protected override void OnFractured() => SetSourceShown(false);

        // The model as built (its LODs, renderers and colliders), shown whole, or hidden while its chunks stand in for it.
        private void SetSourceShown(bool shown) {
            if (lodGroup != null) {
                lodGroup.enabled = shown;
            }

            foreach (Renderer sourceRenderer in hiddenRenderers) {
                if (sourceRenderer != null) {
                    sourceRenderer.enabled = shown;
                }
            }

            foreach (Collider sourceCollider in hiddenColliders) {
                if (sourceCollider != null) {
                    sourceCollider.enabled = shown;
                }
            }
        }

        protected override void DrawPreviewGizmo() {
            CollectSources();
            Vector3 scale = WorldScale();
            int key = HashCode.Combine(scale, chunkSize, Jitter, Seed, sources.Count, sources.Count > 0 ? MeshOf(sources[0]) : null);
            if (previewCells == null || key != previewKey) {
                previewKey = key;
                previewCells = TryBuildSource(scale, out PropSource source) ? ComputeCells(source, GenerateSeeds(source)) : new ConvexCell[0];
                previewScale = scale;
            }

            foreach (ConvexCell cell in previewCells) {
                foreach (CellFace face in cell.faces) {
                    if (face.tag < 0) {
                        continue;
                    }

                    for (int i = 0; i < face.points.Count; i++) {
                        Gizmos.DrawLine(ToLocal(face.points[i], previewScale), ToLocal(face.points[(i + 1) % face.points.Count], previewScale));
                    }
                }
            }
        }

        // The model's parts: in Play taken once, before any chunk exists (chunks are children of this object too); in the
        // editor taken again every time, since the object can change between bakes.
        private void EnsureSources() {
            if (sources == null || !Application.isPlaying) {
                CollectSources();
            }
        }

        // Taken once, before any chunk exists: chunks are children of this object too.
        private void CollectSources() {
            sources = new List<MeshRenderer>();
            hiddenRenderers.Clear();
            hiddenColliders.Clear();

            lodGroup = GetComponentInChildren<LODGroup>();
            var lowerLods = new HashSet<Renderer>();
            if (lodGroup != null) {
                LOD[] lods = lodGroup.GetLODs();
                for (int i = 0; i < lods.Length; i++) {
                    foreach (Renderer lodRenderer in lods[i].renderers) {
                        if (lodRenderer != null) {
                            hiddenRenderers.Add(lodRenderer);
                            if (i > 0) {
                                lowerLods.Add(lodRenderer);
                            }
                        }
                    }
                }

                if (lods.Length > 0) {
                    lowerLods.ExceptWith(lods[0].renderers);
                }
            }

            if (renderers.Count > 0) {
                foreach (MeshRenderer listed in renderers) {
                    if (listed != null) {
                        sources.Add(listed);
                    }
                }
            } else {
                foreach (MeshRenderer child in GetComponentsInChildren<MeshRenderer>()) {
                    if (child.enabled && !lowerLods.Contains(child) && child.GetComponent<FractureChunk>() == null && child.GetComponent<OwnedMesh>() == null) {
                        sources.Add(child);
                    }
                }
            }

            foreach (MeshRenderer sourceRenderer in sources) {
                if (!hiddenRenderers.Contains(sourceRenderer)) {
                    hiddenRenderers.Add(sourceRenderer);
                }
            }

            foreach (Collider sourceCollider in GetComponentsInChildren<Collider>(true)) {
                if (!sourceCollider.isTrigger && sourceCollider.GetComponent<FractureChunk>() == null) {
                    hiddenColliders.Add(sourceCollider);
                }
            }
        }

        // One slot per distinct material, in renderer order; the interior material comes after them.
        private List<Material> SurfaceMaterials() {
            var materials = new List<Material>();
            foreach (MeshRenderer sourceRenderer in sources) {
                Mesh mesh = MeshOf(sourceRenderer);
                if (mesh == null) {
                    continue;
                }

                Material[] shared = sourceRenderer.sharedMaterials;
                for (int s = 0; s < mesh.subMeshCount && s < shared.Length; s++) {
                    if (!materials.Contains(shared[s])) {
                        materials.Add(shared[s]);
                    }
                }
            }

            return materials;
        }

        private bool TryBuildSource(Vector3 scale, out PropSource source) {
            source = null;
            List<Material> materials = SurfaceMaterials();
            var positions = new List<Double3>();
            var normals = new List<Vector3>();
            var tangents = new List<Vector4>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            var triangleMaterial = new List<int>();
            var triangleShell = new List<int>();
            var triangleBackward = new List<bool>();
            var meshVertices = new List<Vector3>();
            var meshNormals = new List<Vector3>();
            var meshTangents = new List<Vector4>();
            var meshUvs = new List<Vector2>();
            var indices = new List<int>();
            var shellClosed = new List<bool>();
            bool hasTangents = true;
            Matrix4x4 worldToLocal = transform.worldToLocalMatrix;

            foreach (MeshRenderer sourceRenderer in sources) {
                Mesh mesh = MeshOf(sourceRenderer);
                if (mesh == null) {
                    continue;
                }

                if (!mesh.isReadable) {
                    if (Application.isPlaying) {
                        Debug.LogWarning($"[VoronoiProp] {name}: enable Read/Write on '{mesh.name}' so it can be fractured; it's left out.", this);
                    }

                    continue;
                }

                // Child meshes go into this object's local space, so chunks can live directly under it.
                Matrix4x4 toLocal = worldToLocal * sourceRenderer.transform.localToWorldMatrix;
                Matrix4x4 normalMatrix = toLocal.inverse.transpose;
                bool mirrored = toLocal.determinant < 0f;
                int baseVertex = positions.Count;

                mesh.GetVertices(meshVertices);
                mesh.GetNormals(meshNormals);
                mesh.GetTangents(meshTangents);
                mesh.GetUVs(0, meshUvs);
                bool meshHasNormals = meshNormals.Count == meshVertices.Count;
                bool meshHasTangents = meshTangents.Count == meshVertices.Count;
                bool meshHasUvs = meshUvs.Count == meshVertices.Count;
                hasTangents &= meshHasTangents;

                for (int v = 0; v < meshVertices.Count; v++) {
                    Vector3 local = toLocal.MultiplyPoint3x4(meshVertices[v]);
                    positions.Add(new Double3(local.x * scale.x, local.y * scale.y, local.z * scale.z));
                    normals.Add(meshHasNormals ? normalMatrix.MultiplyVector(meshNormals[v]).normalized : Vector3.up);
                    if (meshHasTangents) {
                        Vector4 t = meshTangents[v];
                        Vector3 direction = toLocal.MultiplyVector(t).normalized;
                        tangents.Add(new Vector4(direction.x, direction.y, direction.z, mirrored ? -t.w : t.w));
                    } else {
                        tangents.Add(new Vector4(1f, 0f, 0f, 1f));
                    }

                    uvs.Add(meshHasUvs ? meshUvs[v] : Vector2.zero);
                }

                int shellBase = shellClosed.Count;
                int[] shells = ShellsOf(mesh, meshVertices, shellClosed);
                Material[] shared = sourceRenderer.sharedMaterials;
                for (int s = 0; s < mesh.subMeshCount && s < shared.Length; s++) {
                    if (mesh.GetTopology(s) != MeshTopology.Triangles) {
                        continue;
                    }

                    int slot = materials.IndexOf(shared[s]);
                    mesh.GetTriangles(indices, s);
                    for (int k = 0; k < indices.Count; k += 3) {
                        int a = indices[k], b = indices[k + (mirrored ? 2 : 1)], c = indices[k + (mirrored ? 1 : 2)];
                        triangles.Add(baseVertex + a);
                        triangles.Add(baseVertex + b);
                        triangles.Add(baseVertex + c);
                        triangleMaterial.Add(slot);
                        triangleShell.Add(shellBase + shells[a]);
                        triangleBackward.Add(meshHasNormals && FacesAgainstNormals(positions, normals, baseVertex + a, baseVertex + b, baseVertex + c, scale));
                    }
                }
            }

            if (triangles.Count == 0) {
                return false;
            }

            int triangleCount = triangles.Count / 3;
            var triangleMin = new Double3[triangleCount];
            var triangleMax = new Double3[triangleCount];
            var min = new Double3(double.MaxValue, double.MaxValue, double.MaxValue);
            var max = new Double3(double.MinValue, double.MinValue, double.MinValue);
            for (int t = 0; t < triangleCount; t++) {
                Double3 a = positions[triangles[t * 3]], b = positions[triangles[t * 3 + 1]], c = positions[triangles[t * 3 + 2]];
                triangleMin[t] = new Double3(Math.Min(a.x, Math.Min(b.x, c.x)), Math.Min(a.y, Math.Min(b.y, c.y)), Math.Min(a.z, Math.Min(b.z, c.z)));
                triangleMax[t] = new Double3(Math.Max(a.x, Math.Max(b.x, c.x)), Math.Max(a.y, Math.Max(b.y, c.y)), Math.Max(a.z, Math.Max(b.z, c.z)));
                min = new Double3(Math.Min(min.x, triangleMin[t].x), Math.Min(min.y, triangleMin[t].y), Math.Min(min.z, triangleMin[t].z));
                max = new Double3(Math.Max(max.x, triangleMax[t].x), Math.Max(max.y, triangleMax[t].y), Math.Max(max.z, triangleMax[t].z));
            }

            int shellCount = shellClosed.Count;
            var perShell = new List<int>[shellCount];
            var shellMin = new Double3[shellCount];
            var shellMax = new Double3[shellCount];
            for (int s = 0; s < shellCount; s++) {
                perShell[s] = new List<int>();
                shellMin[s] = new Double3(double.MaxValue, double.MaxValue, double.MaxValue);
                shellMax[s] = new Double3(double.MinValue, double.MinValue, double.MinValue);
            }

            for (int t = 0; t < triangleCount; t++) {
                int s = triangleShell[t];
                perShell[s].Add(t);
                shellMin[s] = new Double3(Math.Min(shellMin[s].x, triangleMin[t].x), Math.Min(shellMin[s].y, triangleMin[t].y), Math.Min(shellMin[s].z, triangleMin[t].z));
                shellMax[s] = new Double3(Math.Max(shellMax[s].x, triangleMax[t].x), Math.Max(shellMax[s].y, triangleMax[t].y), Math.Max(shellMax[s].z, triangleMax[t].z));
            }

            var shellTriangles = new int[shellCount][];
            for (int s = 0; s < shellCount; s++) {
                shellTriangles[s] = perShell[s].ToArray();
            }

            source = new PropSource {
                positions = positions.ToArray(),
                normals = normals.ToArray(),
                tangents = tangents.ToArray(),
                uvs = uvs.ToArray(),
                triangles = triangles.ToArray(),
                triangleMaterial = triangleMaterial.ToArray(),
                triangleShell = triangleShell.ToArray(),
                shellClosed = shellClosed.ToArray(),
                shellTriangles = shellTriangles,
                shellMin = shellMin,
                shellMax = shellMax,
                triangleBackward = triangleBackward.ToArray(),
                triangleMin = triangleMin,
                triangleMax = triangleMax,
                materialCount = materials.Count,
                hasTangents = hasTangents,
                scale = scale,
                min = min,
                max = max
            };
            sourceTriangles = triangleCount;
            return true;
        }

        // One of the model's back faces: a triangle wound against its own vertex normals. Positions
        // are scaled and normals aren't, so a normal goes into scaled space divided by the scale.
        private static bool FacesAgainstNormals(List<Double3> positions, List<Vector3> normals, int a, int b, int c, Vector3 scale) {
            Double3 face = Double3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            Vector3 n = normals[a] + normals[b] + normals[c];
            return face.x * n.x / scale.x + face.y * n.y / scale.y + face.z * n.z / scale.z < 0;
        }

        // Shell = triangles connected through shared corners. UV seams and hard edges split
        // vertices, so corners are matched by position, not by index. A shell is closed when every
        // edge is shared by exactly two of its triangles.
        private static int[] ShellsOf(Mesh mesh, List<Vector3> vertices, List<bool> closed) {
            var welded = new int[vertices.Count];
            var lookup = new Dictionary<Vector3Int, int>(vertices.Count);
            for (int v = 0; v < vertices.Count; v++) {
                Vector3 p = vertices[v];
                var key = new Vector3Int(Mathf.RoundToInt(p.x * 1e5f), Mathf.RoundToInt(p.y * 1e5f), Mathf.RoundToInt(p.z * 1e5f));
                if (!lookup.TryGetValue(key, out int id)) {
                    id = lookup.Count;
                    lookup.Add(key, id);
                }

                welded[v] = id;
            }

            var parent = new int[lookup.Count];
            for (int i = 0; i < parent.Length; i++) {
                parent[i] = i;
            }

            int Find(int x) {
                while (parent[x] != x) {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }

                return x;
            }

            var indices = new List<int>();
            var edgeUses = new Dictionary<long, int>();
            for (int s = 0; s < mesh.subMeshCount; s++) {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) {
                    continue;
                }

                mesh.GetTriangles(indices, s);
                for (int k = 0; k < indices.Count; k += 3) {
                    int a = Find(welded[indices[k]]);
                    parent[Find(welded[indices[k + 1]])] = a;
                    parent[Find(welded[indices[k + 2]])] = a;
                    for (int e = 0; e < 3; e++) {
                        int from = welded[indices[k + e]], to = welded[indices[k + (e + 1) % 3]];
                        if (from != to) {
                            long key = ((long)Mathf.Min(from, to) << 32) | (uint)Mathf.Max(from, to);
                            edgeUses.TryGetValue(key, out int uses);
                            edgeUses[key] = uses + 1;
                        }
                    }
                }
            }

            var compact = new Dictionary<int, int>();
            var shells = new int[vertices.Count];
            int first = closed.Count;
            for (int v = 0; v < vertices.Count; v++) {
                int root = Find(welded[v]);
                if (!compact.TryGetValue(root, out int shell)) {
                    shell = compact.Count;
                    compact.Add(root, shell);
                    closed.Add(true);
                }

                shells[v] = shell;
            }

            foreach (KeyValuePair<long, int> edge in edgeUses) {
                if (edge.Value != 2) {
                    closed[first + compact[Find((int)(edge.Key >> 32))]] = false;
                }
            }

            return shells;
        }

        // Jittered grid over the bounds, keeping only seeds near the model's triangles. Every grid
        // cell consumes its random numbers, so the result only depends on the seed and the model.
        private List<Double3> GenerateSeeds(PropSource source) {
            var random = new System.Random(Seed);
            Double3 size = source.max - source.min;
            int nx = Math.Max(1, (int)Math.Round(size.x / chunkSize));
            int ny = Math.Max(1, (int)Math.Round(size.y / chunkSize));
            int nz = Math.Max(1, (int)Math.Round(size.z / chunkSize));
            var step = new Double3(size.x / nx, size.y / ny, size.z / nz);
            double keep = chunkSize * 0.5;

            var seeds = new List<Double3>();
            for (int z = 0; z < nz; z++) {
                for (int y = 0; y < ny; y++) {
                    for (int x = 0; x < nx; x++) {
                        double jx = (random.NextDouble() - 0.5) * Jitter;
                        double jy = (random.NextDouble() - 0.5) * Jitter;
                        double jz = (random.NextDouble() - 0.5) * Jitter;
                        var p = new Double3(source.min.x + (x + 0.5 + jx) * step.x, source.min.y + (y + 0.5 + jy) * step.y, source.min.z + (z + 0.5 + jz) * step.z);
                        if (NearSurface(source, p, keep * keep)) {
                            seeds.Add(p);
                        }
                    }
                }
            }

            if (seeds.Count == 0) {
                seeds.Add((source.min + source.max) * 0.5);
            }

            return seeds;
        }

        private static bool NearSurface(PropSource source, Double3 p, double rangeSq) {
            for (int t = 0; t < source.TriangleCount; t++) {
                Double3 low = source.triangleMin[t], high = source.triangleMax[t];
                double dx = Math.Max(0, Math.Max(low.x - p.x, p.x - high.x));
                double dy = Math.Max(0, Math.Max(low.y - p.y, p.y - high.y));
                double dz = Math.Max(0, Math.Max(low.z - p.z, p.z - high.z));
                if (dx * dx + dy * dy + dz * dz > rangeSq) {
                    continue;
                }

                Double3 a = source.positions[source.triangles[t * 3]];
                Double3 b = source.positions[source.triangles[t * 3 + 1]];
                Double3 c = source.positions[source.triangles[t * 3 + 2]];
                ConvexShape.ClosestOnTriangle(p, a, b, c, out double u, out double v, out double w);
                if ((p - (a * u + b * v + c * w)).SqrMagnitude <= rangeSq) {
                    return true;
                }
            }

            return false;
        }

        private static ConvexCell[] ComputeCells(PropSource source, List<Double3> seeds) {
            Double3 padding = (source.max - source.min) * 0.01 + new Double3(1e-3, 1e-3, 1e-3);
            return ConvexVoronoi3D.ComputeCells(seeds, source.min - padding, source.max + padding);
        }

        private Mesh CreateRenderMesh(PropChunk chunk, bool hasTangents) {
            var mesh = new Mesh { name = "VoronoiPropChunk" };
            if (chunk.vertices.Count > 65535) {
                mesh.indexFormat = IndexFormat.UInt32;
            }

            mesh.SetVertices(chunk.vertices);
            mesh.SetNormals(chunk.normals);
            mesh.SetUVs(0, chunk.uvs);
            if (hasTangents) {
                mesh.SetTangents(chunk.tangents);
            }

            mesh.subMeshCount = chunk.submeshes.Length;
            for (int s = 0; s < chunk.submeshes.Length; s++) {
                mesh.SetTriangles(chunk.submeshes[s], s, false);
            }

            mesh.RecalculateBounds();
            if (!hasTangents && NeedsTangents) {
                mesh.RecalculateTangents();
            }

            return mesh;
        }

        private static Mesh[] CreateColliderMeshes(PropChunk chunk) {
            var meshes = new Mesh[chunk.colliderVertices.Count];
            for (int k = 0; k < meshes.Length; k++) {
                meshes[k] = new Mesh { name = "VoronoiPropChunkCollider" };
                meshes[k].SetVertices(chunk.colliderVertices[k]);
                meshes[k].SetTriangles(chunk.colliderTriangles[k], 0);
            }

            return meshes;
        }

        private static bool Overlap((Double3 min, Double3 max) a, (Double3 min, Double3 max) b, double margin) {
            return a.min.x <= b.max.x + margin && b.min.x <= a.max.x + margin &&
                   a.min.y <= b.max.y + margin && b.min.y <= a.max.y + margin &&
                   a.min.z <= b.max.z + margin && b.min.z <= a.max.z + margin;
        }

        private static Mesh MeshOf(MeshRenderer meshRenderer) {
            return meshRenderer != null && meshRenderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
        }

        private Vector3 WorldScale() {
            Vector3 s = transform.lossyScale;
            return new Vector3(Mathf.Max(1e-4f, Mathf.Abs(s.x)), Mathf.Max(1e-4f, Mathf.Abs(s.y)), Mathf.Max(1e-4f, Mathf.Abs(s.z)));
        }

        private static Vector3 ToLocal(Double3 p, Vector3 scale) {
            return new Vector3((float)(p.x / scale.x), (float)(p.y / scale.y), (float)(p.z / scale.z));
        }
    }
}
