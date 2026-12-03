# Changelog

All notable changes to this package are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/), and this project uses [Semantic Versioning](https://semver.org/).

## [0.10.0] - 2026-12-03
### Added
- `VoronoiFracture.ChunkBounds(int index)`: the box a chunk's mesh fills where it sits while it is part of the object, in the object's own space, also once it has broken off. Where a broken chunk left a hole in a wall, for example, can be read from it.
- `VoronoiFracture.ChunksBroke`: raised when `ApplyDamage` has broken chunks off (after any group that lost its support fell), so whoever keeps something derived from which chunks are attached knows when to read it again.

## [0.9.0] - 2026-11-18
### Added
- `VoronoiFracture.ShaderUserValue`: the shader user value (`MeshRenderer.SetShaderUserValue`) every renderer the fracture makes carries (its pieces, their merged mesh, falling islands); setting it also sets it on those already made. A look a shader picks per object from that value (a paint colour, a dead screen) now stays on the pieces when the object breaks, where new piece renderers used to start at 0.

## [0.8.0] - 2026-11-18
### Added
- **Keep Biggest Group** (`VoronoiFracture`, Chunks; `KeepBiggestGroup` in code): an object with no anchored chunk (a loose crate, a barrel) keeps its biggest connected group of chunks, by mass, as the object, and only the smaller groups fall. Before, a break on an object with nothing anchored dropped every remaining chunk, because none of them led to an anchor. Off keeps that behaviour.

### Changed
- A piece that breaks off a moving object (a loose chunk, or an island that falls) keeps the motion the object had where the piece was: the velocity of the object's body at that point, and its spin. Before, it started at rest, so pieces broken off a thrown object stopped in mid-air. Objects that stand still, or whose body is kinematic, are unchanged.

## [0.7.1] - 2026-11-15
### Fixed
- Several objects using the same `FractureBake` (a level full of the same crate) no longer crash the engine as they fracture. Each object cooked the bake's collider meshes on worker threads for itself, so `Physics.BakeMesh` ran on one mesh from several threads at once, or while another object was making its colliders from it. Now each bake mesh is cooked once while it is loaded, by the first object to need it, and every other object waits for that cooking.

## [0.7.0] - 2026-11-14
### Added
- `VoronoiProp` can be baked. A `FractureBake` now keeps every collider of each chunk for shapes whose chunks hold several (a model's separate parts); bakes with one collider per chunk are stored and read as before. A prop's `BakeKey()` covers its fracture settings, every source mesh with where it sits in the object (its authored local transforms) and its material slots, and, when it anchors, which way is up.

### Changed
- A bake key holds which way is up to 0.1 per axis (a few degrees), not 0.001: an anchored object that settled on the ground, or whose pose came over the network, still uses its bake (before, a hair of tilt sent it back to fracturing at runtime). Anchored `VoronoiSolid` bakes made before 0.7.0 are out of date: bake them again (Bake In Build does it at the next build).
- The fracture log names the bake when the chunks came from one.
- Baking saves only the bake asset (`AssetDatabase.SaveAssetIfDirty`), not every unsaved asset in the project.

### Fixed
- `VoronoiProp` in the editor reads its parts again each time: it kept the list it first read (which survives a script reload), so a bake or a pattern preview could use parts that had since changed, or none.

## [0.6.1] - 2026-11-13
### Fixed
- `VoronoiProp`: a watertight part bigger than a chunk broke open with no cut faces, see-through. A cut was capped only where the part's whole outline on the chunk's face lay inside that chunk; where it ran on past the chunk, its loop never closed and the face was left open, and a face lying wholly inside the part got nothing. Now the cut lines are finished along the chunk face's own edges through the part's inside (the surface's outward side tells which stretches are inside), and a face wholly inside a part is capped whole.

## [0.6.0] - 2026-11-10
### Added
- **Loose Surface Material** (`VoronoiFracture`, Rendering): a chunk's original surface turns into it once the chunk breaks off (a loose chunk, or an island that falls), while the faces made by the fracture keep the interior material and the attached chunks keep the object's look. For an object drawn as something it can't be in pieces, such as a see-through stand-in for a real wall. Empty keeps today's behaviour. A loose material with a normal map gives the chunk meshes tangents, like the object's own materials.

## [0.5.0] - 2026-11-09
### Added
- `VoronoiFracture.PieceLeaving` (static): raised as a broken piece leaves, right before it is destroyed, whichever way it goes: its debris or island lifetime ran out, `MaxLiveDebris` pushed it out, or `Restore()` cleared it. The `LeavingPiece` gives the renderers drawing it (`GetRenderers`) and lets the handler keep a renderer's mesh alive past the piece (`TakeMesh`), so the piece can be drawn on as it goes (a dissolve). Not raised when a scene unloads with its pieces in it.

### Changed
- Broken pieces' lifetimes are kept by the package (one clock for every fracture, checked once per frame) instead of `Destroy(piece, lifetime)`, so every way a piece leaves goes through `PieceLeaving`. A piece still lives its lifetime when the object it broke from is destroyed.

## [0.4.0] - 2026-10-30
### Added
- `Restore()` makes a broken object whole again, as if it had never broken: the pieces that broke off and are still around (loose chunks and fallen islands) go, the object's own mesh and colliders show again so it stands whole and solid, and the chunks are made again as the first fracture made them, in the background or at once as the object's fracture is set to, taking over when done. Every peer restoring the same object gets the same chunks.
- `HasBroken`: a chunk has broken off since the last fracture.

## [0.3.2] - 2026-10-11
### Fixed
- Cancelling a fracture while its chunk objects were being made leaked every chunk mesh made so far: those objects never went live, so their `FractureChunk` never freed anything. Cancel now frees every chunk mesh of the fracture itself.
- The scheduler object was `HideAndDontSave`, so it outlived Play mode in the editor and never freed the jobs left to it. It is now only hidden, and leaving Play mode destroys it and frees them.
- The budget estimate is per fracture: what such a step cost per chunk, times this fracture's chunks. One global "last cost" let a big fracture's step (a pillar's finish) run mid-frame after a small one's.
- A step that throws can't leave a fracture half switched: the chunks go live and the operation ends whatever fails while finishing; cancelling clears its state and leaves the scheduler before it frees anything; a chunk counts as made only once it is; a mesh-data array is given up before it is applied, so a failed apply can't free it twice; a throwing cleanup no longer stops the scheduler.
- A budget of 0 or less no longer stops chunk creation: the frame's first piece of work always runs.

## [0.3.1] - 2026-10-11
### Fixed
- Chunk objects are made inactive and go live together when the fracture finishes. In 0.3.0 only `ChunkCount` waited: chunk colliders already joined the object's rigidbody and met raycasts while the fracture was still being made.
- The frame budget is a cap, not a gate: a step that can't be split runs only while its last measured cost still fits, so one frame no longer takes several meshes-from-jobs and finish steps at once. Reading the shape and scheduling its jobs is budgeted too: `FractureAsync` only queues the fracture, so twenty breakables starting in one frame no longer set up in that frame.
- Cancelling a fracture (fracturing again, destroying the object) no longer waits for its jobs on the main thread: their memory, and the meshes not yet given to a chunk, are freed once they finish.
- One fracture throwing no longer stops every other fracture: it is logged and abandoned.
- No allocation per fracture per frame for timing.

### Changed
- `FractureOperation` no longer says disabling the object cancels it (it never did): the fracture goes on while the object is disabled.
- Chunks going live together moves their activation into the finish step (in the editor, about 1-7 ms for a 225-chunk pillar).

## [0.3.0] - 2026-10-11
### Added
- Background fracture, on by default (**Fracture In Background**): `VoronoiSolid` computes its cut and chunk meshes in Burst jobs on worker threads, every chunk collider is cooked on worker threads (`Physics.BakeMesh`), and the chunk objects are made a few per frame within `VoronoiFracture.FrameBudgetMilliseconds`, shared by every fracture under way.
- `VoronoiFracture.FractureAsync()` returns a `FractureOperation` (`IsDone`, `Cancelled`, `Completed`, `Complete()`, yieldable in a coroutine). `IsFracturing` tells whether one is under way. `Fracture()` does the same work at once.
- Bakes: `FractureBake` assets hold an object's chunks computed in the editor (Inspector **Bake Chunks**, **Tools > Voronoi Destruction > Bake Selected Fractures**). An object uses its bake while `BakeKey()` still matches its settings, and fractures at runtime otherwise. **Bake In Build** bakes a prefab's fracture before a player build, and **Bake Fractures Marked Bake In Build** does it on demand.
- Dependencies on Burst, Collections and Mathematics.

### Changed
- `ChunkCount` stays 0 until a fracture has made all its chunk objects, so nothing hits a half-made fracture.
- Chunk `MeshCollider`s use the default cooking options explicitly, matching what is cooked ahead.

- `VoronoiFracture.Fractured` event, raised when `Fracture()` (or `Reseed`) has built the chunks, merged mesh and colliders, so code that caches the object's renderers or colliders can refresh them.

### Fixed
- `VoronoiProp`: open parts no longer show a dark line where the model hides a triangle wound against its own normals (for example a sliver folded under the surface). Such triangles are still drawn as before, but they no longer get an interior-colored back side, which used to face outward and z-fight with the real surface.

## [0.2.0] - 2026-10-02
### Added
- `VoronoiProp`: fractures imported models, convex or not, closed or not. It covers every child renderer and material (LOD 0 only when there's a `LODGroup`). Chunks are cut out of the model's own triangles, so the surface keeps its UVs, normal maps and materials. Watertight parts get exact cut faces, holes included. Open parts (single-sided walls, missing back faces) show a thin sheet with an interior-colored back side instead.
- Attached chunks render as one merged mesh per object (one draw call per material) instead of one renderer per chunk. A chunk gets its own renderer once it breaks off. Toggle with **Merge Attached Chunks** in the Inspector, or `VoronoiFracture.UseMergedMesh` at runtime.
- A chunk can have several convex colliders, one per separate part it holds.
- **Make Selected Destructible** adds `VoronoiProp` to imported models and to objects whose meshes sit on child objects, and warns about meshes without Read/Write.
- Demo sample: **Mesh Playground** scene, and **M** in `DestructionShooter` switches between merged and per-chunk rendering, with draw call and SetPass counts on screen.

### Fixed
- The sample's `WallSurface` and `WallInterior` materials were empty files.

## [0.1.0] - 2026-10-01
### Added
- `VoronoiWall`, `VoronoiPanel` and `VoronoiSolid` fracture components, built on `VoronoiFracture` and `PlanarFracture`.
- Support graph with configurable anchors. Chunks that lose support fall as connected rigid-body islands.
- Editor menu **Tools > Voronoi Destruction > Make Selected Destructible**.
- **Demo Scenes** sample with wall, panel and primitive scenes, a scene generator for the active render pipeline, and a click-to-shoot camera.

[0.2.0]: https://github.com/GePrasetyo/Voronoi-Destructible/releases/tag/v0.2.0
[0.1.0]: https://github.com/GePrasetyo/Voronoi-Destructible/releases/tag/v0.1.0
