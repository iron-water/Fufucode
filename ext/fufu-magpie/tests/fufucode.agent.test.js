import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { dirname, join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"

import { _internal, agent, connect, own } from "../fufucode.agent.js"

const root = dirname(dirname(fileURLToPath(import.meta.url)))

test("package declares the unified fufu-magpie agent plugin and entry file", () => {
  const manifest = JSON.parse(readFileSync(join(root, "package.json"), "utf8"))
  assert.equal(manifest.name, "fufu-magpie")
  assert.equal(manifest.type, "module")
  assert.equal(manifest.main, undefined)
  assert.equal(manifest.exports, undefined)
  assert.deepEqual(manifest.magpie, { agent: "./fufucode.agent.js" })
  assert.equal(manifest.repository?.url, "git+https://github.com/iron-water/fufu-magpie.git")
})

test("agent metadata covers Fufucode Desktop App and FUI via their shared settings schema", () => {
  assert.equal(agent.id, "fufucode")
  assert.equal(agent.name, "Fufucode")
  assert.deepEqual(agent.aliases, ["fui", "fufu", "fumo", "fufucode-app"])
  assert.equal(agent.bin, "fufucode")
  assert.equal(agent.dir, "$LOCALAPPDATA/Fufucode")
  assert.equal(agent.config, "$LOCALAPPDATA/Fufucode/settings.json")
  assert.equal(agent.format, "json")
  assert.equal(agent.model, "selectedModel")
  assert.deepEqual(agent.ua, ["fufucode", "fui", "fumo"])
  assert.equal(agent.launch, undefined)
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

test("connect writes the Magpie gateway endpoint and every model id", () => {
  const patch = connect({
    gateway: {
      url: "http://127.0.0.1:3425",
      v1: "http://127.0.0.1:3425/v1",
      key: "magpie-fufucode"
    },
    model: { id: "anthropic/claude-sonnet-4-6" },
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
      modelId: "anthropic/claude-sonnet-4-6",
      apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
      models: [
        "anthropic/claude-sonnet-4-6",
        "openai/gpt-5.4",
        "group/auto-fast"
      ],
      api: "openai-completions"
    }
  })
  assert.equal(JSON.stringify(patch).includes("magpie-fufucode"), false)
})

test("connect keeps model order, removes duplicates, and includes the selected model", () => {
  const patch = connect({
    gateway: { v1: " http://127.0.0.1:3425/v1 " },
    model: { id: "custom/picked" },
    models: [
      { id: "first/model" },
      { id: "first/model" },
      { id: "   " },
      { id: "second/model" }
    ]
  })

  assert.equal(patch.endpoint.baseUrl, "http://127.0.0.1:3425/v1")
  assert.equal(patch.endpoint.modelId, "custom/picked")
  assert.deepEqual(patch.endpoint.models, [
    "first/model",
    "second/model",
    "custom/picked"
  ])
})

test("connect rejects incomplete Magpie input", () => {
  assert.throws(
    () => connect({ gateway: {}, model: { id: "a/b" }, models: [] }),
    /gateway\.v1/
  )
  assert.throws(
    () => connect({ gateway: { v1: "http://127.0.0.1:3425/v1" }, model: {}, models: [] }),
    /model\.id/
  )
})

test("openai chat and responses map to direct OpenAI models", () => {
  const chat = own({
    config: {
      endpoint: {
        providerName: "openai",
        baseUrl: "https://api.openai.com/v1",
        modelId: "gpt-5.4",
        models: ["gpt-5.4", "gpt-5-mini"],
        api: "openai-completions"
      }
    },
    model: "gpt-5.4"
  })
  assert.deepEqual(chat, [
    { value: "gpt-5-mini", model: "gpt-5-mini", direct: "OpenAI" },
    { value: "gpt-5.4", model: "gpt-5.4", direct: "OpenAI" }
  ])

  const responses = own({
    config: {
      endpoint: {
        providerName: "custom-openai",
        modelId: "o4-mini",
        api: "openai-responses"
      }
    },
    model: ""
  })
  assert.deepEqual(responses, [
    { value: "o4-mini", model: "o4-mini", direct: "OpenAI" }
  ])
})

test("anthropic messages map to direct Anthropic models", () => {
  const options = own({
    config: {
      endpoint: {
        providerName: "anthropic",
        modelId: "claude-sonnet-4-6",
        models: ["claude-opus-4-6", "claude-sonnet-4-6"],
        api: "anthropic-messages"
      }
    },
    model: "claude-sonnet-4-6"
  })
  assert.deepEqual(options, [
    { value: "claude-opus-4-6", model: "claude-opus-4-6", direct: "Anthropic" },
    { value: "claude-sonnet-4-6", model: "claude-sonnet-4-6", direct: "Anthropic" }
  ])
})

test("own falls back to endpoint.modelId and strips legacy provider/ prefix duplicates", () => {
  const options = own({
    config: {
      endpoint: {
        providerName: "custom-chat",
        modelId: "qwen3-coder"
      }
    },
    model: "deepseek-reasoner"
  })
  assert.deepEqual(options, [
    { value: "deepseek-reasoner", model: "deepseek-reasoner", direct: "OpenAI" },
    { value: "qwen3-coder", model: "qwen3-coder", direct: "OpenAI" }
  ])

  const dedupedLegacy = own({
    config: {
      endpoint: {
        providerName: "deepseek",
        modelId: "deepseek-chat",
        models: ["deepseek-chat", "deepseek-reasoner"],
        api: "openai-completions"
      }
    },
    model: "deepseek/deepseek-chat"
  })
  assert.deepEqual(dedupedLegacy, [
    { value: "deepseek-chat", model: "deepseek-chat", direct: "OpenAI" },
    { value: "deepseek-reasoner", model: "deepseek-reasoner", direct: "OpenAI" }
  ])
})

test("own deduplicates ids and returns nothing for missing, Magpie, or unknown endpoints", () => {
  assert.deepEqual(own({ config: {}, model: "gpt-5" }), [])
  assert.deepEqual(own({ config: { endpoint: null }, model: "gpt-5" }), [])
  assert.deepEqual(own({
    config: { endpoint: { providerName: "magpie", api: "openai-completions", modelId: "x" } }
  }), [])
  assert.deepEqual(own({
    config: { endpoint: { providerName: "MAGPIE", api: "anthropic-messages", modelId: "x" } }
  }), [])
  assert.deepEqual(own({
    config: { endpoint: { providerName: "other", api: "unknown-wire", modelId: "x" } }
  }), [])
})

test("internal helpers are pure and tolerate missing model lists", () => {
  assert.equal(_internal.directForProtocol(undefined), "OpenAI")
  assert.equal(_internal.directForProtocol("anthropic-messages"), "Anthropic")
  assert.equal(_internal.directForProtocol("weird"), "")
  assert.deepEqual(_internal.uniqueModelIds(null, { id: "only/one" }), ["only/one"])
  assert.deepEqual(_internal.uniqueStrings([" a ", "a", "", null, "b"]), ["a", "b"])
  assert.equal(_internal.normalizeEndpointModel("openai/gpt-5", "openai", ["gpt-5"]), "gpt-5")
  assert.equal(_internal.normalizeEndpointModel("other/gpt-5", "openai", ["gpt-5"]), "other/gpt-5")
})
