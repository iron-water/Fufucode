const SYMBOLS: Record<string, string> = {
  alpha: "α", beta: "β", gamma: "γ", delta: "δ", epsilon: "ϵ", theta: "θ", lambda: "λ",
  mu: "μ", pi: "π", sigma: "σ", tau: "τ", phi: "φ", omega: "ω", Delta: "Δ", Sigma: "Σ", Omega: "Ω",
  sum: "∑", prod: "∏", int: "∫", infty: "∞", partial: "∂", nabla: "∇", forall: "∀", exists: "∃",
  in: "∈", subset: "⊂", cup: "∪", cap: "∩", le: "≤", leq: "≤", ge: "≥", geq: "≥", ne: "≠", neq: "≠",
  approx: "≈", equiv: "≡", pm: "±", times: "×", cdot: "·", div: "÷", to: "→", rightarrow: "→",
  Rightarrow: "⇒", leftarrow: "←", Leftarrow: "⇐", iff: "⇔"
};

const esc = (s: string) =>
  s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

function readGroup(s: string, pos: number): [string, number] {
  while (pos < s.length && s[pos] === " ") pos++;
  if (s[pos] !== "{") {
    if (s[pos] === "\\") {
      const m = /^\\[A-Za-z]+/.exec(s.slice(pos));
      return m ? [m[0], pos + m[0].length] : [s[pos] || "", pos + 1];
    }
    return [s[pos] || "", pos + 1];
  }
  let depth = 0, start = pos + 1;
  for (; pos < s.length; pos++) {
    if (s[pos] === "{") depth++;
    else if (s[pos] === "}" && --depth === 0) return [s.slice(start, pos), pos + 1];
  }
  return [s.slice(start), s.length];
}

/** Compiles TeX math directly to Blink's native W3C MathML Core (<math>), needing 0 font files & 0 KB KaTeX. */
function texNodes(tex: string): string {
  let out = "", i = 0;
  const wrapAtom = (raw: string) => `<mrow>${texNodes(raw)}</mrow>`;
  while (i < tex.length) {
    const ch = tex[i];
    if (/\s/.test(ch)) { i++; continue; }
    let atom = "";
    if (ch === "{") {
      const [g, next] = readGroup(tex, i);
      atom = wrapAtom(g); i = next;
    } else if (ch === "\\") {
      const m = /^\\([A-Za-z]+|.)/.exec(tex.slice(i));
      const cmd = m ? m[1] : "";
      i += (m ? m[0].length : 1);
      if (cmd === "frac") {
        const [num, n1] = readGroup(tex, i); const [den, n2] = readGroup(tex, n1);
        atom = `<mfrac>${wrapAtom(num)}${wrapAtom(den)}</mfrac>`; i = n2;
      } else if (cmd === "sqrt") {
        const [rad, n1] = readGroup(tex, i);
        atom = `<msqrt>${wrapAtom(rad)}</msqrt>`; i = n1;
      } else if (cmd === "text" || cmd === "mathrm" || cmd === "mathbf") {
        const [txt, n1] = readGroup(tex, i);
        atom = `<mtext>${esc(txt)}</mtext>`; i = n1;
      } else if (cmd === "left" || cmd === "right") {
        continue;
      } else if (cmd in SYMBOLS) {
        atom = `<mo>${SYMBOLS[cmd]}</mo>`;
      } else {
        atom = `<mi>${esc(cmd)}</mi>`;
      }
    } else if (/\d/.test(ch)) {
      const m = /^\d+(?:\.\d+)?/.exec(tex.slice(i))!;
      atom = `<mn>${m[0]}</mn>`; i += m[0].length;
    } else if (/[A-Za-z]/.test(ch)) {
      atom = `<mi>${ch}</mi>`; i++;
    } else {
      atom = `<mo>${esc(ch)}</mo>`; i++;
    }

    let sub: string | null = null, sup: string | null = null;
    while (i < tex.length && (tex[i] === "_" || tex[i] === "^" || tex[i] === " ")) {
      if (tex[i] === " ") { i++; continue; }
      const kind = tex[i++];
      const [grp, next] = readGroup(tex, i); i = next;
      if (kind === "_") sub = wrapAtom(grp); else sup = wrapAtom(grp);
    }
    out += sub && sup ? `<msubsup>${atom}${sub}${sup}</msubsup>`
         : sub ? `<msub>${atom}${sub}</msub>`
         : sup ? `<msup>${atom}${sup}</msup>` : atom;
  }
  return out;
}

export function texToMathML(tex: string, display: boolean): string {
  return `<math xmlns="http://www.w3.org/1998/Math/MathML" class="katex fufu-math"${display ? ' display="block"' : ""}><mrow>${texNodes(tex.trim())}</mrow></math>`;
}

const TOKEN_RE = /(\/\/[^\n]*|\/\*[\s\S]*?\*\/|#[^\n]*)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`)|\b(const|let|var|function|return|async|await|import|export|from|class|interface|type|enum|public|private|protected|internal|sealed|record|static|readonly|using|namespace|override|virtual|def|fn|pub|struct|impl|match|if|else|for|while|switch|case|break|continue|try|catch|finally|throw|new|null|true|false|undefined|void|SELECT|FROM|WHERE|JOIN|INSERT|UPDATE|DELETE)\b|\b(0x[\da-fA-F]+|\d+(?:\.\d+)?)\b|(@[A-Za-z_]\w*)/g;

function highlightCode(code: string, lang: string): string {
  let out = "", last = 0;
  for (const m of code.matchAll(TOKEN_RE)) {
    const idx = m.index ?? 0;
    out += esc(code.slice(last, idx));
    const cls = m[1] ? "hl-c" : m[2] ? "hl-s" : m[3] ? "hl-k" : m[4] ? "hl-n" : "hl-a";
    out += `<span class="${cls}">${esc(m[0])}</span>`;
    last = idx + m[0].length;
  }
  out += esc(code.slice(last));
  const l = lang.trim().toLowerCase();
  const badge = l ? `<span class="code-lang">${esc(l)}</span>` : "";
  return `<pre class="code-block">${badge}<code class="hljs${l ? ` language-${esc(l)}` : ""}">${out}</code></pre>`;
}

function sanitizeHtml(dirty: string): string {
  const cleanAttrs = dirty
    .replace(/<(script|iframe|object|embed|form|style|base|meta)[\s\S]*?<\/\1>/gi, "")
    .replace(/<(script|iframe|object|embed|form|input|base|meta)\b[^>]*\/?>/gi, "")
    .replace(/\son[a-z]+\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+)/gi, "")
    .replace(/(href|src)\s*=\s*(["'])\s*(?:javascript|vbscript|data:text\/html)[^"']*\2/gi, '$1="#"');

  if (typeof DOMParser === "undefined") return cleanAttrs;
  const doc = new DOMParser().parseFromString(cleanAttrs, "text/html");
  doc.querySelectorAll("script,iframe,object,embed,form,input,base,meta,style,link").forEach((n) => n.remove());
  doc.querySelectorAll("*").forEach((el) => {
    for (const attr of Array.from(el.attributes)) {
      const name = attr.name.toLowerCase();
      if (name.startsWith("on") || ((name === "href" || name === "src") && /^(javascript|vbscript|data:text\/html)/i.test(attr.value.trim()))) {
        el.removeAttribute(attr.name);
      }
    }
  });
  return doc.body.innerHTML;
}

export function renderSafeMarkdown(markdown: string): string {
  if (!markdown) return "";
  const slots: string[] = [];
  const hold = (html: string) => `@@FM${slots.push(html) - 1}@@`;

  let src = markdown.replace(/\r\n/g, "\n");
  // 1) Fenced code & inline code first so $VARS inside code never turn into math
  src = src.replace(/```([^\n`]*)\n([\s\S]*?)```/g, (_, lang: string, body: string) => hold(highlightCode(body, lang)));
  src = src.replace(/`([^`\n]+)`/g, (_, c: string) => hold(`<code>${esc(c)}</code>`));

  // 2) MathML compilation
  src = src.replace(/\$\$([\s\S]+?)\$\$|\\\[([\s\S]+?)\\\]/g, (_, a, b) => hold(`<div class="math-block">${texToMathML(a || b, true)}</div>`));
  src = src.replace(/\\\((.+?)\\\)/g, (_, a) => hold(texToMathML(a, false)));
  src = src.replace(/(^|[^\\$])\$(?!\s|\d[\d.,]*\s)([^$\n]+?)\$/g, (_, pre: string, expr: string) => `${pre}${hold(texToMathML(expr, false))}`);

  const inline = (line: string) =>
    esc(line)
      .replace(/\*\*(.+?)\*\*/g, "<strong>$1</strong>")
      .replace(/\*(.+?)\*/g, "<em>$1</em>")
      .replace(/~~(.+?)~~/g, "<del>$1</del>")
      .replace(/\[([^\]]+)\]\(([^)]+)\)/g, (_, label: string, rawHref: string) => {
        const href = /^(https?:|mailto:|file:|chrome-extension:)/i.test(rawHref.trim()) ? rawHref.trim() : "#";
        return `<a href="${href}" target="_blank" rel="noopener noreferrer">${label}</a>`;
      });

  const blocks: string[] = [];
  const lines = src.split("\n");
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (!line.trim()) continue;
    if (/^@@FM\d+@@$/.test(line.trim())) { blocks.push(line.trim()); continue; }
    const hm = /^(#{1,6})\s+(.+)$/.exec(line);
    if (hm) { blocks.push(`<h${hm[1].length}>${inline(hm[2])}</h${hm[1].length}>`); continue; }
    if (/^(---|\*\*\*|___)\s*$/.test(line)) { blocks.push("<hr/>"); continue; }
    if (line.startsWith(">")) {
      const q: string[] = [];
      while (i < lines.length && lines[i].startsWith(">")) q.push(inline(lines[i++].replace(/^>\s?/, "")));
      i--; blocks.push(`<blockquote>${q.join("<br/>")}</blockquote>`); continue;
    }
    if (line.includes("|") && i + 1 < lines.length && /^\s*\|?[\s:-]+\|[\s|:-]*$/.test(lines[i + 1])) {
      const splitRow = (r: string) => r.trim().replace(/^\||\|$/g, "").split("|").map((c) => inline(c.trim()));
      const head = splitRow(line).map((c) => `<th>${c}</th>`).join("");
      i += 2;
      const rows: string[] = [];
      while (i < lines.length && lines[i].includes("|") && lines[i].trim()) {
        rows.push(`<tr>${splitRow(lines[i++]).map((c) => `<td>${c}</td>`).join("")}</tr>`);
      }
      i--; blocks.push(`<table><thead><tr>${head}</tr></thead><tbody>${rows.join("")}</tbody></table>`); continue;
    }
    if (/^\s*([-*+]|\d+\.)\s+/.test(line)) {
      const ordered = /^\s*\d+\./.test(line);
      const tag = ordered ? "ol" : "ul";
      const items: string[] = [];
      while (i < lines.length && /^\s*([-*+]|\d+\.)\s+/.test(lines[i])) {
        items.push(`<li>${inline(lines[i++].replace(/^\s*([-*+]|\d+\.)\s+/, ""))}</li>`);
      }
      i--; blocks.push(`<${tag}>${items.join("")}</${tag}>`); continue;
    }
    const para: string[] = [];
    while (i < lines.length && lines[i].trim() && !/^(#{1,6}\s|>|---|\s*[-*+]\s|\s*\d+\.\s|@@FM\d+@@$)/.test(lines[i])) {
      para.push(inline(lines[i++]));
    }
    i--; blocks.push(`<p>${para.join("<br/>")}</p>`);
  }

  const assembled = blocks.join("\n").replace(/@@FM(\d+)@@/g, (_, idx) => slots[Number(idx)] ?? "");
  return sanitizeHtml(assembled);
}
