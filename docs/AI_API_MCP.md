# Disc Image Studio — Full AI Agent API & MCP Control

This fork adds complete programmatic control over every Disc Image Studio capability via:

1. **Model Context Protocol (MCP)** — JSON-RPC 2.0 (`2025-03-26` & `2024-11-05`) over **stdio** and **Streamable HTTP (`/mcp`)**, with Tools, Resources, Prompts, and multimodal base64 PNG image blocks.
2. **HTTP REST + JSON-RPC 2.0 + OpenAPI 3.1 API** — self-hosted server exposing every tool at `POST /api/v1/tools/{name}`, job tracking at `/api/v1/jobs`, and an auto-generated OpenAPI 3.1 specification at `/openapi.json`.
3. **Live Desktop GUI Control** — when launched with `--api-port`, the Windows WPF desktop application hosts the live API/MCP server in-process so AI agents can manipulate workspaces, layers, geometry, tone sliders, settings, toasts, and capture live screenshots while you watch.

---

## Quick Start

### 1. MCP over stdio (Claude Desktop, Cursor, Windsurf, Antigravity, etc.)

Add to your MCP client configuration:

```json
{
  "mcpServers": {
    "disc-image-studio": {
      "command": "C:\\Path\\To\\DiscImageStudio.exe",
      "args": ["mcp"]
    }
  }
}
```

On Linux / macOS:

```json
{
  "mcpServers": {
    "disc-image-studio": {
      "command": "/path/to/disc-image-studio",
      "args": ["mcp"]
    }
  }
}
```

### 2. Headless HTTP REST + Streamable HTTP MCP Server

```bash
DiscImageStudio.exe api --host 127.0.0.1 --port 47621 --token YOUR_SECRET
# or on Linux / macOS:
./disc-image-studio api --host 127.0.0.1 --port 47621 --token YOUR_SECRET
```

Endpoints:
- `GET  /health` — status, mode, tool count, and endpoint discovery
- `GET  /openapi.json` — OpenAPI 3.1 schema for all registered tools
- `GET  /api/v1/tools` — list all tools and JSON Schemas
- `POST /api/v1/tools/{toolName}` — invoke any tool directly via REST
- `GET  /api/v1/jobs` / `GET /api/v1/jobs/{jobId}` / `POST /api/v1/jobs/{jobId}/cancel`
- `POST /api/v1/rpc` — JSON-RPC 2.0 endpoint
- `POST /mcp` / `GET /mcp` / `DELETE /mcp` — Streamable HTTP MCP transport

### 3. Live Desktop GUI Control (Windows)

Launch the desktop GUI with the live AI control server enabled:

```powershell
.\DiscImageStudio.exe --api-port 47621 --api-host 127.0.0.1 --api-token YOUR_SECRET
```

Or set environment variable `DISC_IMAGE_STUDIO_API_PORT=47621` before launching `DiscImageStudio.exe`.

---

## Complete Tool Coverage (65+ Tools)

### System & Discovery
- `system_info` — version, OS, active mode, capabilities, modules
- `modules_list` — full schema of every CD, DVD, and Blu-ray command & option
- `module_run_command` — execute any engine command with arbitrary CLI arguments (`async: true` supported)

### Presets (`disc-presets.json`)
- `presets_list`, `presets_get`, `presets_upsert`, `presets_delete`, `presets_restore_builtin`

### Projects & Design Layers (`.discproj`)
- `project_create`, `project_load`, `project_save`
- `project_update_geometry` (inner/outer radius, sectors, usable sectors, linear/quadratic/cubic pitch)
- `project_update_tone` (`ditherStrength`, `levels`, `brightness`, `srgbLinearization`)
- `project_update_outputs` (hybrid `dataDirectory`, `volumeLabel`, `filesAtOuterRing`, `interleave`, `writeCue`, `dvdReadCompatibility`, `outerRingBleed`, `cdUseRgbk`, `dvdUseRgbk`, `bdInvertMapping`, `bdUseDiffraction`)
- `project_layers_list`, `project_layer_add`, `project_layer_update`, `project_layer_reorder`, `project_layer_remove`
- `project_compose_image` — headless cross-platform multi-layer compositor to PNG
- `project_generate_disc` — end-to-end compose + generate CD/DVD/Blu-ray image from `.discproj`

### CD / DVD / Blu-ray Engines (all support `async: true`)
- **CD:** `cd_generate`, `cd_preview_warp`, `cd_preview_track`
- **DVD:** `dvd_solve`, `dvd_encode`, `dvd_calibrate`, `dvd_simulate`, `dvd_selftest`
- **Blu-ray:** `bd_info`, `bd_probe`, `bd_encode`, `bd_generate`

### Calibration
- `calibration_create_session`, `calibration_load_session`, `calibration_render_target`, `calibration_fit_observations`, `calibration_apply_to_project`

### Imaging & Multimodal Inspection
- `image_inspect` — dimensions, file size, average luminance
- `image_read_as_mcp_image` — returns PNG/JPEG as MCP base64 image block for vision models

### Background Jobs
- `jobs_list`, `jobs_get`, `jobs_cancel`

### Windows IMAPI2 Optical Burning (`DiscImageStudio.exe`)
- `burn_list_drives`, `burn_probe_drive`, `burn_get_write_speeds`
- `burn_disc_image` (requires `confirmBurn: true` safety guard; supports write speed, rewritable overwrite, eject, async progress)

### Live Desktop GUI Control (`DiscImageStudio.exe --api-port ...`)
- `gui_get_state`, `gui_navigate`, `gui_open_project`, `gui_save_project`
- `gui_import_images`, `gui_layers_list`, `gui_layer_update`, `gui_layer_reorder`, `gui_layer_delete`, `gui_layers_clear`
- `gui_set_geometry`, `gui_set_tone`, `gui_set_outputs`
- `gui_get_logs`, `gui_clear_logs`, `gui_show_toast`
- `gui_screenshot` (captures live window PNG + base64 MCP image block)
- `gui_settings_get`, `gui_settings_update`

### MCP Resources & Prompts
- **Resources:** `disc://system/info`, `disc://modules/catalog`, `disc://presets/all`, `disc://jobs/all`, `disc://gui/state`
- **Prompts:** `design_and_generate_disc`, `hybrid_data_and_art_disc`
