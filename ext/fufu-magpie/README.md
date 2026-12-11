# fufu-magpie

A [Magpie](https://usemagpie.ai) **connect-only agent plugin** for **[Fufucode](https://github.com/iron-water/Fufucode)** (covering both **Fufucode Desktop App** and **FUI**, which share the same FUMO core and root `settings.json`).

Magpie's Agents page and CLI use this plugin to connect Fufucode to your Magpie gateway, keep its model catalog synced, and optionally manage the default thinking level — while letting you switch models freely inside Fufucode without losing Magpie's connected status.

## Install

From Magpie **Plugins → Discover → Unofficial · GitHub**, or:

```powershell
magpie plugin add github:iron-water/fufu-magpie
```

Then turn **Fufucode** on in Magpie's Agents page (or via CLI):

```powershell
magpie fufucode magpie
# aliases also work:
magpie fui magpie
magpie fufu magpie
magpie fumo magpie
```

Start Fufucode Desktop App or `fui` normally and pick any Magpie model inside Fufucode.

## Package

- Plugin name: `fufu-magpie`
- Agent id: `fufucode`
- Display name: `Fufucode`
- Aliases: `fui`, `fufu`, `fumo`, `fufucode-app`
- Detection: `bin: "fufucode"` and `dir: "$LOCALAPPDATA/Fufucode"` (detects Desktop App and FUI installations alike)
- Windows config: `$LOCALAPPDATA/Fufucode/settings.json`
- Format: `json`
- Mode: connect-only (`agent.model` intentionally omitted so switching models inside Fufucode never causes Magpie to mark Fufucode as disconnected)
- Settings: `thinking` (`thinkingLevel`: `off` / `low` / `medium` / `high` / `xhigh` / `max`)
- Magpie manifest: `"magpie": { "agent": "./fufucode.agent.js" }`

`connect()` writes `endpoint` with:

- `version`: `1`, so a newly created Fufucode settings file is not read as its legacy v0 format
- `providerName`: `Magpie`
- `baseUrl`: `gateway.v1`
- `apiKeyEnvironmentVariable`: `MAGPIE_API_KEY`
- `models`: every Magpie model id offered to Fufucode
- `api`: `openai-completions`

`connect()` intentionally omits `selectedModel` and `endpoint.modelId`, so Magpie catalog refreshes never overwrite the model you picked inside Fufucode.

The plugin has no launch wrapper and never writes API keys into `settings.json`. Start Fufucode Desktop App or `fui` normally: both read the shared `settings.json`; when it points at a same-machine loopback Magpie gateway and no explicit `MAGPIE_API_KEY` is stored, Fufucode uses Magpie's documented local gateway key (`magpie-fufucode`) so usage from both App and FUI is attributed to `fufucode` without shell wrappers or environment injection.

## Windows limitation

The config path intentionally uses `$LOCALAPPDATA/Fufucode/settings.json`, as required for the Windows Fufucode installation. It does not follow:

- non-Windows Fufucode data roots;
- `FUFUCODE_DATA_ROOT`;
- `--app-data` / `--data-root` overrides;
- FUI's presentation-only `<data root>/fui/settings.json`.

In those cases, adapt the plugin for the actual root or set the Windows root to `%LOCALAPPDATA%\Fufucode`.

Remote Magpie gateways still require a real key in Windows Credential Manager or in `MAGPIE_API_KEY`; the local fallback is never sent to a non-loopback endpoint.

## Test

From this directory:

```powershell
node --test
```

The package is self-contained and has no npm dependencies.
