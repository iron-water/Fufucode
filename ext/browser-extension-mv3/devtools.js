"use strict";
(() => {
  // src/devtools/devtools.ts
  chrome.devtools.panels.create(
    "FuFuCode",
    "icons/icon-32.png",
    "devtools-panel.html"
  );
})();
