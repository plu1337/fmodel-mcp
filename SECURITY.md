# Security

The server runs locally over stdio with the permissions of its host process. It accepts only explicitly
authorized input roots, rejects traversal, drive/share roots, and reparse-point paths, confines generated
exports, and limits results, sessions, batches and read sizes. These controls are not an operating-system
sandbox for the parser. Use archives you trust and folders you intentionally authorize.

AES keys are held in process memory rather than saved by the server. Your MCP client may retain tool
arguments in conversation history. Supply only keys and assets you are authorized to use. The server
does not download keys, game content or native libraries.

## Static `inputRoots` vs. opt-in `trustSavedGameRoots`

- **Static `inputRoots` (default)**: With `trustSavedGameRoots=false` (the default in both the server and
  `Install-Mcp.ps1`), the configured FModel settings file is read directly and its keys are used in process
  without returning them to the model. The installer records the file path and selected game/mapping roots,
  not key values. Changing a saved game cannot expand the runtime input allowlist. Drive and UNC share roots
  are rejected even if listed in static `inputRoots`.
- **Dynamic `trustSavedGameRoots=true` (opt-in)**: When explicitly enabled via `config.json` or
  `Install-Mcp.ps1 -TrustSavedGameRoots`, configured primary and additional FModel settings files
  (`additionalFModelSettingsPaths`, up to 16 files, stream-bounded to 16 MiB per file / 64 MiB cumulative)
  dynamically authorize each valid saved `PerDirectory` game directory, its `<OutputDirectory>/.data/mappings`
  cache directory, and any explicitly overridden `.usmap`/`.jmap`/`.jmap.gz` file (single-file authorization
  only — sibling files in the same directory are not authorized, respecting per-directory case sensitivity
  on Windows). Drive/share roots, relative paths, and symlinks/junctions are rejected.
- **Checkpoint revocation & config reload boundary**: Dynamic authorization is re-checked at authorization
  checkpoints: before executing a session tool call, after acquiring the session-creation lock and before
  publishing a queued session, and before starting or processing each item in a background export job. Saving
  edits to FModel's `AppSettings.json` (for example removing a saved game or explicit mapping) revokes access
  and closes affected sessions at the next checkpoint unless the path is still covered by another active
  authorization rule (such as static `inputRoots`, a remaining parent or mappings cache directory in the same
  settings file, or another configured settings file); an already-running single call or export item is not
  interrupted mid-operation. Editing the MCP server's own `config.json` (`trustSavedGameRoots`, `inputRoots`,
  `fmodelSettingsPath`, or `additionalFModelSettingsPaths`) still requires restarting the MCP server process
  because `ServerOptions` is loaded at process startup.
- **Path visibility & secret redaction**: Saved AES keys are read in process without echoing them to tool
  responses or copying them into MCP configuration, and both the server and Windows PowerShell installer
  sanitize malformed JSON errors so raw `AppSettings.json` contents are not printed. Note that
  `fmodel_list_saved_games` returns configured `settingsPaths` and `fmodel_capabilities` returns
  `effectiveInputRoots` (including dynamic roots when `trustSavedGameRoots=true`), making those configured
  local paths visible to the connected MCP client.

Please report exploitable defects through GitHub's private vulnerability reporting feature when
available. Do not post secrets, proprietary game archives or exploit payloads in public issues. For
ordinary bugs, use a public issue with a sanitized error, profile, container format and reproduction.
