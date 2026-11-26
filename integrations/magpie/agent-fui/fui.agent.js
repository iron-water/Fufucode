// FUI keeps its active model and compatible endpoint in the root settings file
// used by FUMO. fui/settings.json is only FUI's presentation settings.
export const agent = {
  id: "fui",
  name: "FUI",
  bin: "fui",
  config: "$LOCALAPPDATA/Fufucode/settings.json",
  format: "json",
  model: "selectedModel",
  launch: {
    env: {
      MAGPIE_API_KEY: "{key}",
      MAGPIE_GATEWAY_URL: "{v1}"
    }
  },
  notice: "FUI reads settings.json when it starts: restart FUI to use the new model.",
}

const MAGPIE_PROVIDER = "Magpie"
const OPENAI_CHAT = "openai-completions"

const uniqueModelIds = (models, current) => {
  const ids = []
  const seen = new Set()
  for (const model of models ?? []) {
    const id = typeof model?.id === "string" ? model.id.trim() : ""
    if (!id || seen.has(id)) continue
    seen.add(id)
    ids.push(id)
  }
  const currentId = typeof current?.id === "string" ? current.id.trim() : ""
  if (currentId && !seen.has(currentId)) ids.push(currentId)
  return ids
}

export function connect({ gateway, model, models }) {
  const baseUrl = typeof gateway?.v1 === "string" ? gateway.v1.trim() : ""
  const modelId = typeof model?.id === "string" ? model.id.trim() : ""
  if (!baseUrl) throw new Error("Magpie did not provide gateway.v1")
  if (!modelId) throw new Error("Magpie did not provide model.id")

  return {
    version: 1,
    endpoint: {
      providerName: MAGPIE_PROVIDER,
      baseUrl,
      modelId,
      apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
      models: uniqueModelIds(models, model),
      api: OPENAI_CHAT
    }
  }
}

const directForProtocol = (api) => {
  switch (String(api ?? "").toLowerCase()) {
    case "":
    case OPENAI_CHAT:
    case "openai-responses":
      return "OpenAI"
    case "anthropic-messages":
      return "Anthropic"
    default:
      return ""
  }
}

const uniqueStrings = (values) => {
  const out = []
  const seen = new Set()
  for (const value of values) {
    if (typeof value !== "string") continue
    const id = value.trim()
    if (!id || seen.has(id)) continue
    seen.add(id)
    out.push(id)
  }
  return out
}

export function own({ config, model }) {
  const endpoint = config?.endpoint
  if (!endpoint || typeof endpoint !== "object") return []

  const providerName = String(endpoint.providerName ?? "").trim()
  if (providerName.toLowerCase() === MAGPIE_PROVIDER.toLowerCase()) return []

  const direct = directForProtocol(endpoint.api)
  if (!direct) return []

  const ids = uniqueStrings([
    ...(Array.isArray(endpoint.models) ? endpoint.models : []),
    endpoint.modelId,
    model
  ])

  return ids
    .map((id) => ({ value: id, model: id, direct }))
    .sort((a, b) => (a.value < b.value ? -1 : a.value > b.value ? 1 : 0))
}

// Magpie runs agent modules in moejs. These helpers are exportable for Node's
// test runner without registering another Magpie plugin or agent.
export const _internal = {
  directForProtocol,
  uniqueModelIds,
  uniqueStrings
}
