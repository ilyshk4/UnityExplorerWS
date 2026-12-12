# 4.13.10 — Unity 6.7 (6000.7) support

Keeps the standalone Mono build usable on Unity 6.7, where the scene handle stopped being an `int`.

## Fixes

- **Unity 6.7 (6000.7)** — `SceneHandle` now wraps an `EntityId` (index + version) and its
  `SceneHandle -> int` conversion was changed to throw `NotImplementedException`. The handle layer
  still called that operator, so every scene lookup threw `NotImplementedException` inside
  `SceneHandler.InspectingAssetScene` on the first frame the object explorer updated. The handle is
  now read as a `long`: the plain `int` on older versions, the `EntityId` raw 64-bit value on 6.7+.
  The synthetic `DontDestroyOnLoad` (-12) and `HideAndDontSave` (-1) handles still land on those
  values, so the rest of the explorer keeps comparing against the same constants.
- **"DontDestroyOnLoad" detection** — Unity 6.7 no longer returns a name for the synthetic
  `DontDestroyOnLoad` handle, and the scene only exists once something has called
  `DontDestroyOnLoad`. The loaded-scene scan is now the primary check and is retried while the
  scene is missing, so the entry appears when the game creates it instead of logging a warning at
  startup.

## Verified

Tested with a Unity 6000.7.0f1 Mono player: UnityExplorer starts, the F7 UI opens, the scene
explorer lists `Map` and `Fields` without exceptions, and the MCP server comes up on
`http://127.0.0.1:27183/mcp`.

## Notes

- Unity 6.3/6.4/6.5 still take the `int` path through the same compatibility layer; nothing changes
  for them.
- No GitHub release has been published for this version yet.

---

# 4.13.9 - MCP server for AI agents

Adds an MCP server to the fork. An AI agent can inspect and change the running game.

## Install

Extract all six files into a folder named `UnityExplorer` next to the game executable:

- `UnityExplorer.STANDALONE.Mono.dll`
- `UniverseLib.Mono.dll`
- `Newtonsoft.Json.dll`
- `MonoMod.RuntimeDetour.dll`
- `MonoMod.Utils.dll`
- `Mono.Cecil.dll`

Start the game and press **F7** for the UI.

## Connect an AI agent

The server starts with the game and listens on `http://127.0.0.1:27183/mcp`. If that port is taken it
uses the next free one and logs it.

Add this to the MCP client:

```json
{
  "mcpServers": {
    "unityexplorer": {
      "transport": "streamable-http",
      "url": "http://127.0.0.1:27183/mcp",
      "headers": { "Authorization": "Bearer <token>" }
    }
  }
}
```

The token is the `token` value in `UnityExplorer/sinai-dev-UnityExplorer/mcp.json`.

To make the server read-only, set `"unsafe": false` in that file and restart the game.

## Tools

| Tool | Use it for |
|---|---|
| `game_status` | Game and scene state, time scale, resolution. |
| `scene_hierarchy` | Scene tree, with an id per object. |
| `find_objects` | Find objects by name, type or tag. |
| `inspect_object` | Fields and properties of an object or component. |
| `inspect_type` | Static members of any type. |
| `console_logs` | Recent game log lines. |
| `eval_csharp` | Run C# in the game. |
| `set_member` | Change a field or property. |
| `call_method` | Call a method. |
| `set_active` | Enable or disable a GameObject. |
| `time_scale` | Read or set the time scale. |
| `open_inspector` | Open the object in the F7 UI. |
| `screenshot` | Capture the game view as an image. |

`eval_csharp`, `set_member`, `call_method` and `set_active` need `"unsafe": true`.

## Notes

- Unity 6000.3, Mono. Tested on 6000.3.22f1.
- The game does not include these files. UnityExplorer is GPL-3.0; third-party notices are in
  `THIRDPARTY_LICENSES.md`.

---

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
