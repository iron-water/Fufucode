import { describe, expect, it } from "bun:test";
import { requiresExtensionConfirmation, redactHeaders, redactText, redactUrl } from "../src/shared/redaction";

describe("dom-agent 16-action contract & extended confirmation rules", () => {
  it("requiresExtensionConfirmation catches submit buttons, hidden risky ref text & sensitive domains", () => {
    expect(requiresExtensionConfirmation({ action: "click", selector: "#btn", targetText: "下一页" }).required).toBe(false);

    const submitHit = requiresExtensionConfirmation({
      action: "click",
      url: "https://shop.example/cart",
      targetType: "submit",
      isSubmitLike: true,
      targetText: "Go"
    });
    expect(submitHit.required).toBe(true);
    expect(submitHit.highRisk).toBe(true);

    expect(redactUrl("https://u:pass@example.com/cb?token=secret123&ok=1")).toBe("https://[REDACTED]:[REDACTED]@example.com/cb?token=%5BREDACTED%5D&ok=1");
    expect(JSON.stringify(redactHeaders({ Authorization: "Bearer secret", Accept: "application/json" }))).toBe(JSON.stringify({
      Authorization: "[REDACTED]",
      Accept: "application/json"
    }));
    expect(redactText("token Bearer abcDEF123==")).toBe("token Bearer [REDACTED]");
  });

  it("select/type(clear)/key(modifiers+activeElement)/scroll(x,y)/wait/get_dom/peekTarget work", async () => {
    const events: string[] = [];
    class FakeBase {
      tagName = "DIV";
      id = "";
      isContentEditable = false;
      textContent = "";
      shadowRoot = null;
      private attrs = new Map<string, string>();
      ownerDocument = { defaultView: null as unknown };
      get innerText() { return this.textContent; }
      get outerHTML() { return `<${this.tagName.toLowerCase()}>${this.textContent}</${this.tagName.toLowerCase()}>`; }
      closest() { return null; }
      getAttribute(k: string) { return this.attrs.get(k) ?? null; }
      setAttribute(k: string, v: string) { this.attrs.set(k, v); }
      getBoundingClientRect() { return { left: 10, top: 20, right: 110, bottom: 50, width: 100, height: 30 }; }
      scrollIntoView() {}
      focus() { (globalThis as any).document.activeElement = this; }
      click() { events.push("click"); }
      dispatchEvent(ev: any) { events.push(`${ev.type}:${ev.key ?? ""}:${Boolean(ev.ctrlKey)}`); return true; }
    }
    class FakeInput extends FakeBase {
      tagName = "INPUT";
      type = "text";
      private _value = "old";
      get value() { return this._value; }
      set value(v: string) { this._value = v; }
    }
    class FakeSelect extends FakeBase {
      tagName = "SELECT";
      value = "a";
      options = [
        { value: "a", text: "Alpha", selected: true },
        { value: "b", text: "Beta", selected: false }
      ];
    }
    class FakeEditable extends FakeBase {
      tagName = "DIV";
      isContentEditable = true;
      textContent = "hi ";
    }

    const inputEl = new FakeInput();
    inputEl.id = "name";
    const selectEl = new FakeSelect();
    selectEl.id = "sel";
    const editEl = new FakeEditable();
    editEl.id = "ed";
    const submitBtn = new FakeBase();
    submitBtn.tagName = "BUTTON";
    submitBtn.id = "pay";
    (submitBtn as any).type = "submit";
    submitBtn.textContent = "确认付款";
    const bodyEl = new FakeBase();
    bodyEl.tagName = "BODY";
    bodyEl.textContent = "Hello Page";

    const bySelector: Record<string, any> = { "#name": inputEl, "#sel": selectEl, "#ed": editEl, "#pay": submitBtn };
    let scrolledTo: { left: number; top: number } | null = null;
    Object.assign(globalThis, {
      window: globalThis,
      location: { href: "https://shop.example/page?token=abc" },
      innerWidth: 1280,
      innerHeight: 800,
      scrollX: 0,
      scrollY: 0,
      CSS: { escape: (s: string) => s },
      HTMLInputElement: FakeInput,
      HTMLTextAreaElement: FakeInput,
      Element: FakeBase,
      MouseEvent: class { constructor(public type: string, public init?: any) {} },
      KeyboardEvent: class { constructor(public type: string, public init?: any) { Object.assign(this, init); } },
      InputEvent: class { constructor(public type: string, public init?: any) { Object.assign(this, init); } },
      Event: class { constructor(public type: string, public init?: any) {} },
      getComputedStyle: () => ({ visibility: "visible", display: "block" }),
      scrollBy: (o: any) => { scrolledTo = o; },
      document: {
        activeElement: inputEl,
        body: bodyEl,
        documentElement: bodyEl,
        elementFromPoint: () => submitBtn,
        querySelector: (s: string) => bySelector[s] ?? null,
        querySelectorAll: (q: string) => q === "*" ? [] : [inputEl, selectEl, editEl, submitBtn]
      }
    });

    await import("../src/content/dom-agent");
    const agent = (globalThis as any).window.__fufucodeDomAgent;
    expect(Boolean(agent)).toBe(true);

    const peek = agent.peekTarget({ selector: "#pay" });
    expect(peek.found).toBe(true);
    expect(peek.isSubmitLike).toBe(true);
    expect(peek.text).toBe("确认付款");

    await agent.performAction("scroll", { x: 15, y: 240 });
    expect(JSON.stringify(scrolledTo)).toBe(JSON.stringify({ left: 15, top: 240, behavior: "smooth" }));

    const selRes = await agent.performAction("select", { selector: "#sel", value: "Beta" });
    expect(selRes.ok).toBe(true);
    expect(selectEl.options[1].selected).toBe(true);

    await agent.performAction("type", { selector: "#name", text: "+new" });
    expect(inputEl.value).toBe("old+new");
    await agent.performAction("type", { selector: "#name", text: "fresh", clear: true });
    expect(inputEl.value).toBe("fresh");

    await agent.performAction("type", { selector: "#ed", text: "world" });
    expect(editEl.textContent).toBe("hi world");

    events.length = 0;
    const keyRes = await agent.performAction("key", { key: "k", ctrl: true });
    expect(keyRes.ok).toBe(true);
    expect(events).toContain("keydown:k:true");

    const domRes = await agent.performAction("get_dom", { maxText: 500 });
    expect(domRes.ok).toBe(true);
    expect(domRes.url).toBe("https://shop.example/page?token=%5BREDACTED%5D");
    expect(domRes.text).toContain("Hello Page");

    const waitRes = await agent.performAction("wait", { selector: "#pay", timeoutMs: 300 });
    expect(waitRes.ok).toBe(true);
  });
});
