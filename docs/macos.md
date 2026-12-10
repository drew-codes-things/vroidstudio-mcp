# macOS

macOS is not supported by this project. An experimental arm64 bring-up of BepInEx IL2CPP exists
outside this repository; it is unverified here and nothing in this repository depends on it.

If you experiment on macOS, one rule from that work applies to the plugin: a managed exception must
never cross a native detour, so the body of every Harmony patch is wrapped in try/catch and does not
let an exception out.
