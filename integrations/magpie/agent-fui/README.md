# Magpie agent plugin: FUI

This is a Magpie **agent plugin**, not a provider plugin and not an FUI plugin. Magpie's Agents page and CLI use it to select a Magpie model for FUI and write FUI's root `settings.json`.

## Package

- Agent id: `fui`
- Name: `FUI`
- Binary: `fui`
- Windows config: `$LOCALAPPDATA/Fufucode/settings.json`
- Format: `json`
- Model key: `selectedModel`
- Magpie manifest: `"magpie": { "agent": "./fui.agent.js" }`

`connect()` writes `endpoint` with:

- `version`: `1`, so a newly created FUI settings file is not read as its legacy v0 format
- `providerName`: `Magpie`
- `baseUrl`: `gateway.v1`
- `modelId`: the selected Magpie model id
- `apiKeyEnvironmentVariable`: `MAGPIE_API_KEY`
- `models`: every Magpie model id offered to FUI
- `api`: `openai-completions`

The launch wrapper receives `MAGPIE_API_KEY={key}` and `MAGPIE_GATEWAY_URL={v1}`. FUI resolves the endpoint key through `MAGPIE_API_KEY`; the endpoint's `baseUrl` remains the gateway address written by Magpie.

## Own / direct models

`own()` reads the existing manual `endpoint` and exposes its model ids as direct options:

- `openai-completions` -> OpenAI
- `openai-responses` -> OpenAI
- `anthropic-messages` -> Anthropic

This keeps genuinely manual Chat Completions, Responses, and Anthropic Messages configurations usable. An endpoint with provider name `Magpie` is the gateway's own managed endpoint and is deliberately not reported as a direct option.

## Windows limitation

The config path intentionally uses `$LOCALAPPDATA/Fufucode/settings.json`, as required for the Windows FUI installation. It does not follow:

- non-Windows FUI data roots;
- `FUFUCODE_DATA_ROOT`;
- FUI's `--data-root` option;
- FUI's presentation-only `<data root>/fui/settings.json`.

In those cases, install or adapt the plugin for the actual root, or set the Windows root to `%LOCALAPPDATA%\Fufucode`.

The shell integration supplied by Magpie for this agent is what provides `MAGPIE_API_KEY`. Starting `fui.exe` directly while it is connected to Magpie requires that environment variable to be present separately.

## Test

From this directory:

```powershell
node --test
```

The package is self-contained and has no npm dependencies.
