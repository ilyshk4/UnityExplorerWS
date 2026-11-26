# 4.13.8 — Unity 6.3 and stock Harmony 2.x compatibility

This is a community fork of [yukieiji/UnityExplorer](https://github.com/yukieiji/UnityExplorer) (GPL-3.0).
It keeps the standalone Mono build working on Unity 6.3+ without a patched Harmony.

## Fixes

- **Unity 6.3+ (6000.3)** — `Scene.handle` and the backing `Scene.m_Handle` field changed from
  `int` to the `SceneHandle` struct. UnityExplorer is compiled against much older UnityEngine
  assemblies, so direct access emitted `call int32 Scene::get_handle()`, which no longer resolves
  and threw `MissingMethodException` on startup. All access now goes through a reflection-based
  `SceneCompat` layer that works on both old and new Unity versions.
- **Stock Harmony 2.x** — the two `Harmony.Patch` call sites used HarmonyX's six-argument overload
  (the one that also takes an IL manipulator). Games that ship upstream Harmony 2.4.x only have
  the five-argument overload. They now go through `HarmonyCompat.Patch`, which resolves the
  five-argument overload reflectively, so no Harmony side-patch is required.

## Verified

Tested in a Unity 6000.3.22f1 Mono player with the game's own Harmony 2.4.3: UnityExplorer starts,
the inspector opens with F7, the object explorer lists the scene, and the log contains no exceptions.

## Install (standalone)

1. Extract `UnityExplorer.STANDALONE.Mono.dll` and `UniverseLib.Mono.dll` into a folder named
   `UnityExplorer` next to the game executable (or next to the game's persistent data folder), or
   directly next to the executable.
2. Start the game and press **F7**.

## Source

Complete corresponding source for this release:
https://github.com/ilyshk4/UnityExplorerWS/tree/v4.13.8

## License

GPL-3.0 — see `LICENSE`. UniverseLib is LGPL-2.1. Third-party notices are in
`THIRDPARTY_LICENSES.md`.
