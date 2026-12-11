// Fufucode Desktop App, FUI, and CLI share one root FUMO settings file:
// $LOCALAPPDATA/Fufucode/settings.json. (fui/settings.json only holds FUI presentation settings.)
// Leaving agent.model unset makes this a connect-only plugin: Magpie manages the
// gateway endpoint, available model list, and default thinking level, while the
// user switches models freely inside Fufucode without breaking Magpie's connected state.
export const agent = {
  id: "fufucode",
  name: "Fufucode",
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
