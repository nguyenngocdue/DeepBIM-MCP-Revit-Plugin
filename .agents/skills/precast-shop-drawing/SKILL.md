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

**v2 (PLAN AS CAST overall):** After clone, sync online KB → resolve pattern via **geometry-knn** (dataset `%APPDATA%\DeepBim-MCP\dim-dataset\combined-geometry-dims.json`) with style/offset remap to the open project; fall back to mark `token-*` → wipe bad PLAN dims → place overall H/V dims. Check `kbDim.resolveMode` (`geometry-knn` | `mark-token`).

**v3 (embed chains, every view on the sheet — ElementIQ conventions):** `EmbedDimPlanner` runs on each assembly view placed on the sheet (PLAN AS CAST, sections, details). Existing dims are kept; a row already caught by an existing dim is skipped.

| Embed class (family name) | Rule |
|---|---|
| **FERRULE** (`HPCE_M20_Ferrule`, `HPCE_M16_Ferrule`, `FERRULE-PROP … BRACING`) | Row of **≥ 4** at an even pitch → one dim `edge | N @ pitch | edge` (e.g. `150 | 12 @ 200 | 171`). Fewer or uneven → every ferrule, centre to centre. |
| **CP** cast-in plates (`CIP 1 CORNER 1`, `CAST-IN PLATE`) | Panel edge → plate face → plate face → … → panel edge (edge to edge, each plate listed). |
| **TUBE** (`HPCE_Grout Tube`, `HPCE_Void Tube`) | Panel edge → centre → centre … → panel edge, every tube (`360 | 500 | 500 | 500 | 500 | 360`). |
| **LIFTER** (`LIFTER-INSERT`) | Centre to centre, closed to the panel edges. |

- Rows never mix families; each row gets its own chain; ferrule / tube rows sit below the panel, lifters above, vertical chains on the nearest side; tiers stack outward (700 mm + 350 mm per tier at 1:30).
- A class with ≤ 4 members also gets one locating dim across its rows in the other direction (e.g. brace ferrules `3100 | 2300`).
- A sloped / chamfered panel edge has no perpendicular face → the chain stays open at that end (reported as `panel_edges: … TOP`), exactly like ElementIQ.
- Styles: ferrule / tube `4.0 MS GOTHIC SHOP`; CP / lifter `4.0 MS GOTHIC SHOP CUT` (falls back to the un-CUT style when missing).
- Tunable per KB package via `embed-rules.json` (threshold, patterns, styles, sides); defaults are built into the plugin.

Read `kbDim.embedDims[]` (per view: `created` with `texts`, `skipped`, `failed`). Report `failed` entries and any `panel_edges` note to the user; do not claim success when `failed` is non-empty.

## Update KB

- Source package: `sj-projects/.revit-code-test/shop-drawing-kb/1.0.0`
- Publish to server: `revit-mcp-server/public/kb/` (+ redeploy container)
- Cloud active: `https://revit-mcp.deepbim.app/kb/active.json`
- Local cache after sync: `%APPDATA%\DeepBim-MCP\shop-drawing-kb\<kbId>\<version>\`
