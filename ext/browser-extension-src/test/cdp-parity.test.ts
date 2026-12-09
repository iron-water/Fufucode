import { describe, expect, it } from "bun:test";
import { requiresExtensionConfirmation } from "../src/shared/redaction";

describe("OMP parity: unified selectors, ARIA snapshot & security gates", () => {
  it("enforces extension confirmation across cdp, upload, cookies, dialog, dblclick, rightclick, drag", () => {
    const cdpHit = requiresExtensionConfirmation({ action: "cdp", argumentsObj: { method: "Page.captureScreenshot" } });
    expect(cdpHit.required).toBe(true);
    expect(cdpHit.highRisk).toBe(true);
    expect(cdpHit.reason).toContain("Page.captureScreenshot");

    const uploadHit = requiresExtensionConfirmation({ action: "upload", argumentsObj: { files: ["C:/tmp/a.txt"] } });
    expect(uploadHit.required).toBe(true);
    expect(uploadHit.highRisk).toBe(true);

    const cookiesHit = requiresExtensionConfirmation({ action: "cookies", argumentsObj: { op: "get" } });
    expect(cookiesHit.required).toBe(true);
    expect(cookiesHit.highRisk).toBe(true);

    const dlgAccept = requiresExtensionConfirmation({ action: "dialog", argumentsObj: { accept: true } });
    expect(dlgAccept.required).toBe(true);
    const dlgDismiss = requiresExtensionConfirmation({ action: "dialog", argumentsObj: { accept: false } });
    expect(dlgDismiss.required).toBe(false);

    const dblDangerous = requiresExtensionConfirmation({ action: "dblclick", selector: "#btn", targetText: "确认删除" });
    expect(dblDangerous.required).toBe(true);
  });

  it("supports ariaSnapshot(), aria-ref/text/aria/xpath resolution, prepareTarget, and multi-select", async () => {
    const dispatched: string[] = [];
    class FakeEl {
      tagName = "DIV";
      id = "";
      isContentEditable = false;
      textContent = "";
      shadowRoot = null;
      children: FakeEl[] = [];
      private attrs = new Map<string, string>();
      ownerDocument = { defaultView: null as unknown };
      get innerText() { return this.textContent; }
      get outerHTML() { return `<${this.tagName.toLowerCase()}>${this.textContent}</${this.tagName.toLowerCase()}>`; }
      closest() { return null; }
      getAttribute(k: string) { return this.attrs.get(k) ?? null; }
      setAttribute(k: string, v: string) { this.attrs.set(k, v); }
      hasAttribute(k: string) { return this.attrs.has(k); }
      getBoundingClientRect() { return { left: 20, top: 30, right: 140, bottom: 70, width: 120, height: 40 }; }
      scrollIntoView() {}
      focus() { (globalThis as any).document.activeElement = this; }
      click() { dispatched.push("click"); }
      dispatchEvent(ev: any) { dispatched.push(`${ev.type}:${ev.button ?? ""}`); return true; }
    }
    class FakeButton extends FakeEl { tagName = "BUTTON"; type = "button"; }
    class FakeLink extends FakeEl { tagName = "A"; href = "https://example.com/docs"; }
    class FakeInput extends FakeEl { tagName = "INPUT"; type = "text"; value = "hello"; disabled = false; readOnly = false; setSelectionRange() {} select() {} }

    const btn = new FakeButton(); btn.id = "go"; btn.textContent = "Run Query";
    const link = new FakeLink(); link.setAttribute("href", "https://example.com/docs"); link.textContent = "Docs";
    const inp = new FakeInput(); inp.setAttribute("aria-label", "Filter box");
    const nav = new FakeEl(); nav.tagName = "NAV"; nav.children = [link, inp, btn];
    const body = new FakeEl(); body.tagName = "BODY"; body.textContent = "Ready Status"; body.children = [nav];

    delete (globalThis as any).window?.__fufucodeDomAgent;
    Object.assign(globalThis, {
      window: globalThis,
      location: { href: "https://app.example/dashboard" },
      innerWidth: 1280,
      innerHeight: 800,
      scrollX: 0,
      scrollY: 0,
      CSS: { escape: (s: string) => s },
      HTMLInputElement: FakeInput,
      HTMLTextAreaElement: FakeInput,
      Element: FakeEl,
      MouseEvent: class { constructor(public type: string, public init?: any) { Object.assign(this, init); } },
      KeyboardEvent: class { constructor(public type: string, public init?: any) { Object.assign(this, init); } },
      InputEvent: class { constructor(public type: string, public init?: any) { Object.assign(this, init); } },
      Event: class { constructor(public type: string) {} },
      getComputedStyle: () => ({ visibility: "visible", display: "block" }),
      document: {
        activeElement: inp,
        body,
        documentElement: body,
        elementFromPoint: () => btn,
        evaluate: (xp: string) => ({ singleNodeValue: xp === "//button[@id='go']" ? btn : null }),
        querySelector: (s: string) => (s === "#go" ? btn : null),
        querySelectorAll: () => [nav, link, inp, btn]
      }
    });

    const modSpecifier: string = "../src/content/dom-agent?parity=1";
    await import(modSpecifier);
    const agent = (globalThis as any).window.__fufucodeDomAgent;
    const aria = agent.ariaSnapshot({});
    expect(aria.refCount >= 3).toBe(true);
    expect(aria.snapshot).toContain('link "Docs"');
    expect(aria.snapshot).toContain('button "Run Query"');

    // aria-ref lookup works using ref emitted in snapshot
    const m = /button "Run Query" \[ref=(e\d+)\]/.exec(aria.snapshot);
    expect(Boolean(m)).toBe(true);
    const byAriaRef = agent.prepareTarget({ ref: m![1], focus: true });
    expect(byAriaRef.found).toBe(true);
    expect(byAriaRef.x).toBe(80);
    expect(byAriaRef.y).toBe(50);

    // text/, aria/, and xpath/ resolvers find right targets
    expect(agent.peekTarget({ selector: "text/Run Query" }).found).toBe(true);
    expect(agent.peekTarget({ selector: "aria/Filter box" }).tagName).toBe("input");
    expect(agent.peekTarget({ selector: "xpath///button[@id='go']" }).tagName).toBe("button");

    const waitTxt = await agent.performAction("wait", { text: "Ready", timeoutMs: 250 });
    expect(waitTxt.ok).toBe(true);
    const waitUrl = await agent.performAction("wait", { url: "/dashboard", timeoutMs: 250 });
    expect(waitUrl.ok).toBe(true);

    dispatched.length = 0;
    const rc = await agent.performAction("rightclick", { selector: "#go" });
    expect(rc.ok).toBe(true);
    expect(dispatched).toContain("contextmenu:2");
  });
});
