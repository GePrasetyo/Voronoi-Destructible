using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace VoronoiDestruction {
    // Many chunk meshes packed into one mesh, so attached chunks cost one renderer (one draw call
    // per material) instead of one renderer per chunk. Submesh i of the merged mesh holds submesh i
    // of every part, so parts must share one material layout. It is built once. Hiding a part later
    // rebuilds nothing: the part's indices are overwritten with 0, which makes its triangles
    // zero-area so the GPU skips them, and only that part's slice of the index buffer is uploaded.
    public sealed class MergedChunkMesh {
        private const MeshUpdateFlags PartialUpdate = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds;

        // [submesh][part]: where each part's triangles sit in the shared index buffer.
        private readonly RangeInt[][] ranges;
        private int[] zeros = new int[0];

        public Mesh Mesh { get; }

        // Each part is placed into the merged mesh's space by its matrix.
        public MergedChunkMesh(IReadOnlyList<Mesh> parts, IReadOnlyList<Matrix4x4> toMerged, string name) {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var tangents = new List<Vector4>();
            var uvs = new List<Vector2>();
            var extraUvs = new List<Vector3>();
            var partVertices = new List<Vector3>();
            var partNormals = new List<Vector3>();
            var partTangents = new List<Vector4>();
            var partUvs = new List<Vector2>();
            var partExtraUvs = new List<Vector3>();
            var partIndices = new List<int>();
            bool hasTangents = parts.Count > 0;
            // UV3 (e.g. smoothed outline normals) survives the merge when every part carries it.
            bool hasExtraUvs = parts.Count > 0;
            int submeshCount = 0;
            foreach (Mesh part in parts) {
                hasTangents &= part.HasVertexAttribute(VertexAttribute.Tangent);
                hasExtraUvs &= part.HasVertexAttribute(VertexAttribute.TexCoord3);
                submeshCount = Mathf.Max(submeshCount, part.subMeshCount);
            }

            var submeshIndices = new List<int>[submeshCount];
            ranges = new RangeInt[submeshCount][];
            for (int s = 0; s < submeshCount; s++) {
                submeshIndices[s] = new List<int>();
                ranges[s] = new RangeInt[parts.Count];
            }

            for (int i = 0; i < parts.Count; i++) {
                Mesh part = parts[i];
                Matrix4x4 toSpace = toMerged[i];
                Matrix4x4 normalMatrix = toSpace.inverse.transpose;
                int baseVertex = vertices.Count;

                part.GetVertices(partVertices);
                part.GetNormals(partNormals);
                part.GetUVs(0, partUvs);
                if (hasTangents) {
                    part.GetTangents(partTangents);
                }

                if (hasExtraUvs) {
                    part.GetUVs(3, partExtraUvs);
                }

                for (int v = 0; v < partVertices.Count; v++) {
                    vertices.Add(toSpace.MultiplyPoint3x4(partVertices[v]));
                    normals.Add(normalMatrix.MultiplyVector(partNormals[v]).normalized);
                    uvs.Add(partUvs[v]);
                    if (hasExtraUvs) {
                        extraUvs.Add(normalMatrix.MultiplyVector(partExtraUvs[v]));
                    }

                    if (hasTangents) {
                        Vector4 t = partTangents[v];
                        Vector3 direction = toSpace.MultiplyVector(t).normalized;
                        tangents.Add(new Vector4(direction.x, direction.y, direction.z, t.w));
                    }
                }

                for (int s = 0; s < submeshCount; s++) {
                    ranges[s][i] = Append(part, s, baseVertex, submeshIndices[s], partIndices);
                }
            }

            // One shared index buffer: every part's submesh 0 triangles first, then submesh 1, and so on.
            var indices = new List<int>();
            var descriptors = new SubMeshDescriptor[submeshCount];
            for (int s = 0; s < submeshCount; s++) {
                for (int i = 0; i < parts.Count; i++) {
                    ranges[s][i].start += indices.Count;
                }

                descriptors[s] = new SubMeshDescriptor(indices.Count, submeshIndices[s].Count);
                indices.AddRange(submeshIndices[s]);
            }

            Mesh = new Mesh { name = name };
            Mesh.SetVertices(vertices);
            Mesh.SetNormals(normals);
            Mesh.SetUVs(0, uvs);
            if (hasExtraUvs) {
                Mesh.SetUVs(3, extraUvs);
            }

            if (hasTangents) {
                Mesh.SetTangents(tangents);
            }

            Mesh.SetIndexBufferParams(indices.Count, IndexFormat.UInt32);
            Mesh.SetIndexBufferData(indices, 0, 0, indices.Count, MeshUpdateFlags.DontRecalculateBounds);
            Mesh.subMeshCount = submeshCount;
            for (int s = 0; s < submeshCount; s++) {
                Mesh.SetSubMesh(s, descriptors[s], MeshUpdateFlags.DontRecalculateBounds);
            }

            Mesh.RecalculateBounds();
        }

        public void Hide(int part) {
            foreach (RangeInt[] submeshRanges in ranges) {
                Clear(submeshRanges[part]);
            }
        }

        private void Clear(RangeInt range) {
            if (range.length == 0) {
                return;
            }

            if (zeros.Length < range.length) {
                zeros = new int[range.length];
            }

            Mesh.SetIndexBufferData(zeros, 0, range.start, range.length, PartialUpdate);
        }

        private static RangeInt Append(Mesh part, int submesh, int baseVertex, List<int> target, List<int> scratch) {
            var range = new RangeInt(target.Count, 0);
            if (submesh >= part.subMeshCount) {
                return range;
            }

            part.GetTriangles(scratch, submesh);
            foreach (int index in scratch) {
                target.Add(index + baseVertex);
            }

            range.length = scratch.Count;
            return range;
        }
    }
}
