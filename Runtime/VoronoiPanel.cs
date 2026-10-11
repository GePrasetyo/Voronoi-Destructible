using UnityEngine;

namespace VoronoiDestruction {
    // Fractures a flat mesh (Unity Quad, Plane, or any planar mesh) in place.
    // Size comes from the mesh bounds and the object's scale, so a quad the player stretched
    // to any size works. The original material and UVs are kept: chunk UVs come from an affine
    // fit of the source mesh's UVs, so a texture stays continuous across the cracks.
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public class VoronoiPanel : PlanarFracture {
        [Header("Panel")]
        [Tooltip("0 = flat like the source mesh. Above 0 the chunks get side faces with the interior material.")]
        [SerializeField, Min(0f)] private float visualThickness = 0f;
        [Tooltip("Physics needs volume, so flat chunks get a thin convex collider.")]
        [SerializeField, Min(0.001f)] private float colliderThickness = 0.02f;
        [SerializeField] private bool doubleSided = true;
        [SerializeField, Min(0.01f)] private float massPerSquareMeter = 20f;
        [SerializeField] private Material interiorMaterial;

        protected override void HashPlanarInputs(ref Hash128 hash) {
            MeshFilter filter = GetComponent<MeshFilter>();
            HashMesh(ref hash, filter != null ? filter.sharedMesh : null);
            hash.Append(visualThickness);
            hash.Append(colliderThickness);
            hash.Append(doubleSided ? 1 : 0);
            hash.Append(massPerSquareMeter);
        }

        private Mesh cachedMesh;
        private Vector3 cachedCenter;
        private Vector3 cachedAxisU;
        private Vector3 cachedAxisV;
        private Vector3 cachedNormal;
        private Vector2 cachedExtents;
        private float cachedFlatness;
        private UvMap cachedUvMap;

        private MeshFilter meshFilter;
        private MeshRenderer meshRenderer;

        private void Reset() {
            // A pane in a frame is held on every edge.
            SetAnchors(true, true, true, true);
        }

        protected override void OnEnable() {
            meshFilter = GetComponent<MeshFilter>();
            meshRenderer = GetComponent<MeshRenderer>();
            base.OnEnable();
        }

        protected override bool TryGetLayout(out FractureLayout result) {
            result = default;
            Mesh mesh = meshFilter != null ? meshFilter.sharedMesh : GetComponent<MeshFilter>().sharedMesh;
            if (mesh == null) {
                return false;
            }

            if (mesh != cachedMesh) {
                AnalyzeMesh(mesh);
            }

            if (Application.isPlaying && cachedFlatness > 0.01f) {
                Debug.LogWarning($"[VoronoiPanel] {name}: '{mesh.name}' isn't flat; fracturing its bounding rectangle instead.", this);
            }

            result = new FractureLayout {
                origin = cachedCenter,
                axisU = cachedAxisU,
                axisV = cachedAxisV,
                normal = cachedNormal,
                bounds = new Rect(-cachedExtents.x, -cachedExtents.y, cachedExtents.x * 2f, cachedExtents.y * 2f),
                scaleU = transform.TransformVector(cachedAxisU).magnitude,
                scaleV = transform.TransformVector(cachedAxisV).magnitude,
                frontDepth = Mathf.Max(visualThickness, colliderThickness) * 0.5f
            };
            return cachedExtents.x > 1e-5f && cachedExtents.y > 1e-5f;
        }

        protected override void BuildChunkMeshes(Vector2[] polygon, Vector2 centroid, in FractureLayout plane, out Mesh render, out Mesh collider) {
            bool thick = visualThickness > 0f;
            render = ChunkMesh.Build(polygon, centroid, plane, visualThickness, thick, doubleSided || thick, cachedUvMap, NeedsTangents);
            if (visualThickness >= colliderThickness) {
                collider = ChunkMesh.WeldedCollider(render);
            } else {
                Mesh prism = ChunkMesh.Build(polygon, centroid, plane, colliderThickness, true, true, cachedUvMap, false);
                collider = ChunkMesh.WeldedCollider(prism);
                Destroy(prism);
            }
        }

        protected override float ChunkMass(float planeArea, in FractureLayout plane) {
            return planeArea * plane.scaleU * plane.scaleV * massPerSquareMeter;
        }

        protected override Material[] ChunkMaterials() {
            // Cached in OnEnable; a bake asks in the editor, where OnEnable hasn't run.
            Material surface = (meshRenderer != null ? meshRenderer : GetComponent<MeshRenderer>()).sharedMaterial;
            return new[] { surface, interiorMaterial != null ? interiorMaterial : surface };
        }

        protected override void OnFractured() => HideSourceMesh();

        // Finds the plane of a flat mesh: the thinnest bounds axis is the normal, the mesh's own
        // normals say which side is the front, and the other two axes become U and V.
        private void AnalyzeMesh(Mesh mesh) {
            Bounds bounds = mesh.bounds;
            Vector3 size = bounds.size;
            int axis = size.x <= size.y && size.x <= size.z ? 0 : (size.y <= size.z ? 1 : 2);

            Vector3 normal = AxisVector(axis);
            if (mesh.isReadable) {
                float sum = 0f;
                foreach (Vector3 n in mesh.normals) {
                    sum += n[axis];
                }

                if (sum < 0f) {
                    normal = -normal;
                }
            }

            Vector3 u = AxisVector(axis == 0 ? 2 : 0);
            Vector3 v = AxisVector(axis == 1 ? 2 : 1);
            if (Vector3.Dot(Vector3.Cross(u, v), normal) > 0f) {
                v = -v;
            }

            cachedMesh = mesh;
            cachedCenter = bounds.center;
            cachedAxisU = u;
            cachedAxisV = v;
            cachedNormal = normal;
            cachedExtents = new Vector2(Mathf.Abs(Vector3.Dot(bounds.extents, u)), Mathf.Abs(Vector3.Dot(bounds.extents, v)));
            cachedFlatness = size[axis] / Mathf.Max(1e-6f, Mathf.Min(cachedExtents.x, cachedExtents.y) * 2f);

            if (!mesh.isReadable || !FitUvMap(mesh, out cachedUvMap)) {
                // Fallback: stretch 0..1 over the rectangle.
                cachedUvMap = new UvMap {
                    origin = new Vector2(0.5f, 0.5f),
                    du = new Vector2(0.5f / Mathf.Max(1e-6f, cachedExtents.x), 0f),
                    dv = new Vector2(0f, 0.5f / Mathf.Max(1e-6f, cachedExtents.y))
                };
            }
        }

        // Least-squares fit of uv = origin + du * u + dv * v over every source vertex.
        private bool FitUvMap(Mesh mesh, out UvMap map) {
            map = default;
            Vector3[] vertices = mesh.vertices;
            Vector2[] uvs = mesh.uv;
            if (uvs.Length != vertices.Length || vertices.Length < 3) {
                return false;
            }

            double s0 = 0, su = 0, sv = 0, suu = 0, suv = 0, svv = 0;
            double x0 = 0, xu = 0, xv = 0, y0 = 0, yu = 0, yv = 0;
            for (int i = 0; i < vertices.Length; i++) {
                Vector3 d = vertices[i] - cachedCenter;
                double pu = Vector3.Dot(d, cachedAxisU);
                double pv = Vector3.Dot(d, cachedAxisV);
                s0 += 1;
                su += pu;
                sv += pv;
                suu += pu * pu;
                suv += pu * pv;
                svv += pv * pv;
                x0 += uvs[i].x;
                xu += pu * uvs[i].x;
                xv += pv * uvs[i].x;
                y0 += uvs[i].y;
                yu += pu * uvs[i].y;
                yv += pv * uvs[i].y;
            }

            double det = Det3(s0, su, sv, su, suu, suv, sv, suv, svv);
            if (System.Math.Abs(det) < 1e-12) {
                return false;
            }

            // Cramer's rule for the 3x3 normal equations, once for uv.x and once for uv.y.
            map.origin = new Vector2(
                (float)(Det3(x0, su, sv, xu, suu, suv, xv, suv, svv) / det),
                (float)(Det3(y0, su, sv, yu, suu, suv, yv, suv, svv) / det));
            map.du = new Vector2(
                (float)(Det3(s0, x0, sv, su, xu, suv, sv, xv, svv) / det),
                (float)(Det3(s0, y0, sv, su, yu, suv, sv, yv, svv) / det));
            map.dv = new Vector2(
                (float)(Det3(s0, su, x0, su, suu, xu, sv, suv, xv) / det),
                (float)(Det3(s0, su, y0, su, suu, yu, sv, suv, yv) / det));
            return true;
        }

        private static double Det3(double a, double b, double c, double d, double e, double f, double g, double h, double i) {
            return a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        }

        private static Vector3 AxisVector(int axis) {
            return axis == 0 ? Vector3.right : axis == 1 ? Vector3.up : Vector3.forward;
        }
    }
}
