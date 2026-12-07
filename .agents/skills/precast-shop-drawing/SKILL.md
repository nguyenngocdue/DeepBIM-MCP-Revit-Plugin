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

**v3 (project-convention dims, every view on the sheet):** `EmbedDimPlanner` runs on each assembly view placed on the sheet (PLAN AS CAST, sections, details). Rules were learned from the open HPCE project (458 hand-dimensioned panels; ≈81 % of their PLAN AS CAST dims are reproduced exactly) plus the ElementIQ ferrule rule. Existing dims are kept; a row already caught by an existing dim is skipped.

| What | Rule (sides are in the view's frame) |
|---|---|
| **GROUT tubes** | one chain per outline segment along the BOTTOM, centre to centre, closed to the outline (deep notch ≥ 400 mm → notch face, else outer edge) |
| **VOID tubes** | same, along the TOP |
| **LIFTERs** | chain along the TOP with the "G central panel" mark inside the chain; vertical column chain on tall panels |
| **BRACE ferrules** (`FERRULE-PROP … BRACING`) | chain INSIDE the panel at the brace row; one single dim from the bottom edge on the RIGHT |
| **CP plates** (`CIP …`) | vertical chains edge to edge per column; two families on one column → one chain each |
| **COUPLERs** | vertical chain, nearest side |
| **Centre mark** (`G central panel`) | single dims from the left / bottom edge, inside |
| **FERRULE inserts** (M16/M20) | row of **≥ 4 at an even pitch** → `edge \| N @ pitch \| edge` (ElementIQ, e.g. `150 \| 12 @ 200 \| 171`); uneven rows are not chained; `ferruleInsertChains: false` turns this off |
| **Panel** | overall H on TOP (`6.0 MS GOTHIC SHOP`), overall V on LEFT; profile chains through step faces per side; chamfer slivers as `30 \| 6612` |

- Tiers stack outward 300 mm + 300 mm per tier at 1:30 (scaled by view scale). Order on a side: the densest chain (plates, many short segments) innermost, then the brace single dim, couplers, lifters; overall outermost. After 3 chains on a side the next goes to the emptier side.
- Family references: the reference the project already uses for that family symbol and axis is preferred (learned from existing dims), then family centre planes by orientation, then a family line through the centre.
- A sloped / chamfered panel edge has no perpendicular face → the chain stays open at that end (reported as `panel_edges: … TOP`).
- Styles: `4.0 MS GOTHIC SHOP` for everything, `6.0 MS GOTHIC SHOP` for the overall; falls back to the un-CUT / any SHOP style when missing.
- Tunable per KB package via `embed-rules.json` (thresholds, family patterns, sides, order, styles); defaults are built into the plugin.

Read `kbDim.embedDims[]` (per view: `created` with `texts`, `skipped`, `failed`). Report `failed` entries and any `panel_edges` note to the user; do not claim success when `failed` is non-empty.

## Dimension one open view (no sheet)

- `dimension_panel_view { viewId?, wipe?, role? }` — dims the active (or given) panel view by the same rules; `wipe: true` clears the view first.
- `tidy_dimension_texts { viewId?, reset?, textStaggerMm? }` — re-lays numbers the way the drafters do (a number that fits stays; cramped runs alternate across the dimension line with no leader; a cramped chain-end number slides past the witness; nothing lifted into the next tier), for generated and hand dims alike.
- Agent loop: health → dimension → capture the view → numbers touching? tidy (or re-run with `wipe` and larger `textStaggerMm`) → report `dims`, `skipped`, `failed` + the picture. When the user shows a different habit, change `embed-rules.json` (sides, classOrder, notch depth, textStaggerMm) instead of moving dims by hand so every later panel follows.
- Zonix tools: `wf_revit-dimension-active-view`, `wf_revit-tidy-dimension-texts`, `wf_create-precast-shop-drawing` (saved Revit connection; the user picks it in the editor and releases).

## Update KB

- Source package: `sj-projects/.revit-code-test/shop-drawing-kb/1.0.0`
- Publish to server: `revit-mcp-server/public/kb/` (+ redeploy container)
- Cloud active: `https://revit-mcp.deepbim.app/kb/active.json`
- Local cache after sync: `%APPDATA%\DeepBim-MCP\shop-drawing-kb\<kbId>\<version>\`
