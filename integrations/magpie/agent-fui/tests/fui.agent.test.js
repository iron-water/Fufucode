import assert from "node:assert/strict"
import { readFile } from "node:fs/promises"
import test from "node:test"

import { _internal, agent, connect, own } from "../fui.agent.js"

const gateway = {
  url: "http://127.0.0.1:3425",
  v1: "http://127.0.0.1:3425/v1",
  key: "fui-gateway-key"
}

test("package declares an agent plugin and the FUI entry file", async () => {
  const manifest = JSON.parse(await readFile(new URL("../package.json", import.meta.url), "utf8"))
  assert.equal(manifest.type, "module")
  assert.deepEqual(manifest.magpie, { agent: "./fui.agent.js" })
  assert.equal(manifest.main, undefined)
  assert.equal(manifest.exports, undefined)
  assert.ok(manifest.files.includes("fui.agent.js"))
  assert.ok(manifest.files.includes("README.md"))
})

test("agent metadata matches FUI's root settings schema", () => {
  assert.equal(agent.id, "fui")
  assert.equal(agent.name, "FUI")
  assert.equal(agent.bin, "fui")
  assert.equal(agent.config, "$LOCALAPPDATA/Fufucode/settings.json")
  assert.equal(agent.format, "json")
  assert.equal(agent.model, "selectedModel")
  assert.deepEqual(agent.launch.env, {
    MAGPIE_API_KEY: "{key}",
    MAGPIE_GATEWAY_URL: "{v1}"
  })
})

test("connect writes the Magpie gateway endpoint and every model id", () => {
  const result = connect({
    gateway,
    model: { id: "auto/deepseek-v4.1-flash" },
    models: [
      { id: "auto/deepseek-v4.1-flash" },
      { id: "codex/gpt-6.1-sol" },
      { id: "claude/claude-opus-5-5" }
    ]
  })

  assert.deepEqual(result, {
    version: 1,
    endpoint: {
      providerName: "Magpie",
      baseUrl: gateway.v1,
      modelId: "auto/deepseek-v4.1-flash",
      apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
      models: [
        "auto/deepseek-v4.1-flash",
        "codex/gpt-6.1-sol",
        "claude/claude-opus-5-5"
      ],
      api: "openai-completions"
    }
  })
})

test("connect keeps model order, removes duplicates, and includes the selected model", () => {
  const result = connect({
    gateway,
    model: { id: "group/swe-2" },
    models: [
      { id: "zcode/GLM-5.3" },
      { id: "zcode/GLM-5.3" },
      { id: "" },
      {},
      { id: "auto/deepseek-v4.1-flash" }
    ]
  })

  assert.deepEqual(result.endpoint.models, [
    "zcode/GLM-5.3",
    "auto/deepseek-v4.1-flash",
    "group/swe-2"
  ])
})

test("connect rejects incomplete Magpie input", () => {
  assert.throws(() => connect({ model: { id: "x" }, models: [] }), /gateway\.v1/)
  assert.throws(() => connect({ gateway, model: {}, models: [] }), /model\.id/)
})

test("openai chat and responses map to direct OpenAI models", () => {
  for (const api of [undefined, "", "openai-completions", "openai-responses"]) {
    const result = own({
      config: {
        endpoint: {
          providerName: "Manual OpenAI",
          modelId: "gpt-5.5",
          models: ["gpt-5.5", "gpt-6.1"],
          api
        }
      }
    })
    assert.deepEqual(result, [
      { value: "gpt-5.5", model: "gpt-5.5", direct: "OpenAI" },
      { value: "gpt-6.1", model: "gpt-6.1", direct: "OpenAI" }
    ])
  }
})

test("anthropic messages map to direct Anthropic models", () => {
  const result = own({
    config: {
      endpoint: {
        providerName: "Manual Anthropic",
        modelId: "claude-opus-5-5",
        models: ["claude-opus-5-5", "claude-sonnet-5-5"],
        api: "anthropic-messages"
      }
    }
  })

  assert.deepEqual(result, [
    { value: "claude-opus-5-5", model: "claude-opus-5-5", direct: "Anthropic" },
    { value: "claude-sonnet-5-5", model: "claude-sonnet-5-5", direct: "Anthropic" }
  ])
})

test("own falls back to endpoint.modelId and the current model", () => {
  const result = own({
    config: {
      endpoint: {
        providerName: "Manual",
        api: "openai-completions",
        modelId: "manual/primary"
      }
    },
    model: "manual/secondary"
  })

  assert.deepEqual(result, [
    { value: "manual/primary", model: "manual/primary", direct: "OpenAI" },
    { value: "manual/secondary", model: "manual/secondary", direct: "OpenAI" }
  ])
})

test("own deduplicates ids and returns nothing for missing, Magpie, or unknown endpoints", () => {
  assert.deepEqual(own({}), [])
  assert.deepEqual(own({ config: {} }), [])
  assert.deepEqual(own({
    config: { endpoint: { providerName: "magpie", api: "openai-completions", modelId: "x" } }
  }), [])
  assert.deepEqual(own({
    config: { endpoint: { providerName: "MAGPIE", api: "anthropic-messages", modelId: "x" } }
  }), [])
  assert.deepEqual(own({
    config: { endpoint: { providerName: "unknown", api: "gemini", modelId: "x" } }
  }), [])
  assert.deepEqual(own({
    config: {
      endpoint: {
        providerName: "Manual",
        api: "openai-completions",
        modelId: "same",
        models: ["same", " same ", "", "other"]
      }
    }
  }), [
    { value: "other", model: "other", direct: "OpenAI" },
    { value: "same", model: "same", direct: "OpenAI" }
  ])
})

test("internal helpers are pure and tolerate missing model lists", () => {
  assert.deepEqual(_internal.uniqueModelIds(undefined, { id: "only" }), ["only"])
  assert.deepEqual(_internal.uniqueStrings(["a", "a", null, " b "]), ["a", "b"])
  assert.equal(_internal.directForProtocol("ANTHROPIC-MESSAGES"), "Anthropic")
})
