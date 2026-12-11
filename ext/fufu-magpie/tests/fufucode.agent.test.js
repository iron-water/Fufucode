import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { dirname, join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"

import { _internal, agent, connect } from "../fufucode.agent.js"

const root = dirname(dirname(fileURLToPath(import.meta.url)))

test("package declares the unified fufu-magpie connect-only agent plugin, icon, and entry file", () => {
  const manifest = JSON.parse(readFileSync(join(root, "package.json"), "utf8"))
  assert.equal(manifest.name, "fufu-magpie")
  assert.equal(manifest.version, "0.3.1")
  assert.equal(manifest.type, "module")
  assert.equal(manifest.main, undefined)
  assert.equal(manifest.exports, undefined)
  assert.equal(manifest.magpie?.agent, "./fufucode.agent.js")
  assert.equal(manifest.magpie?.icon, agent.icon)
  assert.equal(manifest.repository?.url, "git+https://github.com/iron-water/fufu-magpie.git")
})

test("agent and manifest expose a valid inline JPEG data URI icon within Magpie limits", () => {
  assert.equal(typeof agent.icon, "string")
  assert.ok(agent.icon.startsWith("data:image/jpeg;base64,"))
  const raw = Buffer.from(agent.icon.slice("data:image/jpeg;base64,".length), "base64")
  assert.ok(raw.length > 1000 && raw.length < 1024 * 1024)
  assert.equal(raw[0], 0xff)
  assert.equal(raw[1], 0xd8)
  assert.equal(raw[2], 0xff)
})

test("agent metadata configures connect-only wiring over Fufucode shared settings", () => {
  assert.equal(agent.id, "fufucode")
  assert.equal(agent.name, "Fufucode")
  assert.deepEqual(agent.aliases, ["fui", "fufu", "fumo", "fufucode-app"])
  assert.equal(agent.bin, "fufucode")
  assert.equal(agent.dir, "$LOCALAPPDATA/Fufucode")
  assert.equal(agent.config, "$LOCALAPPDATA/Fufucode/settings.json")
  assert.equal(agent.format, "json")
  assert.equal(agent.model, undefined)
  assert.equal(agent.startup, undefined)
  assert.equal(agent.launch, undefined)
  assert.deepEqual(agent.ua, ["fufucode", "fui", "fumo"])
  assert.equal(agent.settings.length, 1)
  assert.equal(agent.settings[0].key, "thinking")
  assert.equal(agent.settings[0].path, "thinkingLevel")
  assert.equal(agent.settings[0].type, "choice")
  assert.equal(agent.settings[0].default, "off")
  assert.deepEqual(
    agent.settings[0].options.map((o) => o.value),
    ["off", "low", "medium", "high", "xhigh", "max"]
  )
})

test("connect writes the Magpie gateway endpoint and model list without locking modelId or selectedModel", () => {
  const patch = connect({
    gateway: {
      url: "http://127.0.0.1:3425",
      v1: "http://127.0.0.1:3425/v1",
      key: "magpie-fufucode"
    },
    models: [
      { id: "anthropic/claude-sonnet-4-6" },
      { id: "openai/gpt-5.4" },
      { id: "group/auto-fast" }
    ]
  })

  assert.deepEqual(patch, {
    version: 1,
    endpoint: {
      providerName: "Magpie",
      baseUrl: "http://127.0.0.1:3425/v1",
      apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
      models: [
        "anthropic/claude-sonnet-4-6",
        "openai/gpt-5.4",
        "group/auto-fast"
      ],
      api: "openai-completions"
    }
  })
  assert.equal("selectedModel" in patch, false)
  assert.equal("modelId" in patch.endpoint, false)
  assert.equal(JSON.stringify(patch).includes("magpie-fufucode"), false)
})

test("connect preserves model order, trims values, and removes duplicates or blanks", () => {
  const patch = connect({
    gateway: { v1: " http://127.0.0.1:3425/v1 " },
    models: [
      { id: "first/model" },
      { id: " first/model " },
      { id: "   " },
      null,
      { id: "second/model" }
    ]
  })

  assert.equal(patch.endpoint.baseUrl, "http://127.0.0.1:3425/v1")
  assert.deepEqual(patch.endpoint.models, [
    "first/model",
    "second/model"
  ])
})

test("connect rejects missing gateway.v1 or empty model catalog", () => {
  assert.throws(
    () => connect({ gateway: {}, models: [{ id: "a/b" }] }),
    /gateway\.v1/
  )
  assert.throws(
    () => connect({ gateway: { v1: "http://127.0.0.1:3425/v1" }, models: [] }),
    /any models/
  )
  assert.throws(
    () => connect({ gateway: { v1: "http://127.0.0.1:3425/v1" }, models: [{ id: "   " }] }),
    /any models/
  )
})

test("internal helper is pure and tolerates missing model lists", () => {
  assert.deepEqual(_internal.uniqueModelIds(null), [])
  assert.deepEqual(_internal.uniqueModelIds(undefined), [])
  assert.deepEqual(_internal.uniqueModelIds([{ id: " a/b " }, { id: "a/b" }, { id: "c/d" }]), ["a/b", "c/d"])
})
