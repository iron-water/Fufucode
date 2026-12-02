export const NATIVE_HOST_NAME = "sh.fufucode.browser";
export const FIXED_EXTENSION_ID = "lpcjnbacienfhnhbkbnjhhnglhedofgm";
export const DEFAULT_LOCAL_PORT = 54321;

export const STORAGE_KEYS = {
  remoteHosts: "fufucode.remoteHosts.v2",
  activeTarget: "fufucode.activeTarget.v2",
  shortcuts: "fufucode.shortcuts.v2",
  sensitiveDomains: "fufucode.sensitiveDomains.v2",
  teachNarration: "fufucode.teachNarration.v2",
  siteSuggestions: "fufucode.siteSuggestions.v2",
  preferences: "fufucode.preferences.v2",
  tabGroupsState: "fufucode.tabGroupsState.v2",
  activePanelTab: "fufucode.panelUiState.v2"
} as const;

export const DEFAULT_SENSITIVE_DOMAIN_PATTERNS = [
  "paypal.com",
  "stripe.com",
  "checkout.stripe.com",
  "alipay.com",
  "pay.weixin.qq.com",
  "tenpay.com",
  "unionpay.com",
  "accounts.google.com",
  "login.microsoftonline.com",
  "console.aws.amazon.com",
  "portal.azure.com",
  "console.cloud.google.com",
  "dash.cloudflare.com",
  "*bank*",
  "*.gov",
  "*.gov.*"
];

export const SENSITIVE_ACTION_KEYWORDS = [
  "submit",
  "checkout",
  "pay",
  "purchase",
  "order",
  "delete",
  "remove",
  "destroy",
  "transfer",
  "revoke",
  "drop",
  "confirm"
];
