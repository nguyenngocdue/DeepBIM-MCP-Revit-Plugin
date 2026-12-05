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
4. **Active KB** at `%APPDATA%\DeepBim-MCP\shop-drawing-kb\active.json` (portable dim patterns). If missing, build/import KB first (`build-shop-drawing-kb.py` or `export`/`import` tools).
5. **First install / after DLL deploy:** restart Revit so `create_precast_shop_drawing` is registered. Do not use a sidecar DLL with the same assembly name as the main command set (LoadFrom collision).

## Do this (one tool)

Call **`create_precast_shop_drawing`** — do **not** hand-roll `send_code_to_revit` for sheet clone.

| Param | Required | Notes |
|-------|----------|--------|
| `panelMark` | yes | Assembly mark, e.g. `226GFP191` |
| `templateSheet` | no | Force template; else auto from learned families |
| `sheetNumber` | no | Default = `panelMark`. Use a ZZ-* number for safe tests |
| `dryRun` | no | `true` to resolve only |

### Recommended flow

1. Confirm active KB (`winslow-precast` / version).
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

**v2 slice (PLAN AS CAST):** After clone, load portable KB pattern for the mark token (e.g. GFP), wipe bad PLAN dims, place overall H/V dims with sample styles and panel-relative offsets. `PLAN` ≡ `PLAN AS CAST`. CHAIN/RL generative anchors come next.

## Update KB

- Rebuild from extracts: `sj-projects/.revit-code-test/build-shop-drawing-kb.py`
- Package lives at `%APPDATA%\DeepBim-MCP\shop-drawing-kb\<kbId>\<version>\`
- Future MCP: `export_shop_drawing_kb` / `import_shop_drawing_kb` / `kb_learn_from_sheet` / `kb_feedback` (version bump; never silent overwrite)
