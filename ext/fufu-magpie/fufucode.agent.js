// Fufucode Desktop App, FUI, and CLI share one root FUMO settings file:
// $LOCALAPPDATA/Fufucode/settings.json. (fui/settings.json only holds FUI presentation settings.)
// Leaving agent.model unset makes this a connect-only plugin: Magpie manages the
// gateway endpoint, available model list, and default thinking level, while the
// user switches models freely inside Fufucode without breaking Magpie's connected state.
const AGENT_ICON = "data:image/jpeg;base64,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"

export const agent = {
  id: "fufucode",
  name: "Fufucode",
  icon: AGENT_ICON,
  aliases: ["fui", "fufu", "fumo", "fufucode-app"],
  bin: "fufucode",
  dir: "$LOCALAPPDATA/Fufucode",
  config: "$LOCALAPPDATA/Fufucode/settings.json",
  format: "json",
  ua: ["fufucode", "fui", "fumo"],
  notice: "Fufucode App and FUI share this settings file. Pick models inside Fufucode; restart running instances if the gateway changed.",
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

const uniqueModelIds = (models) => {
  const ids = []
  const seen = new Set()
  for (const model of models ?? []) {
    const id = typeof model?.id === "string" ? model.id.trim() : ""
    if (!id || seen.has(id)) continue
    seen.add(id)
    ids.push(id)
  }
  return ids
}

export function connect({ gateway, models }) {
  const baseUrl = typeof gateway?.v1 === "string" ? gateway.v1.trim() : ""
  if (!baseUrl) throw new Error("Magpie did not provide gateway.v1")

  const ids = uniqueModelIds(models)
  if (ids.length === 0) throw new Error("Magpie did not provide any models")

  return {
    version: 1,
    endpoint: {
      providerName: MAGPIE_PROVIDER,
      baseUrl,
      apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
      models: ids,
      api: OPENAI_CHAT
    }
  }
}

// Magpie runs agent modules in moejs. These helpers are exportable for Node's
// test runner without registering another Magpie plugin or agent.
export const _internal = {
  uniqueModelIds
}
