---
name: precast-shop-drawing
description: Create Winslow-style precast shop drawing sheets in Revit from a panel mark prompt. Use when the user asks to create, generate, deploy, or rebuild a precast shop drawing / sheet layout for a panel (e.g. 226GFP191, ZZ-E2E-001).
---

# Precast shop drawing (prompt → sheet)

## When to use

User asks anything like:
- "Create shop drawing for 226GFP191"
- "Làm shop drawing panel 226LP005"
- "Deploy precast sheet for …"
- "Rebuild shop drawing …"

## Preconditions

1. Revit is open with the Winslow (or target) model.
2. DeepBim-MCP is connected (Revit MCP tools available).
3. The panel exists as an `AssemblyInstance` with that mark.
4. **Online KB** at `https://revit-mcp.deepbim.app/kb/active.json` (plugin auto-downloads zip to `%APPDATA%\DeepBim-MCP\shop-drawing-kb\`). Optional: call `import_shop_drawing_kb` to inspect the cloud pointer.
5. **First install / after DLL deploy:** restart Revit so `create_precast_shop_drawing` is registered.

## Do this (one tool)

Call **`create_precast_shop_drawing`** — do **not** hand-roll `send_code_to_revit` for sheet clone.

| Param | Required | Notes |
|-------|----------|--------|
| `panelMark` | yes | Assembly mark, e.g. `226GFP191` |
| `templateSheet` | no | Force template; else auto from learned families |
| `sheetNumber` | no | Default = `panelMark`. Use a ZZ-* number for safe tests |
| `dryRun` | no | `true` to resolve only |

### Recommended flow

1. Optional: `import_shop_drawing_kb` to confirm cloud `kbId` / `version`.
2. Optional: `dryRun: true` to confirm template/family.
3. Create with an explicit `sheetNumber` for tests (`ZZ-ZONIX-001`), or omit to use `panelMark`.
4. Tell the user: `sheetNumber`, `templateUsed`, `familyId`, `dimSummary`, **`kbVersion`**, **`kbDim`** (`created` / `failedSlots`).
5. If `kbDim.failedSlots` is non-empty or PLAN dim count is far below family median → do **not** claim success; report what failed.

### Example

User: `Create precast shop drawing for 226GFP191 as ZZ-ZONIX-001`

```
create_precast_shop_drawing({
  panelMark: "226GFP191",
  sheetNumber: "ZZ-ZONIX-001"
})
```

## What it does

**v1:** Assembly-bound sheet clone — title block + viewports + schedules from a finished family template.

**v2 slice (PLAN AS CAST):** After clone, sync online KB → load pattern for mark token → wipe bad PLAN dims → place overall H/V dims.

## Update KB

- Source package: `sj-projects/.revit-code-test/shop-drawing-kb/1.0.0`
- Publish to server: `revit-mcp-server/public/kb/` (+ redeploy container)
- Cloud active: `https://revit-mcp.deepbim.app/kb/active.json`
- Local cache after sync: `%APPDATA%\DeepBim-MCP\shop-drawing-kb\<kbId>\<version>\`
