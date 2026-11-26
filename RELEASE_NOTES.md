# 4.13.9 — in-process MCP server (AI agents)

Adds an [MCP](https://modelcontextprotocol.io/) server that runs inside the game process, so an AI
agent can inspect and drive the running game through UnityExplorer's own capabilities. No external
executable: the server starts with UnityExplorer and is served over Streamable HTTP.

## What it does

When UnityExplorer initializes it creates `sinai-dev-UnityExplorer/mcp.json` and starts listening on
`http://127.0.0.1:<port>/mcp` (default port `27183`, next port if busy).

```json
{
  "enabled": true,
  "port": 27183,
  "token": "<generated 32-byte hex>",
  "unsafe": true,
  "maxResultChars": 60000
}
```

Every request must send `Authorization: Bearer <token>`. The listener binds loopback only and
rejects foreign `Origin` headers. `unsafe: false` turns the server read-only: it disables
`eval_csharp` plus the state-changing tools (`set_member`, `call_method`, `set_active`).

Tools:

| tool | purpose |
| --- | --- |
| `game_status` | Unity/game version, active scene, loaded scenes, time scale, resolution |
| `scene_hierarchy` | scene tree with per-node ids (depth/limit bounded) |
| `find_objects` | find scene objects by name, component type or tag |
| `inspect_object` | fields/properties of an object or component, plus a GameObject's components |
| `inspect_type` | static fields/properties of any type (e.g. `UnityEngine.Time`, game types) |
| `console_logs` | recent Unity log messages (level filter, optional clear) |
| `eval_csharp` | compile and run C# inside the game (UnityExplorer's Mono.CSharp evaluator) |
| `set_member` | assign a field/property by id, type-checked, returns old and new value |
| `call_method` | invoke a method by id with coerced arguments, returns the result |
| `set_active` | enable/disable a GameObject |
| `time_scale` | read or set `Time.timeScale` (0 pauses) |
| `open_inspector` | open UnityExplorer's inspector tab on an object for a human observer |
| `screenshot` | capture the game view as a PNG, returned as MCP `image` content (downscaled to `maxWidth`) |

Client config (any Streamable HTTP MCP client):

```json
{
  "mcpServers": {
    "warfare-sandbox": {
      "transport": "streamable-http",
      "url": "http://127.0.0.1:27183/mcp",
      "headers": { "Authorization": "Bearer <token from mcp.json>" }
    }
  }
}
```

All tool bodies are executed on the Unity main thread; the HTTP thread only parses JSON-RPC and
queues the work. Tool failures are returned as MCP `isError` results instead of being logged from
the HTTP thread (UnityExplorer's log panel drives UGUI and is main-thread-only).

## New runtime dependencies

The release folder now needs four more assemblies next to `UnityExplorer.STANDALONE.Mono.dll`:

- `Newtonsoft.Json.dll` — JSON-RPC parsing/serialization.
- `MonoMod.RuntimeDetour.dll`, `MonoMod.Utils.dll`, `Mono.Cecil.dll` — required by the vendored
  `lib/net35/mcs.dll` (its `Mono.CSharp` evaluator loads MonoMod at runtime). Without them
  `eval_csharp` fails with `TypeInitializationException: Mono.CSharp.SkipVisibilityExt`.

## Verified

Unity 6000.3.22f1 Mono player: `initialize`, `tools/list` and all thirteen tools exercised over
HTTP. `eval_csharp` returns values and Unity API results, a throwing snippet returns `isError` and
the game keeps running. `set_member`/`call_method` round-trip real state (camera `fieldOfView`
30→45→30, `WorldToScreenPoint`), `set_active` toggles a GameObject, `time_scale` pauses and resumes,
`open_inspector` opens the tab, and `screenshot` returns a PNG that decodes to the live game frame
(1280×720 from a 3840×2160 backbuffer, `maxWidth` clamped to 160…3840). `find_objects` excludes
UnityExplorer's own UI unless `includeExplorer` is set; oversized results come back as a valid JSON
`{truncated, limitChars, hint, preview}` wrapper. With `unsafe: false` all four privileged tools
refuse with a clear message while `screenshot`, `inspect_type`, `open_inspector`, `time_scale` and
the read tools keep working. Auth (401), foreign `Origin` (403) and port-in-use fallback (27183 →
27184) were verified too.

## Install (standalone)

1. Extract these six files into a folder named `UnityExplorer` next to the game executable (or next
   to the game's persistent data folder):
   `UnityExplorer.STANDALONE.Mono.dll`, `UniverseLib.Mono.dll`, `Newtonsoft.Json.dll`,
   `MonoMod.RuntimeDetour.dll`, `MonoMod.Utils.dll`, `Mono.Cecil.dll`.
2. Start the game and press **F7** for the UI. The MCP server starts by itself and logs its endpoint;
   the token and settings are in `UnityExplorer/sinai-dev-UnityExplorer/mcp.json`.
3. Point the MCP client at `http://127.0.0.1:27183/mcp` with `Authorization: Bearer <token>`.

## Source

Complete corresponding source for this release:
https://github.com/ilyshk4/UnityExplorerWS/tree/v4.13.9

## License

GPL-3.0 — see `LICENSE`. UniverseLib is LGPL-2.1. Third-party notices are in
`THIRDPARTY_LICENSES.md` (Newtonsoft.Json, MonoMod and Mono.Cecil are MIT).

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
