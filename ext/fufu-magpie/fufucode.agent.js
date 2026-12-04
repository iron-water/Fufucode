// Fufucode Desktop App, FUI, and CLI share one root FUMO settings file:
// $LOCALAPPDATA/Fufucode/settings.json. (fui/settings.json only holds FUI presentation settings.)
export const agent = {
  id: "fufucode",
  name: "Fufucode",
  aliases: ["fui", "fufu", "fumo", "fufucode-app"],
  bin: "fufucode",
  dir: "$LOCALAPPDATA/Fufucode",
  config: "$LOCALAPPDATA/Fufucode/settings.json",
  format: "json",
  model: "selectedModel",
  ua: ["fufucode", "fui", "fumo"],
  notice: "Fufucode App and FUI share this settings file. Restart running instances to pick up the new model.",
  settings: [
    {
      key: "thinking",
      label: "Thinking level",
      labels: { zh: "思考等级", "zh-TW": "思考等級" },
      hint: "Default reasoning effort written to Fufucode's thinkingLevel",
      hints: { zh: "写入 Fufucode 共享 settings.json 的默认推理强度" },
      type: "choice",
      default: "off",
      path: "thinkingLevel",
      options: [
        { value: "off", label: "Off", labels: { zh: "关闭" } },
        { value: "low", label: "Low", labels: { zh: "低" } },
        { value: "medium", label: "Medium", labels: { zh: "中" } },
        { value: "high", label: "High", labels: { zh: "高" } },
        { value: "xhigh", label: "Extra High", labels: { zh: "很高" } },
        { value: "max", label: "Max", labels: { zh: "最高" } }
      ]
    }
  ]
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

const normalizeEndpointModel = (model, providerName, knownIds) => {
  if (typeof model !== "string") return ""
  const trimmed = model.trim()
  if (!trimmed || !providerName) return trimmed
  const prefix = `${providerName}/`
  if (trimmed.toLowerCase().startsWith(prefix.toLowerCase())) {
    const stripped = trimmed.slice(prefix.length)
    if (stripped && knownIds.includes(stripped)) return stripped
  }
  return trimmed
}

export function own({ config, model }) {
  const endpoint = config?.endpoint
  if (!endpoint || typeof endpoint !== "object") return []

  const providerName = String(endpoint.providerName ?? "").trim()
  if (providerName.toLowerCase() === MAGPIE_PROVIDER.toLowerCase()) return []

  const direct = directForProtocol(endpoint.api)
  if (!direct) return []

  const endpointIds = uniqueStrings([
    ...(Array.isArray(endpoint.models) ? endpoint.models : []),
    endpoint.modelId
  ])
  const normalizedCurrent = normalizeEndpointModel(model, providerName, endpointIds)
  const ids = uniqueStrings([...endpointIds, normalizedCurrent])

  return ids
    .map((id) => ({ value: id, model: id, direct }))
    .sort((a, b) => (a.value < b.value ? -1 : a.value > b.value ? 1 : 0))
}

// Magpie runs agent modules in moejs. These helpers are exportable for Node's
// test runner without registering another Magpie plugin or agent.
export const _internal = {
  directForProtocol,
  normalizeEndpointModel,
  uniqueModelIds,
  uniqueStrings
}
