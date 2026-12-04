# fufu-magpie

A [Magpie](https://usemagpie.ai) **agent plugin** for **[Fufucode](https://github.com/iron-water/Fufucode)** (covering both **Fufucode Desktop App** and **FUI**, which share the same FUMO core and root `settings.json`).

Magpie's Agents page and CLI use this plugin to pick a Magpie model and default thinking level for Fufucode, and write Fufucode's shared root `settings.json`.

## Install

From Magpie **Plugins → Discover → Unofficial · GitHub**, or:

```powershell
magpie plugin add github:iron-water/fufu-magpie
```

Then pick a model for **Fufucode** on Magpie's Agents page or via CLI:

```powershell
magpie fufucode <model>
# aliases also work:
magpie fui <model>
magpie fufu <model>
magpie fumo <model>
```

Start Fufucode Desktop App or `fui` normally.

## Package

- Plugin name: `fufu-magpie`
- Agent id: `fufucode`
- Display name: `Fufucode`
- Aliases: `fui`, `fufu`, `fumo`, `fufucode-app`
- Detection: `bin: "fufucode"` and `dir: "$LOCALAPPDATA/Fufucode"` (detects Desktop App and FUI installations alike)
- Windows config: `$LOCALAPPDATA/Fufucode/settings.json`
- Format: `json`
- Model key: `selectedModel`
- Settings: `thinking` (`thinkingLevel`: `off` / `low` / `medium` / `high` / `xhigh` / `max`)
- Magpie manifest: `"magpie": { "agent": "./fufucode.agent.js" }`

`connect()` writes `endpoint` with:

- `version`: `1`, so a newly created Fufucode settings file is not read as its legacy v0 format
- `providerName`: `Magpie`
- `baseUrl`: `gateway.v1`
- `modelId`: the selected Magpie model id
- `apiKeyEnvironmentVariable`: `MAGPIE_API_KEY`
- `models`: every Magpie model id offered to Fufucode
- `api`: `openai-completions`

The plugin has no launch wrapper and never writes API keys into `settings.json`. Start Fufucode Desktop App or `fui` normally: both read the shared `settings.json`; when it points at a same-machine loopback Magpie gateway and no explicit `MAGPIE_API_KEY` is stored, Fufucode uses Magpie's documented local gateway key (`magpie-fufucode`) so usage from both App and FUI is attributed to `fufucode` without shell wrappers or environment injection.

## Own / direct models

`own()` reads the existing manual `endpoint` and exposes its model ids as direct options:

- `openai-completions` -> OpenAI
- `openai-responses` -> OpenAI
- `anthropic-messages` -> Anthropic

This keeps genuinely manual Chat Completions, Responses, and Anthropic Messages configurations usable. An endpoint with provider name `Magpie` is the gateway's own managed endpoint and is deliberately not reported as a direct option.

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
