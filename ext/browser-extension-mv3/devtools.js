"use strict";
(() => {
  // src/devtools/devtools.ts
  chrome.devtools.panels.create(
    "Fufucode",
    "icons/icon-32.png",
    "devtools-panel.html"
  );
})();
