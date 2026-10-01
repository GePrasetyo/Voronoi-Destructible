using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    // Affine texture mapping from plane (u, v) coordinates to mesh UVs.
    public struct UvMap {
        public Vector2 origin;
        public Vector2 du;
        public Vector2 dv;

        public Vector2 Map(Vector2 p) => origin + du * p.x + dv * p.y;

        public static UvMap Planar(float scale) => new UvMap { du = new Vector2(scale, 0f), dv = new Vector2(0f, scale) };
    }

    public static class ChunkMesh {
        public const int SurfaceSubmesh = 0;
        public const int InteriorSubmesh = 1;

        private const float OutlineEpsilon = 1e-4f;

        // Turns a convex, counter-clockwise polygon on the fracture plane into a chunk mesh,
        // with vertices relative to `pivot`. Thickness 0 gives a flat piece. With sides, side
        // faces on the plane's outline go to the surface submesh; the others are hidden inside
        // the intact object and only show once a neighbour breaks off, so they get the interior
        // (broken material) submesh.
        public static Mesh Build(Vector2[] polygon, Vector2 pivot, in FractureLayout layout, float thickness, bool sides, bool backFace, UvMap uvMap, bool computeTangents) {
            int count = polygon.Length;
            var vertices = new List<Vector3>(count * 6);
            var normals = new List<Vector3>(count * 6);
            var uvs = new List<Vector2>(count * 6);
            var surface = new List<int>(count * 12);
            var interior = new List<int>(count * 6);
            float front = thickness * 0.5f;
            float back = -front;

            int start = vertices.Count;
            for (int i = 0; i < count; i++) {
                vertices.Add(Position(layout, polygon[i], pivot, front));
                normals.Add(layout.normal);
                uvs.Add(uvMap.Map(polygon[i]));
            }

            for (int i = 1; i < count - 1; i++) {
                surface.Add(start);
                surface.Add(start + i + 1);
                surface.Add(start + i);
            }

            if (backFace) {
                start = vertices.Count;
                for (int i = 0; i < count; i++) {
                    vertices.Add(Position(layout, polygon[i], pivot, back));
                    normals.Add(-layout.normal);
                    uvs.Add(uvMap.Map(polygon[i]));
                }

                for (int i = 1; i < count - 1; i++) {
                    surface.Add(start);
                    surface.Add(start + i);
                    surface.Add(start + i + 1);
                }
            }

            if (sides && thickness > 0f) {
                float sideUvScale = uvMap.du.magnitude;
                for (int i = 0; i < count; i++) {
                    Vector2 a = polygon[i];
                    Vector2 b = polygon[(i + 1) % count];
                    Vector2 edge = b - a;
                    float length = edge.magnitude;
                    if (length < 1e-6f) {
                        continue;
                    }

                    Vector3 normal = (layout.axisU * edge.y - layout.axisV * edge.x) / length;

                    start = vertices.Count;
                    vertices.Add(Position(layout, a, pivot, front));
                    vertices.Add(Position(layout, b, pivot, front));
                    vertices.Add(Position(layout, b, pivot, back));
                    vertices.Add(Position(layout, a, pivot, back));
                    for (int k = 0; k < 4; k++) {
                        normals.Add(normal);
                    }

                    uvs.Add(new Vector2(0f, 0f));
                    uvs.Add(new Vector2(length * sideUvScale, 0f));
                    uvs.Add(new Vector2(length * sideUvScale, thickness * sideUvScale));
                    uvs.Add(new Vector2(0f, thickness * sideUvScale));

                    List<int> target = IsOnOutline(a, b, layout.bounds) ? surface : interior;
                    target.Add(start);
                    target.Add(start + 1);
                    target.Add(start + 2);
                    target.Add(start);
                    target.Add(start + 2);
                    target.Add(start + 3);
                }
            }

            var mesh = new Mesh { name = "VoronoiChunk" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(surface, SurfaceSubmesh);
            mesh.SetTriangles(interior, InteriorSubmesh);
            mesh.RecalculateBounds();
            if (computeTangents) {
                mesh.RecalculateTangents();
            }

            return mesh;
        }

        // Positions-only copy of a render mesh with duplicate corners merged. The render mesh
        // repeats every corner once per face (for flat normals and UVs); PhysX only needs the
        // unique points to build the convex hull, so cooking gets less input.
        public static Mesh WeldedCollider(Mesh render) {
            Vector3[] vertices = render.vertices;
            int[] triangles = render.triangles;
            var lookup = new Dictionary<Vector3Int, int>(vertices.Length);
            var positions = new List<Vector3>(vertices.Length / 3);
            var remap = new int[vertices.Length];

            for (int i = 0; i < vertices.Length; i++) {
                Vector3 v = vertices[i];
                var key = new Vector3Int(Mathf.RoundToInt(v.x * 1e5f), Mathf.RoundToInt(v.y * 1e5f), Mathf.RoundToInt(v.z * 1e5f));
                if (!lookup.TryGetValue(key, out int index)) {
                    index = positions.Count;
                    positions.Add(v);
                    lookup[key] = index;
                }

                remap[i] = index;
            }

            var welded = new List<int>(triangles.Length);
            for (int t = 0; t < triangles.Length; t += 3) {
                int a = remap[triangles[t]], b = remap[triangles[t + 1]], c = remap[triangles[t + 2]];
                if (a != b && b != c && a != c) {
                    welded.Add(a);
                    welded.Add(b);
                    welded.Add(c);
                }
            }

            var mesh = new Mesh { name = "VoronoiChunkCollider" };
            mesh.SetVertices(positions);
            mesh.SetTriangles(welded, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        public static Vector2 Centroid(Vector2[] polygon, out float area) {
            float twiceArea = 0f;
            float cx = 0f, cy = 0f;
            for (int i = 0; i < polygon.Length; i++) {
                Vector2 a = polygon[i];
                Vector2 b = polygon[(i + 1) % polygon.Length];
                float cross = a.x * b.y - b.x * a.y;
                twiceArea += cross;
                cx += (a.x + b.x) * cross;
                cy += (a.y + b.y) * cross;
            }

            area = Mathf.Abs(twiceArea) * 0.5f;
            if (Mathf.Abs(twiceArea) < 1e-8f) {
                return polygon.Length > 0 ? polygon[0] : Vector2.zero;
            }

            return new Vector2(cx, cy) / (3f * twiceArea);
        }

        public static bool IsOnOutline(Vector2 a, Vector2 b, Rect bounds) {
            return (Near(a.x, bounds.xMin) && Near(b.x, bounds.xMin)) ||
                   (Near(a.x, bounds.xMax) && Near(b.x, bounds.xMax)) ||
                   (Near(a.y, bounds.yMin) && Near(b.y, bounds.yMin)) ||
                   (Near(a.y, bounds.yMax) && Near(b.y, bounds.yMax));
        }

        private static Vector3 Position(in FractureLayout layout, Vector2 p, Vector2 pivot, float depth) {
            return layout.axisU * (p.x - pivot.x) + layout.axisV * (p.y - pivot.y) + layout.normal * depth;
        }

        private static bool Near(float value, float target) => Mathf.Abs(value - target) < OutlineEpsilon;
    }
}
