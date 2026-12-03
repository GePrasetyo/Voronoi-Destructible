# Voronoi Destructible

Voronoi fracture for Unity, computed when the object loads. Walls, flat meshes (Quad, Plane), convex solids (Cube, Sphere, Capsule, Cylinder) and imported models are split into chunks once, when the object starts. During play a hit creates no new geometry. It detaches the chunks that broke, then checks a support graph and drops every chunk that no longer has a path to an anchor. Loose groups fall as one rigid body.

- Same seed and same size give the same chunks every time, on every client.
- Chunk count follows world size (chunks per m² / m³), so a scaled object gets more chunks, not bigger ones.
- The fracture keeps the original material and UVs. Faces made by the fracture use a separate interior material.
- Attached chunks are drawn as one merged mesh per object, so an intact object costs one draw call per material however many chunks it has.
- With Gizmos on, a selected object shows its fracture pattern in Edit mode, and the support graph shows in Play mode.
- The fracture runs in the background: the cut, the chunk meshes and the collider cooking on worker threads (Burst), the chunk objects a few per frame. Or bake it in the editor, and the object does no fracture work at load at all.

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

1. Select one or more objects and pick **Tools > Voronoi Destruction > Make Selected Destructible**. Flat meshes get `VoronoiPanel`, Unity's built-in solids get `VoronoiSolid`, and imported models (or objects whose meshes sit on children) get `VoronoiProp`. You can also add a component by hand.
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
| `VoronoiProp` | Imported models: barrels, crates, barricades, plants. Any shape, any number of child renderers and materials, with or without a `LODGroup`. | 3D Voronoi cells cut out of the model's own triangles. See [Imported models](#imported-models). |

All of them derive from `VoronoiFracture`. These settings are shared:

| Setting | Meaning |
| --- | --- |
| Jitter | 0 = seeds on a regular grid, 1 = each seed anywhere in its grid cell. |
| Seed | Seed for the random pattern. |
| Fracture On Start | Fracture in `Start`. Turn it off to call `Fracture()` yourself. |
| Chunk Health | Damage a chunk takes before it breaks off. |
| Debris Lifetime | Seconds before a single broken chunk leaves (see `PieceLeaving`). |
| Island Lifetime | Seconds before a loose group of chunks leaves. 0 keeps it. |
| Keep Biggest Group | With no anchored chunk (a loose object), the biggest connected group stays as the object and only smaller groups fall. Off: with nothing anchored, every group falls. |
| Merge Attached Chunks | Draw all attached chunks as one mesh. Off = one renderer per chunk. |
| Draw Support Graph | Draw bonds and anchors as gizmos in Play mode. |

### Anchors

Anchored chunks hold the rest up. A chunk falls once it has no path through intact neighbours to an anchored chunk.

- `VoronoiWall` and `VoronoiPanel`: any of the plane's **Bottom / Left / Right / Top** edges. A new `VoronoiPanel` is anchored on all four edges, like a pane in a frame.
- `VoronoiSolid` and `VoronoiProp`: **Bottom** (lowest world Y, like a pillar on the ground) and/or **Top** (highest world Y, like something hanging). With no anchors, the first hit turns the rest of the object into one loose rigid body.

### Materials

`VoronoiWall`, `VoronoiPanel` and `VoronoiSolid` chunk meshes have two submeshes: `0` for the original surface and `1` for the faces made by the fracture. They render with the object's material plus the **Interior Material**. With no interior material, the surface material is used for both.

`VoronoiProp` chunks have one submesh per distinct material of the model, in renderer order, then the interior submesh last. With no interior material, the model's first material is used for it.

**Loose Surface Material** (Rendering, every shape): what a chunk's original surface becomes once it breaks off, as a loose chunk or in an island that falls. The faces made by the fracture keep the interior material, and the chunks still attached keep the object's own look. Use it when the standing object is drawn as something it can't be in pieces: a see-through stand-in for a real wall (mixed reality), a cut-out, a decal sheet. Empty: a loose piece keeps the object's surface. `Restore()` makes the chunks again with the object's own materials.

### Imported models

`VoronoiProp` lays seeds on a grid of **Chunk Size** meters and keeps only those near the model, so empty space (a window, the air around a cactus) gets no chunks. Each cell then cuts the model's triangles, so the intact object looks exactly like the source.

| Setting | Meaning |
| --- | --- |
| Chunk Size | Rough chunk size in meters. |
| Density | kg per m³, for chunk mass. |
| Renderers | Renderers to fracture. Empty = every active `MeshRenderer` under the object, LOD 0 only when there's a `LODGroup`. Leave effects (smoke cards, particles) out of the list and they stay as they are. |
| Bond Distance | Chunks this close across a crack hold each other up, so parts that only touch (a plank on a post) stay connected. |
| Max Colliders Per Chunk | Each separate part inside a chunk gets its own convex collider, up to this many; past that the chunk gets one hull. |

The cut faces depend on how the model is built. Every connected part of a mesh is checked on its own:

- **Watertight parts** (every edge shared by two triangles) get exact cut faces in the interior material, holes included, however big the part is next to the chunks: a cut that runs on past a chunk is closed along the chunk's own faces, and a chunk from deep inside a part is solid all round.
- **Open parts** (single-sided walls, faces left out where nobody looks) have no inside to fill, and any guess would poke through the surface. They are drawn as a thin sheet whose back side uses the interior material, so a broken barrel reads as a thin-walled drum.

When the object fractures, the source renderers, the other LOD levels, the `LODGroup` and the source's non-trigger colliders are turned off.

## Load cost: background and baked

A fracture costs nothing in the frame it starts. By default (**Fracture In Background** on) `VoronoiSolid` computes its cut and its chunk meshes in Burst jobs on worker threads, every chunk collider is cooked on worker threads, and the chunk objects are then made a few per frame. All fractures under way share one main-thread budget per frame, `VoronoiFracture.FrameBudgetMilliseconds` (2 ms by default), so a level full of breakables loads without a hitch. Raise it while a loading screen is up, when the frame has room. The budget is a cap: the steps that can't be split (reading the shape and scheduling its jobs, the chunk meshes from the jobs' data, the finish) run only while their last measured cost still fits, so a frame goes over by at most one such step; one bigger than the whole budget runs alone in its frame.

The chunk objects are made inactive and go live together when the fracture finishes: until then no raycast meets them and they aren't part of the object's rigidbody. Fracturing again or destroying the object cancels a fracture under way without waiting for its jobs; disabling it doesn't cancel it. A fracture that throws is logged and abandoned, and the others go on.

`FractureAsync()` starts a fracture and returns a `FractureOperation`: yield it in a coroutine, poll `IsDone`, or listen to `Completed`. `Fracture()` does the same work and finishes it at once.

```csharp
IEnumerator BuildWall(VoronoiWall wall) {
    FractureOperation operation = wall.FractureAsync();
    yield return operation;          // chunks are ready here
}
```

The other shapes (`VoronoiWall`, `VoronoiPanel`, `VoronoiProp`) compute their chunks on the main thread when they start, then cook their colliders and make their chunk objects in the background the same way.

### Bakes

For objects whose shape is known ahead, the chunks can be computed in the editor and saved: select the object (or open its prefab) and press **Bake Chunks** in its Inspector, or use **Tools > Voronoi Destruction > Bake Selected Fractures**. The bake is one `FractureBake` asset, next to the prefab or scene, holding every chunk's meshes, pivot, mass and anchoring and the bonds between chunks. At load the object uses it instead of computing its cut, and only cooks colliders and makes chunk objects. Every object using the same bake shares its meshes: each is cooked once, by the first object to need it, and the others wait for it.

A bake is used only while it still matches the object (`VoronoiFracture.BakeKey()`: the shape, its settings, its seed and its world scale). Change any of them and the Inspector says the bake is out of date; the object then fractures at runtime as usual until it is baked again. So a bake can never give the wrong chunks, and objects made at runtime (a wall sized from a room scan) still fracture.

**Bake In Build** on a prefab's fracture makes the player build bake it (if its bake is missing or out of date) before building. Content built separately, such as Addressables, needs its bakes current before that build: run **Tools > Voronoi Destruction > Bake Fractures Marked Bake In Build** first. A `VoronoiProp` bake keeps every collider of each chunk (one per separate part in it). For an anchored object the key also holds which way is up, to 0.1 per axis (a few degrees), since anchoring goes by world height: one that settled on the ground, or whose pose came over the network, still uses its bake.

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
| `VoronoiFracture.Fracture()` | Rebuilds the chunks from the current settings, now. Play mode only. |
| `VoronoiFracture.FractureAsync()` | Rebuilds the chunks in the background and returns a `FractureOperation` (`IsDone`, `Completed`, `Complete()`, yieldable). Play mode only. |
| `VoronoiFracture.IsFracturing` | A background fracture is under way. |
| `VoronoiFracture.FrameBudgetMilliseconds` | Main-thread time per frame that background fractures share (a cap: see Load cost). |
| `VoronoiFracture.Bake` / `BakeInBuild` / `HasCurrentBake` / `BakeKey()` | The object's bake, whether the build bakes it, and whether the bake still matches its settings. |
| `VoronoiFracture.Reseed(int seed)` | Changes the seed and rebuilds. |
| `VoronoiFracture.Restore()` | Makes the object whole again, as if it had never broken: the pieces that broke off and are still around go, its own mesh and colliders stand in (whole and solid) until the chunks are made again as its first fracture made them (same seed and bake, so every peer restoring it gets the same chunks), in the background or at once as the fracture is set to. Returns the `FractureOperation`. Play mode only. |
| `VoronoiFracture.HasBroken` | A chunk has broken off since the last fracture. |
| `VoronoiFracture.IsAttached(int index)` | Whether a chunk is still part of the object. |
| `VoronoiFracture.ChunkCount` | Number of chunks. |
| `VoronoiFracture.ChunkBounds(int index)` | The box a chunk's mesh fills where it sits while it is part of the object, in the object's own space, also once it has broken off (where it left a hole). |
| `VoronoiFracture.UseMergedMesh` | Draw attached chunks as one merged mesh, or one renderer each. Can be changed at runtime. |
| `VoronoiFracture.Active` | Every enabled fracturable object. |
| `VoronoiFracture.Fractured` | Raised when `Fracture()` (or `Reseed`) has built the chunks: the object's renderers and colliders were replaced. |
| `VoronoiFracture.Split` | Raised when the chunk colliders take over from the object's own colliders. |
| `VoronoiFracture.ChunksBroke` | Raised when `ApplyDamage` has broken chunks off (after any group that lost its support fell): what `IsAttached` says changed. |
| `VoronoiFracture.PieceLeaving` | Static. Raised as a broken piece (a loose chunk or a fallen island) leaves, right before it is destroyed: its lifetime ran out, `MaxLiveDebris` pushed it out, or `Restore()` cleared it. The `LeavingPiece` still looks as it did: `GetRenderers` lists what draws it, and `TakeMesh` keeps a renderer's mesh alive past the piece, so a handler can draw it on (a dissolve). `TakeMesh` returns true when the mesh was made at runtime (the handler now owns it and destroys it when done), false when a bake owns it. Not raised when a scene unloads with its pieces. |

## Samples

In Package Manager, select **Voronoi Destructible** and import **Demo Scenes** from the **Samples** tab. It contains:

- `VoronoiDestructionDemo`: three player-sized walls, one of them hung between two pillars.
- `VoronoiPanelDemo`: a framed glass Quad, a hanging banner Plane and a thick floor slab.
- `VoronoiPrimitivesDemo`: a solid Cube, Sphere, Capsule and Cylinder, plus a flat Quad and Plane.
- `MeshPlayground`: a small grid mesh whose vertex and triangle lists you edit by clicking. **1** hides a triangle (what the merged mesh does when a chunk breaks off), **2** deletes it, **3** lifts a vertex, **R** resets.
- `DestructionShooter`: left click fires a bullet, right click fires an explosive, **R** rebuilds with the same seed, **N** picks a new seed and **M** switches merged rendering on and off, with draw call counts on screen. It works with the Input System package or the legacy Input Manager.

The sample's materials use the Standard shader. In a URP or HDRP project, rebuild the scenes and materials for the active pipeline with **Tools > Voronoi Destruction > Create Demo Scene / Create Panel Demo Scene / Create Primitives Demo Scene / Create Mesh Playground Scene**.

## Notes

- `VoronoiSolid` and `VoronoiProp` read mesh vertices, so imported models need **Read/Write** turned on in their import settings. Unity's built-in primitives are already readable. `VoronoiPanel` also works without Read/Write, but then the texture is stretched over the panel instead of following the source UVs.
- A non-convex mesh given to `VoronoiSolid` is fractured as its convex shape. Use `VoronoiProp` for those.
- Every Voronoi cell is convex, so `VoronoiWall`, `VoronoiPanel` and `VoronoiSolid` chunk colliders are convex `MeshCollider`s that match the chunk exactly. `VoronoiProp` chunks get one convex collider per part they hold.
- Background fracture (`VoronoiSolid`) gives every client the same chunks: the jobs use strict floating point, and ties are broken by index. A pillar of 225 chunks takes about 1-3 ms of main-thread time per frame for a second or two on a desktop; `VoronoiProp` still cuts on the main thread when it starts (about 10-50 ms for a few thousand triangles).
- Chunks are put on the source object's layer. `VoronoiPanel`, `VoronoiSolid` and `VoronoiProp` turn off the source renderers and colliders after fracturing.

## Developing the package

To work on the package from a Unity project, clone this repository next to the project and reference it as a local package in the project's `Packages/manifest.json`:

```json
"com.majingari.voronoi-destructible": "file:../../Voronoi-Destructible"
```

The path is relative to the project's `Packages` folder. A local package is editable in place, so changes made from Unity land straight in this repository, ready to commit.

`Samples~` is hidden from Unity. To work on the samples, import them from Package Manager (they go to `Assets/Samples/Voronoi Destructible/<version>/Demo Scenes`), edit them there, then copy the changes back into `Samples~/Demo` before committing. The imported copies keep the same GUIDs, so scenes keep their references.

## License

[MIT](LICENSE)
