using System.Collections.Generic;
using UnityEngine;

namespace VoronoiDestruction {
    public static class SolidChunkMesh {
        // Turns a 3D Voronoi cell (scaled space) into a mesh in the object's local space, with
        // vertices relative to `pivot`. Faces on the original surface take the source mesh's
        // normals and UVs, so the intact object looks unchanged (a sphere stays smooth). Faces
        // created by the fracture are flat-shaded and go to the interior submesh.
        public static Mesh Build(ConvexCell cell, ConvexShape shape, Vector3 scale, Vector3 pivot, float interiorUvScale, bool computeTangents) {
            var vertices = new List<Vector3>(64);
            var normals = new List<Vector3>(64);
            var uvs = new List<Vector2>(64);
            var surface = new List<int>(96);
            var interior = new List<int>(96);

            foreach (CellFace face in cell.faces) {
                int count = face.points.Count;
                if (count < 3) {
                    continue;
                }

                // Normals go from scaled space to local space with the inverse transpose, i.e. times scale.
                Vector3 flatNormal = new Vector3((float)(face.normal.x * scale.x), (float)(face.normal.y * scale.y), (float)(face.normal.z * scale.z)).normalized;
                Double3 basisU = Double3.Cross(face.normal, System.Math.Abs(face.normal.y) < 0.9 ? new Double3(0, 1, 0) : new Double3(1, 0, 0)).Normalized;
                Double3 basisV = Double3.Cross(face.normal, basisU);

                int start = vertices.Count;
                foreach (Double3 p in face.points) {
                    var local = new Vector3((float)(p.x / scale.x), (float)(p.y / scale.y), (float)(p.z / scale.z));
                    vertices.Add(local - pivot);

                    Vector3 normal = flatNormal;
                    var uv = new Vector2((float)Double3.Dot(p, basisU), (float)Double3.Dot(p, basisV)) * interiorUvScale;
                    if (face.IsSurface) {
                        shape.SampleSurface(face.Group, p, out Vector3 sourceNormal, out Vector2 sourceUv, out bool hasNormal, out bool hasUv);
                        if (hasNormal) {
                            normal = sourceNormal;
                        }

                        if (hasUv) {
                            uv = sourceUv;
                        }
                    }

                    normals.Add(normal);
                    uvs.Add(uv);
                }

                // Clipping doesn't track winding, so orient each face from its outward normal
                // (Unity front faces: Cross(b - a, c - a) points at the viewer).
                Vector3 newell = Vector3.zero;
                for (int k = 0; k < count; k++) {
                    newell += Vector3.Cross(vertices[start + k], vertices[start + (k + 1) % count]);
                }

                bool reverse = Vector3.Dot(newell, flatNormal) < 0f;
                List<int> target = face.IsSurface ? surface : interior;
                for (int k = 1; k < count - 1; k++) {
                    target.Add(start);
                    target.Add(start + (reverse ? k + 1 : k));
                    target.Add(start + (reverse ? k : k + 1));
                }
            }

            var mesh = new Mesh { name = "VoronoiSolidChunk" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(surface, ChunkMesh.SurfaceSubmesh);
            mesh.SetTriangles(interior, ChunkMesh.InteriorSubmesh);
            mesh.RecalculateBounds();
            if (computeTangents) {
                mesh.RecalculateTangents();
            }

            return mesh;
        }
    }
}
