<div align="center">

<img src="docs/vroidstudio-mcp-banner.png" alt="A pink-haired character with green eyes in a teal hoodie rendered in VRoid Studio, next to the MCP tool calls (create, select_preset, set_param, screenshot) that built her" width="100%">

# vroidstudio-mcp

**Let an AI agent build characters in the real VRoid Studio. A BepInEx plugin serves MCP from inside the editor, so any MCP client can pick presets, move sliders, change colours, look at the rendered model, save and export VRM, while you keep working in VRoid Studio as usual.**

[![C#](https://img.shields.io/badge/c%23-.NET%206-512BD4?style=flat-square&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![BepInEx](https://img.shields.io/badge/BepInEx-6%20IL2CPP-orange?style=flat-square)](https://docs.bepinex.dev/)
[![MCP](https://img.shields.io/badge/MCP-HTTP-black?style=flat-square)](https://modelcontextprotocol.io/)
[![VRoid Studio](https://img.shields.io/badge/VRoid%20Studio-2.17.1-1E90FF?style=flat-square)](https://vroid.com/en/studio)
[![License](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)

</div>

---

## Contents

- [Features](#features)
- [How it works](#how-it-works)
- [Requirements](#requirements) and [Installation](#installation)
- [Getting started](#getting-started)
- [Configuration](#configuration)
- [Security](#security)
- [Documentation for developers](#documentation-for-developers)
- [Legal](#legal) and [License](#license)

---

## Features

- **Character creation and editing**, create or open a character, let the agent build it, and save
  it (`.vroid`).
- **Full editor control**, work through the editor as a person would: sections (`Face`,
  `Hairstyle`, `Body`, `Outfit`), categories, presets, and individual sliders/colors.
- **Live visual feedback**, the agent receives rendered previews of the model and preset
  thumbnails, so it decides by looking instead of guessing.
- **High-quality preview render**, configurable MSAA and supersampling (SSAA) plus anisotropic
  filtering keep the preview clean and crisp for the agent to judge.
- **Readable preset names**, VRoid ships no human-friendly names; the plugin supplies them, so
  presets are told apart by meaning rather than an internal id.
- **Corrected English labels**, the editor's English translation gives different sliders the same
  name; the plugin fixes these in the interface.

## Clearing a slot

`clear_slot(section, category)` clears an outfit slot, the same as choosing its Clear entry in the editor.

## VRM export

`export_vrm(path, version?, name?, author?, overwrite?)` writes the open model as a `.vrm` file (VRM 1.0
by default, `0.0` for VRM 0.x) through the editor's own exporter, with the name and author set directly in
the metadata. It never replaces an existing file unless `overwrite` is true. See
[docs/external-api.md](docs/external-api.md).

---

## How it works

- The plugin attaches to VRoid Studio's **own internal API** and calls it directly. It does **not**
  simulate the mouse or keyboard and does **not** read the screen, so it is precise and reliable.
- Because it never touches the GUI, it **keeps working while the window is in the background or
  minimized**, start a long edit, switch to another app, and the agent keeps going.
- **Wine is supported.** If you run VRoid Studio through Wine or Proton on Linux, paths are translated
  in both directions automatically.
- **File access is confined.** Every command that reads or writes a file (open, save-as, VRM export,
  custom items, texture PNGs) only accepts paths inside the allowed folders. By default these are
  `Documents/VRoidStudioMcp` (the Wine or Windows Documents folder), `$HOME/Documents/VRoidStudioMcp` seen
  through Wine's `Z:` drive, and a `VRoidStudioMcp` folder next to the VRoid Studio executable. Under a
  Flatpak Steam sandbox only the last one is usually visible to VRoid, so put your `.vroid` files there.
  Set `allowed_roots` in the configuration to use other folders; when it is set it replaces these defaults. Paths with `..`, network and device
  paths and anything outside the roots are refused with "outside the allowed folders". Folder names are
  compared case-insensitively on real Windows and case-sensitively under Wine and Proton, where every
  drive is backed by Unix directories.

---

## Requirements

- **VRoid Studio 2.17.1** (Windows, or run through Wine), [official website](https://vroid.com/en/studio).
- **BepInEx 6 for Unity IL2CPP**, download
  [BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.788](https://builds.bepinex.dev/projects/bepinex_be/788/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.788%2B5b766a3.zip).
  BepInEx bundles everything else the plugin needs.

## Installation

1. Install the BepInEx build from **Requirements** into your VRoid Studio folder, then launch the app
   once so BepInEx finishes setting itself up.
2. Copy the plugin file into BepInEx's plugin folder, so you end up with:
   ```
   <VRoidStudio>/BepInEx/plugins/VroidStudioMcp.dll
   ```
3. Copy the two data folders into the VRoid Studio folder (the one containing `VRoidStudio.exe`):
   ```
   <VRoidStudio>/i18n/      # corrected English labels
   <VRoidStudio>/labels/    # readable preset names
   ```
4. Optional: copy the included BepInEx config to keep log files off:
   ```
   <VRoidStudio>/BepInEx/config/BepInEx.cfg
   ```
5. Start VRoid Studio. The plugin is now serving an MCP endpoint at
   `http://127.0.0.1:17891/mcp`.

### What's in the release

The archive ships **only this plugin and its data**, never VRoid Studio itself and never BepInEx
(both are things you install separately):

```
BepInEx/plugins/VroidStudioMcp.dll   the plugin
BepInEx/config/BepInEx.cfg      BepInEx config with logging turned off
i18n/                           corrected English labels
labels/                         readable preset names
README.md  LICENSE
```

---

## Getting started

Point your MCP client at the local endpoint. For example:

```json
{ "mcpServers": { "vroidstudio-mcp": { "url": "http://127.0.0.1:17891/mcp", "type": "http" } } }
```

Then just ask the agent for what you want, for instance: *"Create a female character, give her a
short bob and green eyes, then save it as `VRoidStudioMcp/bob.vroid`."* The agent inspects the current sections,
presets and parameters, applies changes, and checks the result on the rendered preview.

---

## Configuration

Settings live in `<VRoidStudio>/BepInEx/config/com.vroidstudiomcp.servers.json`. The defaults
are sensible; the ones you might care about:

| Setting | Default | What it does |
|---|---|---|
| `enabled` | `true` | turn the control server on/off |
| `msaa_samples` | `4` | smooths the preview (applied on restart) |
| `render_scale` | `2` | renders the preview at higher resolution for a crisper image |
| `aniso_filtering` | `true` | sharper textures at an angle |
| `tcp` | `127.0.0.1:17890` | line-protocol command server; loopback addresses only |
| `mcp` | `127.0.0.1:17891` | MCP over HTTP; loopback addresses only |
| `allowed_roots` | empty (defaults above) | folders that file commands may read and write |
| `allowed_origins` | empty | browser origins an MCP client may send; see Security |
| `dev_tools` | `false` | enables development and diagnostic commands (test, hook, mem*, settings*, i18n*, render*, ui_screenshot) |
| `max_batch_ops` | `200` | most operations in one batch call |

If the preview feels slow, set `render_scale` to `1`.

The address (and these toggles) can also be edited inside VRoid Studio: open **Settings** from the
account icon and look for the **Programmatic Control (MCP)** section at the top.

---

## Documentation for developers

- [docs/internal-api.md](docs/internal-api.md), the reverse-engineered internal API of VRoid Studio.
- [docs/external-api.md](docs/external-api.md), the control surface exposed to clients (MCP).
- [docs/architecture.md](docs/architecture.md), how the plugin is built and how to extend it.
- [docs/quirks.md](docs/quirks.md), engine behaviours that are easy to get wrong.
- [docs/macos.md](docs/macos.md), macOS status.
- [AGENTS.md](AGENTS.md), build/test workflow and conventions.

[docs/artist-agent-prompt.md](docs/artist-agent-prompt.md) is an example system prompt for an agent
that acts as a character artist.

---

## Security

Both servers listen on loopback only and have no authentication, so run them only on a machine you
trust.

- **MCP (17891):** requests with an `Origin` header are refused with 403, so web pages cannot call it,
  and the `Host` header must be a loopback name (DNS rebinding). The side effect is that browser-based MCP
  clients are blocked too. To allow one, list its exact origin in `allowed_origins`, for example
  `["http://localhost:6274"]`; that origin then also receives CORS headers. Never list `null` or
  `file://`: sandboxed pages on any website send `Origin: null`, so listing it reopens browser access. Request heads and bodies are
  size-limited and must arrive within 10 seconds.
- **Command server (17890):** a plain line protocol, the one `tools/v.py` uses. Any connection whose
  first line is not a command, or that sends an HTTP request line or `Host:` / `Origin:` header lines,
  is closed without running anything (a leading blank line is skipped), so a web page cannot drive it. The first line must arrive within 5
  seconds, lines are limited to 1 MiB, and idle connections are dropped after 5 minutes.
- **Files:** see "File access is confined" above. Every write (save-as, VRM export, custom item
  export, texture PNGs, development output) goes to a temporary file in the target folder and is then
  renamed into place, so a file link or hard link sitting at the target is replaced, never written
  through, and a dangling link never creates its target. Under Wine the plugin cannot see Unix file
  links, so **reads** (open, imports, custom item loading) follow a link planted in an allowed folder:
  keep only files you trust there. Interrupted exports leave `.vroidmcp-*` files; at the next start
  those older than 10 minutes are removed from the allowed folders and up to four levels of subfolders.
  A plain `save` (and `exit save`) also writes a staging file and renames it over the model's file, and
  is refused when that file is outside the allowed folders.
- **Development commands** need `dev_tools: true`.

## macOS

macOS is not supported. See [docs/macos.md](docs/macos.md).

---

## Legal

This is an interoperability and automation project. VRoid Studio, BepInEx and other third-party
components belong to their owners and are not included. Use at your own risk.

## License

[MIT](LICENSE)
