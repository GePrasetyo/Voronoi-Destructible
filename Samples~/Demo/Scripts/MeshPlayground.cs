using System.Collections.Generic;
using System.Text;
using UnityEngine;
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace VoronoiDestruction {
    // A hands-on look at what a mesh is: a vertex list (corner positions) and a triangle list
    // (3 vertex numbers per triangle). Click triangles in the Game view to edit those lists and
    // watch the mesh change. Switch the Scene view to Wireframe to see the triangles themselves.
    //   1 = Hide: the triangle becomes "0 0 0" (what the merged mesh does when a chunk breaks)
    //   2 = Delete: the triangle is removed from the list, so every triangle after it moves up
    //   3 = Lift vertex: the clicked triangle's nearest corner moves toward the camera
    //   R = reset
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider))]
    public class MeshPlayground : MonoBehaviour {
        private enum Mode {
            Hide,
            Delete,
            LiftVertex
        }

        [SerializeField, Min(1)] private int columns = 3;
        [SerializeField, Min(1)] private int rows = 2;
        [SerializeField] private Vector2 size = new Vector2(3f, 2f);
        [SerializeField] private float liftAmount = 0.3f;

        private readonly List<Vector3> vertices = new List<Vector3>();
        private readonly List<Vector2> uvs = new List<Vector2>();
        private readonly List<int> triangles = new List<int>();
        private Mesh mesh;
        private MeshCollider meshCollider;
        private Mode mode = Mode.Hide;
        private string lastAction = "";
        private Vector2 scroll;
        private GUIStyle textStyle;

        public int TriangleCount => triangles.Count / 3;

        private void Start() {
            meshCollider = GetComponent<MeshCollider>();
            mesh = new Mesh { name = "PlaygroundGrid" };
            GetComponent<MeshFilter>().sharedMesh = mesh;
            ResetMesh();
        }

        private void OnDestroy() {
            if (mesh != null) {
                Destroy(mesh);
            }
        }

        public void ResetMesh() {
            vertices.Clear();
            uvs.Clear();
            triangles.Clear();

            // Vertex list: a (columns + 1) x (rows + 1) grid of corners. UVs say where each
            // corner sits on the texture (0..1), so the texture is attached to the vertices.
            for (int y = 0; y <= rows; y++) {
                for (int x = 0; x <= columns; x++) {
                    vertices.Add(new Vector3((x / (float)columns - 0.5f) * size.x, (y / (float)rows - 0.5f) * size.y, 0f));
                    uvs.Add(new Vector2(x / (float)columns, y / (float)rows));
                }
            }

            // Triangle list: two triangles per grid cell, 3 vertex numbers each. Neighbouring
            // triangles reuse the same vertex numbers, which is how they stay connected.
            for (int y = 0; y < rows; y++) {
                for (int x = 0; x < columns; x++) {
                    int bottomLeft = y * (columns + 1) + x;
                    int bottomRight = bottomLeft + 1;
                    int topLeft = bottomLeft + columns + 1;
                    int topRight = topLeft + 1;
                    triangles.Add(bottomLeft);
                    triangles.Add(topLeft);
                    triangles.Add(topRight);
                    triangles.Add(bottomLeft);
                    triangles.Add(topRight);
                    triangles.Add(bottomRight);
                }
            }

            mesh.Clear();
            Apply($"Reset: {vertices.Count} vertices, {TriangleCount} triangles. Click a triangle.");
        }

        // Triangle t becomes "0 0 0": still in the list at the same place, but all three
        // corners are vertex 0, so it has no area and the GPU draws nothing for it.
        public void HideTriangle(int t) {
            int i = t * 3;
            string before = $"{triangles[i]} {triangles[i + 1]} {triangles[i + 2]}";
            triangles[i] = 0;
            triangles[i + 1] = 0;
            triangles[i + 2] = 0;
            Apply($"Hid triangle {t}: {before} -> 0 0 0. It keeps its place in the list, so no other triangle moved.");
        }

        // Removing 3 numbers from the middle of the list shifts everything after them.
        public void DeleteTriangle(int t) {
            triangles.RemoveRange(t * 3, 3);
            int count = TriangleCount;
            Apply(t < count
                ? $"Deleted triangle {t}. Every triangle after it moved up one place: old {t + 1}..{count} are now {t}..{count - 1}."
                : $"Deleted triangle {t}, the last one, so nothing else moved.");
        }

        // Moves one corner. Every triangle that uses this vertex number bends with it, and the
        // texture stretches because the vertex keeps its UV.
        public void LiftVertexNear(int t, Vector3 worldPoint) {
            int vertex = triangles[t * 3];
            float best = float.MaxValue;
            for (int k = 0; k < 3; k++) {
                int candidate = triangles[t * 3 + k];
                float distance = (transform.TransformPoint(vertices[candidate]) - worldPoint).sqrMagnitude;
                if (distance < best) {
                    best = distance;
                    vertex = candidate;
                }
            }

            vertices[vertex] += Vector3.back * liftAmount;
            int users = 0;
            for (int i = 0; i < triangles.Count; i += 3) {
                if (!IsHidden(i / 3) && (triangles[i] == vertex || triangles[i + 1] == vertex || triangles[i + 2] == vertex)) {
                    users++;
                }
            }

            Apply($"Lifted vertex {vertex} toward the camera. {users} triangles use vertex {vertex}, so all of them bent.");
        }

        public bool IsHidden(int t) {
            int i = t * 3;
            return triangles[i] == triangles[i + 1] && triangles[i + 1] == triangles[i + 2];
        }

        // Which visible triangle of our own list contains this point (object space).
        public int FindTriangle(Vector3 point) {
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int t = 0; t < TriangleCount; t++) {
                if (IsHidden(t)) {
                    continue;
                }

                Vector3 a = vertices[triangles[t * 3]], b = vertices[triangles[t * 3 + 1]], c = vertices[triangles[t * 3 + 2]];
                Vector3 normal = Vector3.Cross(b - a, c - a);
                if (normal.sqrMagnitude < 1e-12f) {
                    continue;
                }

                normal.Normalize();
                float height = Vector3.Dot(point - a, normal);
                Vector3 onPlane = point - normal * height;
                bool inside = Vector3.Dot(Vector3.Cross(b - a, onPlane - a), normal) >= -1e-4f &&
                              Vector3.Dot(Vector3.Cross(c - b, onPlane - b), normal) >= -1e-4f &&
                              Vector3.Dot(Vector3.Cross(a - c, onPlane - c), normal) >= -1e-4f;
                if (inside && Mathf.Abs(height) < bestDistance) {
                    best = t;
                    bestDistance = Mathf.Abs(height);
                }
            }

            return best;
        }

        // Hands the edited lists back to the mesh; Unity uploads them to the GPU.
        private void Apply(string action) {
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            // Re-cook the collider so clicks go through hidden or deleted triangles.
            bool anyVisible = false;
            for (int t = 0; t < TriangleCount && !anyVisible; t++) {
                anyVisible = !IsHidden(t);
            }

            meshCollider.sharedMesh = null;
            meshCollider.sharedMesh = anyVisible ? mesh : null;
            lastAction = action;
        }

        private void Update() {
            if (KeyPressed(KeyCode.Alpha1)) {
                mode = Mode.Hide;
            } else if (KeyPressed(KeyCode.Alpha2)) {
                mode = Mode.Delete;
            } else if (KeyPressed(KeyCode.Alpha3)) {
                mode = Mode.LiftVertex;
            } else if (KeyPressed(KeyCode.R)) {
                ResetMesh();
            }

            Camera cam = Camera.main;
            if (cam == null || !ReadClick(out Vector2 position)) {
                return;
            }

            Ray ray = cam.ScreenPointToRay(position);
            if (!meshCollider.Raycast(ray, out RaycastHit hit, 100f)) {
                return;
            }

            int t = FindTriangle(transform.InverseTransformPoint(hit.point));
            if (t < 0) {
                return;
            }

            switch (mode) {
                case Mode.Hide:
                    HideTriangle(t);
                    break;
                case Mode.Delete:
                    DeleteTriangle(t);
                    break;
                case Mode.LiftVertex:
                    LiftVertexNear(t, hit.point);
                    break;
            }
        }

        // Works with either the Input System package or the legacy Input Manager, whichever the project has enabled.
        private static bool KeyPressed(KeyCode key) {
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null) {
                return false;
            }

            switch (key) {
                case KeyCode.Alpha1: return keyboard.digit1Key.wasPressedThisFrame;
                case KeyCode.Alpha2: return keyboard.digit2Key.wasPressedThisFrame;
                case KeyCode.Alpha3: return keyboard.digit3Key.wasPressedThisFrame;
                case KeyCode.R: return keyboard.rKey.wasPressedThisFrame;
                default: return false;
            }
#elif ENABLE_LEGACY_INPUT_MANAGER
            return Input.GetKeyDown(key);
#else
            return false;
#endif
        }

        private static bool ReadClick(out Vector2 position) {
#if VORONOI_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            Mouse mouse = Mouse.current;
            position = mouse != null ? mouse.position.ReadValue() : default;
            return mouse != null && mouse.leftButton.wasPressedThisFrame;
#elif ENABLE_LEGACY_INPUT_MANAGER
            position = Input.mousePosition;
            return Input.GetMouseButtonDown(0);
#else
            position = default;
            return false;
#endif
        }

        private void OnGUI() {
            textStyle ??= new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true };

            const float width = 330f;
            GUILayout.BeginArea(new Rect(Screen.width - width - 10f, 10f, width, Screen.height - 20f), GUI.skin.box);
            string Selected(Mode m, string label) => mode == m ? $"<b>[{label}]</b>" : label;
            GUILayout.Label($"Click mode: {Selected(Mode.Hide, "1 Hide")}  {Selected(Mode.Delete, "2 Delete")}  {Selected(Mode.LiftVertex, "3 Lift vertex")}   R reset", textStyle);
            GUILayout.Label($"<color=#FAC775>{lastAction}</color>", textStyle);

            scroll = GUILayout.BeginScrollView(scroll);
            var text = new StringBuilder();
            text.Append($"<b>Triangle list</b> ({TriangleCount} triangles, 3 numbers each)\n");
            for (int t = 0; t < TriangleCount; t++) {
                int i = t * 3;
                string numbers = $"{triangles[i]} {triangles[i + 1]} {triangles[i + 2]}";
                text.Append(IsHidden(t) ? $"<color=#F0997B>t{t}:  {numbers}   hidden</color>\n" : $"t{t}:  {numbers}\n");
            }

            text.Append($"\n<b>Vertex list</b> ({vertices.Count} positions)\n");
            for (int v = 0; v < vertices.Count; v++) {
                Vector3 p = vertices[v];
                text.Append($"v{v}:  ({p.x:0.00}, {p.y:0.00}, {p.z:0.00})\n");
            }

            GUILayout.Label(text.ToString(), textStyle);
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

#if UNITY_EDITOR
        // Scene view: triangle edges plus vertex and triangle numbers, so you can match the
        // picture to the lists in the panel.
        private void OnDrawGizmos() {
            if (mesh == null) {
                return;
            }

            Gizmos.matrix = transform.localToWorldMatrix;
            Gizmos.color = new Color(1f, 1f, 1f, 0.8f);
            for (int t = 0; t < TriangleCount; t++) {
                if (IsHidden(t)) {
                    continue;
                }

                Vector3 a = vertices[triangles[t * 3]], b = vertices[triangles[t * 3 + 1]], c = vertices[triangles[t * 3 + 2]];
                Gizmos.DrawLine(a, b);
                Gizmos.DrawLine(b, c);
                Gizmos.DrawLine(c, a);
                UnityEditor.Handles.Label(transform.TransformPoint((a + b + c) / 3f), $"t{t}");
            }

            for (int v = 0; v < vertices.Count; v++) {
                UnityEditor.Handles.Label(transform.TransformPoint(vertices[v]), $"v{v}");
            }
        }
#endif
    }
}
