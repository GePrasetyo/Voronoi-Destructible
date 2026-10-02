using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace VoronoiDestruction.EditorTools {
    public static class VoronoiDemoSceneMenu {
        // Folder the demo scenes and materials go into. The sample can be imported anywhere
        // (Assets/Samples/<package>/<version>/...), so it's found from this script at each run.
        private static string root;

        [MenuItem("Tools/Voronoi Destruction/Create Demo Scene")]
        public static void CreateDemoScene() {
            if (!PrepareNewScene()) {
                return;
            }

            Material surface = GetOrCreateMaterial("WallSurface", new Color(0.80f, 0.78f, 0.74f), 0.2f);
            Material interior = GetOrCreateMaterial("WallInterior", new Color(0.52f, 0.44f, 0.38f), 0.05f);
            Material pillar = GetOrCreateMaterial("Pillar", new Color(0.40f, 0.42f, 0.46f), 0.2f);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            CreateGround();

            // Three walls of different sizes, like walls a player would build.
            CreateWall("Wall_5x3", new Vector3(0f, 0f, 0f), new Vector2(5f, 3f), 0.25f, 1234, true, false, false, surface, interior);
            CreateWall("Wall_2x2.5", new Vector3(-4.75f, 0f, 0.5f), new Vector2(2f, 2.5f), 0.2f, 99, true, false, false, surface, interior);

            // Hung between two pillars: anchored on its sides instead of the ground.
            CreateBlock("Pillar_L", new Vector3(3.0f, 1.75f, 0f), new Vector3(0.5f, 3.5f, 0.5f), pillar);
            CreateBlock("Pillar_R", new Vector3(6.5f, 1.75f, 0f), new Vector3(0.5f, 3.5f, 0.5f), pillar);
            CreateWall("Wall_BetweenPillars", new Vector3(4.75f, 1f, 0f), new Vector2(3f, 2f), 0.2f, 7, false, true, true, surface, interior);

            SetupCamera(new Vector3(0.5f, 2f, -9f), new Vector3(0.5f, 1.5f, 0f));
            string scenePath = $"{root}/Scenes/VoronoiDestructionDemo.unity";
            EditorSceneManager.SaveScene(scene, scenePath);
            Debug.Log($"[VoronoiDestruction] Demo scene saved to {scenePath}. Press Play, then click the walls.");
        }

        [MenuItem("Tools/Voronoi Destruction/Create Panel Demo Scene")]
        public static void CreatePanelDemoScene() {
            if (!PrepareNewScene()) {
                return;
            }

            Material glass = GetOrCreateMaterial("Glass", new Color(0.70f, 0.86f, 0.95f), 0.9f);
            Material banner = GetOrCreateMaterial("Banner", Color.white, 0.1f, GetOrCreateChecker());
            Material slab = GetOrCreateMaterial("WallSurface", new Color(0.80f, 0.78f, 0.74f), 0.2f);
            Material interior = GetOrCreateMaterial("WallInterior", new Color(0.52f, 0.44f, 0.38f), 0.05f);
            Material frame = GetOrCreateMaterial("Pillar", new Color(0.40f, 0.42f, 0.46f), 0.2f);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            CreateGround();

            // 1) Unity Quad as a glass pane, held by a frame on all four edges.
            CreatePanel(PrimitiveType.Quad, "Panel_GlassQuad", new Vector3(-3f, 1.12f, 0f), Quaternion.identity, new Vector3(2f, 2f, 1f),
                        glass, 12f, 3, true, true, true, true, 0f, null);
            CreateBlock("Frame_Top", new Vector3(-3f, 2.18f, 0f), new Vector3(2.24f, 0.12f, 0.12f), frame);
            CreateBlock("Frame_Bottom", new Vector3(-3f, 0.06f, 0f), new Vector3(2.24f, 0.12f, 0.12f), frame);
            CreateBlock("Frame_Left", new Vector3(-4.06f, 1.12f, 0f), new Vector3(0.12f, 2.24f, 0.12f), frame);
            CreateBlock("Frame_Right", new Vector3(-1.94f, 1.12f, 0f), new Vector3(0.12f, 2.24f, 0.12f), frame);

            // 2) Unity Plane stood up and hung from a beam: anchored on its top edge only.
            //    Non-uniform scale on purpose; the checker shows the UVs survive the fracture.
            CreatePanel(PrimitiveType.Plane, "Panel_HangingPlane", new Vector3(0.5f, 2.25f, 0f), Quaternion.Euler(-90f, 0f, 0f), new Vector3(0.2f, 1f, 0.25f),
                        banner, 5f, 11, false, false, false, true, 0f, null);
            CreateBlock("Beam", new Vector3(0.5f, 3.6f, 0f), new Vector3(2.6f, 0.2f, 0.3f), frame);
            CreateBlock("Post_L", new Vector3(-0.65f, 1.75f, 0f), new Vector3(0.15f, 3.5f, 0.15f), frame);
            CreateBlock("Post_R", new Vector3(1.65f, 1.75f, 0f), new Vector3(0.15f, 3.5f, 0.15f), frame);

            // 3) Unity Plane lying flat as a floor slab between two blocks, with some thickness.
            CreatePanel(PrimitiveType.Plane, "Panel_FloorSlab", new Vector3(3.75f, 1f, 0f), Quaternion.identity, new Vector3(0.25f, 1f, 0.15f),
                        slab, 5f, 21, false, true, true, false, 0.12f, interior);
            CreateBlock("Block_L", new Vector3(2.25f, 0.5f, 0f), new Vector3(0.5f, 1f, 1.5f), frame);
            CreateBlock("Block_R", new Vector3(5.25f, 0.5f, 0f), new Vector3(0.5f, 1f, 1.5f), frame);

            SetupCamera(new Vector3(0.5f, 4.2f, -7.5f), new Vector3(0.5f, 1.3f, 0f));
            string scenePath = $"{root}/Scenes/VoronoiPanelDemo.unity";
            EditorSceneManager.SaveScene(scene, scenePath);
            Debug.Log($"[VoronoiDestruction] Panel demo scene saved to {scenePath}. Press Play, then click the panels.");
        }

        [MenuItem("Tools/Voronoi Destruction/Create Primitives Demo Scene")]
        public static void CreatePrimitivesDemoScene() {
            if (!PrepareNewScene()) {
                return;
            }

            Material stone = GetOrCreateMaterial("WallSurface", new Color(0.80f, 0.78f, 0.74f), 0.2f);
            Material interior = GetOrCreateMaterial("WallInterior", new Color(0.52f, 0.44f, 0.38f), 0.05f);
            Material checker = GetOrCreateMaterial("Banner", Color.white, 0.1f, GetOrCreateChecker());
            Material blue = GetOrCreateMaterial("Blue", new Color(0.35f, 0.55f, 0.85f), 0.4f);
            Material glass = GetOrCreateMaterial("Glass", new Color(0.70f, 0.86f, 0.95f), 0.9f);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            CreateGround();

            // Solid primitives: 3D Voronoi cells inside the volume.
            CreateSolid(PrimitiveType.Cube, "Solid_Cube", new Vector3(-4.5f, 0.75f, 0f), Quaternion.identity, Vector3.one * 1.5f, stone, interior, 1, true);
            CreateSolid(PrimitiveType.Sphere, "Solid_Sphere", new Vector3(-1.5f, 0.75f, 0f), Quaternion.identity, Vector3.one * 1.5f, checker, interior, 2, false);
            CreateSolid(PrimitiveType.Capsule, "Solid_Capsule", new Vector3(1.5f, 1f, 0f), Quaternion.identity, Vector3.one, blue, interior, 3, false);
            CreateSolid(PrimitiveType.Cylinder, "Solid_Cylinder", new Vector3(4.5f, 1.25f, 0f), Quaternion.identity, new Vector3(1f, 1.25f, 1f), stone, interior, 4, true);

            // Flat primitives: 2D Voronoi on the surface.
            CreatePanel(PrimitiveType.Quad, "Panel_Quad", new Vector3(-2f, 1.25f, 3f), Quaternion.identity, new Vector3(2.5f, 2.5f, 1f),
                        glass, 6f, 5, true, false, false, false, 0f, null);
            CreatePanel(PrimitiveType.Plane, "Panel_Plane", new Vector3(2f, 1.25f, 3f), Quaternion.Euler(-90f, 0f, 0f), new Vector3(0.25f, 1f, 0.25f),
                        checker, 6f, 6, true, false, false, false, 0f, null);

            SetupCamera(new Vector3(0f, 3.5f, -9f), new Vector3(0f, 1.2f, 0f));
            string scenePath = $"{root}/Scenes/VoronoiPrimitivesDemo.unity";
            EditorSceneManager.SaveScene(scene, scenePath);
            Debug.Log($"[VoronoiDestruction] Primitives demo scene saved to {scenePath}. Press Play, then click the shapes.");
        }

        [MenuItem("Tools/Voronoi Destruction/Create Mesh Playground Scene")]
        public static void CreateMeshPlaygroundScene() {
            if (!PrepareNewScene()) {
                return;
            }

            Material checker = GetOrCreateMaterial("Banner", Color.white, 0.1f, GetOrCreateChecker());
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var go = new GameObject("MeshPlayground");
            go.AddComponent<MeshPlayground>();
            go.GetComponent<MeshRenderer>().sharedMaterial = checker;

            Camera camera = Camera.main;
            if (camera != null) {
                camera.transform.position = new Vector3(0.6f, 0f, -4.2f);
                camera.transform.rotation = Quaternion.identity;
            }

            string scenePath = $"{root}/Scenes/MeshPlayground.unity";
            EditorSceneManager.SaveScene(scene, scenePath);
            Debug.Log($"[VoronoiDestruction] Mesh playground saved to {scenePath}. Press Play and click the triangles.");
        }

        private static bool PrepareNewScene() {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) {
                return false;
            }

            root = FindSampleRoot();
            EnsureFolder(root, "Scenes");
            EnsureFolder(root, "Materials");
            return true;
        }

        // This script sits in <root>/Editor.
        private static string FindSampleRoot() {
            foreach (string guid in AssetDatabase.FindAssets($"{nameof(VoronoiDemoSceneMenu)} t:Script")) {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (Path.GetFileNameWithoutExtension(path) == nameof(VoronoiDemoSceneMenu)) {
                    return Path.GetDirectoryName(Path.GetDirectoryName(path)).Replace('\\', '/');
                }
            }

            EnsureFolder("Assets", "VoronoiDestruction");
            return "Assets/VoronoiDestruction";
        }

        private static void CreateGround() {
            GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "Ground";
            floor.transform.localScale = new Vector3(4f, 1f, 4f);
            floor.GetComponent<Renderer>().sharedMaterial = GetOrCreateMaterial("Ground", new Color(0.30f, 0.32f, 0.35f), 0.1f);
        }

        private static void SetupCamera(Vector3 position, Vector3 lookAt) {
            Camera camera = Camera.main;
            if (camera == null) {
                return;
            }

            camera.transform.position = position;
            camera.transform.LookAt(lookAt);
            camera.gameObject.AddComponent<DestructionShooter>();
        }

        private static void CreateWall(string name, Vector3 position, Vector2 size, float thickness, int seed,
                                       bool anchorBottom, bool anchorLeft, bool anchorRight, Material surface, Material interior) {
            var go = new GameObject(name);
            go.transform.position = position;
            var wall = go.AddComponent<VoronoiWall>();

            var serialized = new SerializedObject(wall);
            serialized.FindProperty("size").vector2Value = size;
            serialized.FindProperty("thickness").floatValue = thickness;
            serialized.FindProperty("seed").intValue = seed;
            serialized.FindProperty("anchorBottom").boolValue = anchorBottom;
            serialized.FindProperty("anchorLeft").boolValue = anchorLeft;
            serialized.FindProperty("anchorRight").boolValue = anchorRight;
            serialized.FindProperty("anchorTop").boolValue = false;
            serialized.FindProperty("surfaceMaterial").objectReferenceValue = surface;
            serialized.FindProperty("interiorMaterial").objectReferenceValue = interior;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void CreatePanel(PrimitiveType type, string name, Vector3 position, Quaternion rotation, Vector3 scale, Material material,
                                        float chunksPerSquareMeter, int seed, bool anchorBottom, bool anchorLeft, bool anchorRight, bool anchorTop,
                                        float visualThickness, Material interior) {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.transform.SetPositionAndRotation(position, rotation);
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = material;
            var panel = go.AddComponent<VoronoiPanel>();

            var serialized = new SerializedObject(panel);
            serialized.FindProperty("chunksPerSquareMeter").floatValue = chunksPerSquareMeter;
            serialized.FindProperty("seed").intValue = seed;
            serialized.FindProperty("anchorBottom").boolValue = anchorBottom;
            serialized.FindProperty("anchorLeft").boolValue = anchorLeft;
            serialized.FindProperty("anchorRight").boolValue = anchorRight;
            serialized.FindProperty("anchorTop").boolValue = anchorTop;
            serialized.FindProperty("visualThickness").floatValue = visualThickness;
            serialized.FindProperty("interiorMaterial").objectReferenceValue = interior;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void CreateSolid(PrimitiveType type, string name, Vector3 position, Quaternion rotation, Vector3 scale,
                                        Material material, Material interior, int seed, bool anchorBottom) {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.transform.SetPositionAndRotation(position, rotation);
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = material;
            var solid = go.AddComponent<VoronoiSolid>();

            var serialized = new SerializedObject(solid);
            serialized.FindProperty("seed").intValue = seed;
            serialized.FindProperty("anchorBottom").boolValue = anchorBottom;
            serialized.FindProperty("interiorMaterial").objectReferenceValue = interior;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void CreateBlock(string name, Vector3 position, Vector3 scale, Material material) {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.position = position;
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = material;
        }

        private static Material GetOrCreateMaterial(string name, Color color, float smoothness, Texture texture = null) {
            string path = $"{root}/Materials/{name}.mat";
            Shader shader = LitShader();

            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material != null && material.shader == shader) {
                return material;
            }

            bool isNew = material == null;
            if (isNew) {
                material = new Material(shader);
            } else {
                material.shader = shader;
            }

            material.color = color;
            if (material.HasProperty("_BaseColor")) {
                material.SetColor("_BaseColor", color);
            }

            if (material.HasProperty("_Smoothness")) {
                material.SetFloat("_Smoothness", smoothness);
            }

            if (material.HasProperty("_Glossiness")) {
                material.SetFloat("_Glossiness", smoothness);
            }

            if (texture != null) {
                material.mainTexture = texture;
            }

            if (isNew) {
                AssetDatabase.CreateAsset(material, path);
            } else {
                EditorUtility.SetDirty(material);
                AssetDatabase.SaveAssetIfDirty(material);
            }

            return material;
        }

        // Checker with a blue band along the top edge, so both continuity and orientation are visible.
        private static Texture2D GetOrCreateChecker() {
            string path = $"{root}/Materials/Checker.png";
            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null) {
                return existing;
            }

            const int size = 256;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var orange = new Color(0.93f, 0.55f, 0.20f);
            var cream = new Color(0.98f, 0.95f, 0.88f);
            var blue = new Color(0.20f, 0.45f, 0.85f);
            for (int y = 0; y < size; y++) {
                for (int x = 0; x < size; x++) {
                    bool odd = ((x / 32) + (y / 32)) % 2 == 1;
                    texture.SetPixel(x, y, y >= size - 24 ? blue : odd ? orange : cream);
                }
            }

            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // A render pipeline package can be installed without being the active pipeline, so pick by what's active.
        private static Shader LitShader() {
            if (GraphicsSettings.currentRenderPipeline != null) {
                foreach (string name in new[] { "Universal Render Pipeline/Lit", "HDRP/Lit" }) {
                    Shader shader = Shader.Find(name);
                    if (shader != null) {
                        return shader;
                    }
                }
            }

            return Shader.Find("Standard");
        }

        private static void EnsureFolder(string parent, string child) {
            if (!AssetDatabase.IsValidFolder($"{parent}/{child}")) {
                AssetDatabase.CreateFolder(parent, child);
            }
        }
    }
}
