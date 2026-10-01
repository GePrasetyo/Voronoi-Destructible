# Voronoi Destructible

Voronoi fracture for Unity, computed when the object loads. Walls, flat meshes (Quad, Plane) and convex solids (Cube, Sphere, Capsule, Cylinder) are split into chunks once, when the object starts. During play a hit creates no new geometry. It detaches the chunks that broke, then checks a support graph and drops every chunk that no longer has a path to an anchor. Loose groups fall as one rigid body.

- Same seed and same size give the same chunks every time, on every client.
- Chunk count follows world size (chunks per m² / m³), so a scaled object gets more chunks, not bigger ones.
- The fracture keeps the original material and UVs. Faces made by the fracture use a separate interior material.
- With Gizmos on, a selected object shows its fracture pattern in Edit mode, and the support graph shows in Play mode.

## Install

Open **Window > Package Manager**, click **+ > Install package from git URL...** and enter:

```
https://github.com/GePrasetyo/Voronoi-Destructible.git
```

Or add it to `Packages/manifest.json`:

```json
"com.majingari.voronoi-destructible": "https://github.com/GePrasetyo/Voronoi-Destructible.git"
```

To pin a release, add a tag at the end, for example `...Voronoi-Destructible.git#v0.1.0`.

Requires Unity 2022.3 or newer and the built-in Physics module. The core package needs nothing else. It works with the Built-in Render Pipeline, URP and HDRP.

## Quick start

1. Select one or more objects with a `MeshFilter` and pick **Tools > Voronoi Destruction > Make Selected Destructible**. Flat meshes get `VoronoiPanel` and everything else gets `VoronoiSolid`. You can also add a component by hand.
2. Choose anchors: the edges or ends that stay fixed (see below).
3. Optional: assign an **Interior Material** for the broken faces.
4. Enter Play mode. The object fractures on `Start`, and your code calls `ApplyDamage` to break it (see [Breaking things from code](#breaking-things-from-code)).

To try it with no code, import the **Demo Scenes** sample (below). It has a camera that shoots chunks when you click.

## Components

| Component | Use it for | How it fractures |
| --- | --- | --- |
| `VoronoiWall` | Walls whose size is only known at runtime, such as walls the player builds. No mesh needed. | 2D Voronoi on the wall face, with each cell extruded to the wall's thickness. Pivot is at the bottom center, and the front face looks toward -Z. |
| `VoronoiPanel` | Flat meshes: Unity Quad or Plane, glass panes, banners, floor slabs. | 2D Voronoi on the mesh's plane. Chunks can be flat or given a visual thickness. UVs come from a fit of the source mesh's UVs, so textures line up across the cracks. |
| `VoronoiSolid` | Convex solid meshes: Cube, Sphere, Capsule, Cylinder, or any convex mesh. | 3D Voronoi inside the volume. Surface faces keep the source normals and UVs, so a sphere stays smooth until it breaks. |

All three derive from `VoronoiFracture`. These settings are shared:

| Setting | Meaning |
| --- | --- |
| Jitter | 0 = seeds on a regular grid, 1 = each seed anywhere in its grid cell. |
| Seed | Seed for the random pattern. |
| Fracture On Start | Fracture in `Start`. Turn it off to call `Fracture()` yourself. |
| Chunk Health | Damage a chunk takes before it breaks off. |
| Debris Lifetime | Seconds before a single broken chunk is destroyed. |
| Island Lifetime | Seconds before a loose group of chunks is destroyed. 0 keeps it. |
| Draw Support Graph | Draw bonds and anchors as gizmos in Play mode. |

### Anchors

Anchored chunks hold the rest up. A chunk falls once it has no path through intact neighbours to an anchored chunk.

- `VoronoiWall` and `VoronoiPanel`: any of the plane's **Bottom / Left / Right / Top** edges. A new `VoronoiPanel` is anchored on all four edges, like a pane in a frame.
- `VoronoiSolid`: **Bottom** (lowest world Y, like a pillar on the ground) and/or **Top** (highest world Y, like something hanging). With no anchors, the first hit turns the rest of the object into one loose rigid body.

### Materials

Chunk meshes have two submeshes: `0` for the original surface and `1` for the faces made by the fracture. They render with the object's material plus the **Interior Material**. With no interior material, the surface material is used for both.

## Breaking things from code

Every chunk has a `FractureChunk` component that links back to its owner and its index. Raycast, then apply damage:

```csharp
using UnityEngine;
using VoronoiDestruction;

public class Gun : MonoBehaviour {
    public float radius = 0.25f;
    public float damage = 1f;
    public float impulse = 4f;

    public void Shoot(Ray ray) {
        if (!Physics.Raycast(ray, out RaycastHit hit, 100f)) {
            return;
        }

        if (hit.collider.TryGetComponent(out FractureChunk chunk) && chunk.Owner != null && chunk.Owner.IsAttached(chunk.Index)) {
            // directHit: the chunk that was hit takes full damage, even if its center is outside the radius.
            chunk.Owner.ApplyDamage(hit.point, ray.direction, radius, damage, impulse, chunk.Index);
        }
    }
}
```

Damage falls off linearly from `worldPoint` out to `radius`. For an explosion, call `ApplyDamage` with a larger radius and leave out `directHit`.

Other API:

| Member | Description |
| --- | --- |
| `VoronoiWall.Build(Vector2 size, float thickness)` | Sets the wall size and fractures it. Use this for player-built walls. |
| `VoronoiFracture.Fracture()` | Rebuilds the chunks from the current settings. Play mode only. |
| `VoronoiFracture.Reseed(int seed)` | Changes the seed and rebuilds. |
| `VoronoiFracture.IsAttached(int index)` | Whether a chunk is still part of the object. |
| `VoronoiFracture.ChunkCount` | Number of chunks. |
| `VoronoiFracture.Active` | Every enabled fracturable object. |

## Samples

In Package Manager, select **Voronoi Destructible** and import **Demo Scenes** from the **Samples** tab. It contains:

- `VoronoiDestructionDemo`: three player-sized walls, one of them hung between two pillars.
- `VoronoiPanelDemo`: a framed glass Quad, a hanging banner Plane and a thick floor slab.
- `VoronoiPrimitivesDemo`: a solid Cube, Sphere, Capsule and Cylinder, plus a flat Quad and Plane.
- `DestructionShooter`: left click fires a bullet, right click fires an explosive, **R** rebuilds with the same seed and **N** picks a new seed. It works with the Input System package or the legacy Input Manager.

The sample's materials use the Standard shader. In a URP or HDRP project, rebuild the scenes and materials for the active pipeline with **Tools > Voronoi Destruction > Create Demo Scene / Create Panel Demo Scene / Create Primitives Demo Scene**.

## Notes

- `VoronoiSolid` reads mesh vertices, so imported models need **Read/Write** turned on in their import settings. Unity's built-in primitives are already readable. `VoronoiPanel` also works without Read/Write, but then the texture is stretched over the panel instead of following the source UVs.
- A non-convex mesh given to `VoronoiSolid` is fractured as its convex shape.
- Every Voronoi cell is convex, so chunk colliders are convex `MeshCollider`s that match the chunk exactly.
- Chunks are put on the source object's layer. `VoronoiPanel` and `VoronoiSolid` turn off the source renderer and colliders after fracturing.

## License

[MIT](LICENSE)
