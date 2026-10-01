using UnityEngine;

namespace VoronoiDestruction {
    // Where the 2D fracture plane sits in the object's local space.
    // Cross(axisU, axisV) must equal -normal so chunk faces wind the right way.
    public struct FractureLayout {
        public Vector3 origin;
        public Vector3 axisU;
        public Vector3 axisV;
        public Vector3 normal;
        public Rect bounds;
        public float scaleU;
        public float scaleV;
        public float frontDepth;

        public Vector3 ToLocal(Vector2 p, float depth = 0f) => origin + axisU * p.x + axisV * p.y + normal * depth;

        public Vector2 ToPlane(Vector3 local) {
            Vector3 d = local - origin;
            return new Vector2(Vector3.Dot(d, axisU), Vector3.Dot(d, axisV));
        }

        public float WorldWidth => bounds.width * scaleU;
        public float WorldHeight => bounds.height * scaleV;

        public float WorldDistance(Vector2 a, Vector2 b) {
            float dx = (a.x - b.x) * scaleU;
            float dy = (a.y - b.y) * scaleV;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }
    }
}
