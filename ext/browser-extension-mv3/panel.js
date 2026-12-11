// node_modules/preact/dist/preact.module.js
var n, l, u, t, i, r, o, e, f, c, a, s, h, p, v, y, d = {}, w = [], _ = /acit|ex(?:s|g|n|p|$)|rph|grid|ows|mnc|ntw|ine[ch]|zoo|^ord|itera/i, g = Array.isArray;
function m(n2, l3) {
  for (var u4 in l3) n2[u4] = l3[u4];
  return n2;
}
function b(n2) {
  n2 && n2.parentNode && n2.parentNode.removeChild(n2);
}
function k(l3, u4, t3) {
  var i3, r3, o3, e3 = {};
  for (o3 in u4) o3 == "key" ? i3 = u4[o3] : o3 == "ref" ? r3 = u4[o3] : e3[o3] = u4[o3];
  if (arguments.length > 2 && (e3.children = arguments.length > 3 ? n.call(arguments, 2) : t3), typeof l3 == "function" && l3.defaultProps != null) for (o3 in l3.defaultProps) e3[o3] === void 0 && (e3[o3] = l3.defaultProps[o3]);
  return x(l3, e3, i3, r3, null);
}
function x(n2, t3, i3, r3, o3) {
  var e3 = { type: n2, props: t3, key: i3, ref: r3, __k: null, __: null, __b: 0, __e: null, __c: null, constructor: void 0, __v: o3 ?? ++u, __i: -1, __u: 0 };
  return o3 == null && l.vnode != null && l.vnode(e3), e3;
}
function S(n2) {
  return n2.children;
}
function C(n2, l3) {
  this.props = n2, this.context = l3;
}
function $(n2, l3) {
  if (l3 == null) return n2.__ ? $(n2.__, n2.__i + 1) : null;
  for (var u4; l3 < n2.__k.length; l3++) if ((u4 = n2.__k[l3]) != null && u4.__e != null) return u4.__e;
  return typeof n2.type == "function" ? $(n2) : null;
}
function I(n2) {
  if (n2.__P && n2.__d) {
    var u4 = n2.__v, t3 = u4.__e, i3 = [], r3 = [], o3 = m({}, u4);
    o3.__v = u4.__v + 1, l.vnode && l.vnode(o3), q(n2.__P, o3, u4, n2.__n, n2.__P.namespaceURI, 32 & u4.__u ? [t3] : null, i3, t3 ?? $(u4), !!(32 & u4.__u), r3), o3.__v = u4.__v, o3.__.__k[o3.__i] = o3, D(i3, o3, r3), u4.__e = u4.__ = null, o3.__e != t3 && P(o3);
  }
}
function P(n2) {
  if ((n2 = n2.__) != null && n2.__c != null) return n2.__e = n2.__c.base = null, n2.__k.some(function(l3) {
    if (l3 != null && l3.__e != null) return n2.__e = n2.__c.base = l3.__e;
  }), P(n2);
}
function A(n2) {
  (!n2.__d && (n2.__d = !0) && i.push(n2) && !H.__r++ || r != l.debounceRendering) && ((r = l.debounceRendering) || o)(H);
}
function H() {
  try {
    for (var n2, l3 = 1; i.length; ) i.length > l3 && i.sort(e), n2 = i.shift(), l3 = i.length, I(n2);
  } finally {
    i.length = H.__r = 0;
  }
}
function L(n2, l3, u4, t3, i3, r3, o3, e3, f4, c3, a3) {
  var s3, h3, p3, v3, y3, _2, g2 = t3 && t3.__k || w, m3 = l3.length;
  for (f4 = T(u4, l3, g2, f4, m3), s3 = 0; s3 < m3; s3++) (p3 = u4.__k[s3]) != null && (h3 = p3.__i != -1 && g2[p3.__i] || d, p3.__i = s3, _2 = q(n2, p3, h3, i3, r3, o3, e3, f4, c3, a3), v3 = p3.__e, p3.ref && h3.ref != p3.ref && (h3.ref && J(h3.ref, null, p3), a3.push(p3.ref, p3.__c || v3, p3)), y3 == null && v3 != null && (y3 = v3), 4 & p3.__u ? (f4 = j(p3, f4, n2), h3.__e && (h3.__e = null)) : typeof p3.type == "function" && _2 !== void 0 ? f4 = _2 : v3 && (f4 = v3.nextSibling), p3.__u &= -7);
  return u4.__e = y3, f4;
}
function T(n2, l3, u4, t3, i3) {
  var r3, o3, e3, f4, c3, a3 = u4.length, s3 = a3, h3 = 0;
  for (n2.__k = new Array(i3), r3 = 0; r3 < i3; r3++) (o3 = l3[r3]) != null && typeof o3 != "boolean" && typeof o3 != "function" ? (typeof o3 == "string" || typeof o3 == "number" || typeof o3 == "bigint" || o3.constructor == String ? o3 = n2.__k[r3] = x(null, o3, null, null, null) : g(o3) ? o3 = n2.__k[r3] = x(S, { children: o3 }, null, null, null) : o3.constructor === void 0 && o3.__b > 0 ? o3 = n2.__k[r3] = x(o3.type, o3.props, o3.key, o3.ref ? o3.ref : null, o3.__v) : n2.__k[r3] = o3, f4 = r3 + h3, o3.__ = n2, o3.__b = n2.__b + 1, e3 = null, (c3 = o3.__i = O(o3, u4, f4, s3)) != -1 && (s3--, (e3 = u4[c3]) && (e3.__u |= 2)), e3 == null || e3.__v == null ? (c3 == -1 && (i3 > a3 ? h3-- : i3 < a3 && h3++), typeof o3.type != "function" && (o3.__u |= 4)) : c3 != f4 && (c3 == f4 - 1 ? h3-- : c3 == f4 + 1 ? h3++ : (c3 > f4 ? h3-- : h3++, o3.__u |= 4))) : n2.__k[r3] = null;
  if (s3) for (r3 = 0; r3 < a3; r3++) (e3 = u4[r3]) != null && (2 & e3.__u) == 0 && (e3.__e == t3 && (t3 = $(e3)), K(e3, e3));
  return t3;
}
function j(n2, l3, u4) {
  var t3, i3;
  if (typeof n2.type == "function") {
    for (t3 = n2.__k, i3 = 0; t3 && i3 < t3.length; i3++) t3[i3] && (t3[i3].__ = n2, l3 = j(t3[i3], l3, u4));
    return l3;
  }
  n2.__e != l3 && (l3 && n2.type && !l3.parentNode && (l3 = $(n2)), l3 = u4.insertBefore(n2.__e, l3 || null));
  do
    l3 = l3 && l3.nextSibling;
  while (l3 != null && l3.nodeType == 8);
  return l3;
}
function O(n2, l3, u4, t3) {
  var i3, r3, o3, e3 = n2.key, f4 = n2.type, c3 = l3[u4], a3 = c3 != null && (2 & c3.__u) == 0;
  if (c3 === null && e3 == null || a3 && e3 == c3.key && f4 == c3.type) return u4;
  if (t3 > (a3 ? 1 : 0)) {
    for (i3 = u4 - 1, r3 = u4 + 1; i3 >= 0 || r3 < l3.length; ) if ((c3 = l3[o3 = i3 >= 0 ? i3-- : r3++]) != null && (2 & c3.__u) == 0 && e3 == c3.key && f4 == c3.type) return o3;
  }
  return -1;
}
function z(n2, l3, u4) {
  l3[0] == "-" ? n2.setProperty(l3, u4 ?? "") : n2[l3] = u4 == null ? "" : typeof u4 != "number" || _.test(l3) ? u4 : u4 + "px";
}
function N(n2, l3, u4, t3, i3) {
  var r3, o3;
  n: if (l3 == "style") if (typeof u4 == "string") n2.style.cssText = u4;
  else {
    if (typeof t3 == "string" && (n2.style.cssText = t3 = ""), t3) for (l3 in t3) u4 && l3 in u4 || z(n2.style, l3, "");
    if (u4) for (l3 in u4) t3 && u4[l3] == t3[l3] || z(n2.style, l3, u4[l3]);
  }
  else if (l3[0] == "o" && l3[1] == "n") r3 = l3 != (l3 = l3.replace(s, "$1")), o3 = l3.toLowerCase(), l3 = o3 in n2 || l3 == "onFocusOut" || l3 == "onFocusIn" ? o3.slice(2) : l3.slice(2), n2.l || (n2.l = {}), n2.l[l3 + r3] = u4, u4 ? t3 ? u4[a] = t3[a] : (u4[a] = h, n2.addEventListener(l3, r3 ? v : p, r3)) : n2.removeEventListener(l3, r3 ? v : p, r3);
  else {
    if (i3 == "http://www.w3.org/2000/svg") l3 = l3.replace(/xlink(H|:h)/, "h").replace(/sName$/, "s");
    else if (l3 != "width" && l3 != "height" && l3 != "href" && l3 != "list" && l3 != "form" && l3 != "tabIndex" && l3 != "download" && l3 != "rowSpan" && l3 != "colSpan" && l3 != "role" && l3 != "popover" && l3 in n2) try {
      n2[l3] = u4 ?? "";
      break n;
    } catch {
    }
    typeof u4 == "function" || (u4 == null || u4 === !1 && l3[4] != "-" ? n2.removeAttribute(l3) : n2.setAttribute(l3, l3 == "popover" && u4 == 1 ? "" : u4));
  }
}
function V(n2) {
  return function(u4) {
    if (this.l) {
      var t3 = this.l[u4.type + n2];
      if (u4[c] == null) u4[c] = h++;
      else if (u4[c] < t3[a]) return;
      return t3(l.event ? l.event(u4) : u4);
    }
  };
}
function q(n2, u4, t3, i3, r3, o3, e3, f4, c3, a3) {
  var s3, h3, p3, v3, y3, d3, _2, k3, x2, M, I2, P2, A3, H2, T3, j3, F = u4.type;
  if (u4.constructor !== void 0) return null;
  128 & t3.__u && (c3 = !!(32 & t3.__u), o3 = [f4 = u4.__e = t3.__e]), (s3 = l.__b) && s3(u4);
  n: if (typeof F == "function") {
    h3 = e3.length;
    try {
      if (x2 = u4.props, M = F.prototype && F.prototype.render, I2 = (s3 = F.contextType) && i3[s3.__c], P2 = s3 ? I2 ? I2.props.value : s3.__ : i3, t3.__c ? k3 = (p3 = u4.__c = t3.__c).__ = p3.__E : (M ? u4.__c = p3 = new F(x2, P2) : (u4.__c = p3 = new C(x2, P2), p3.constructor = F, p3.render = Q), I2 && I2.sub(p3), p3.state || (p3.state = {}), p3.__n = i3, v3 = p3.__d = !0, p3.__h = [], p3._sb = []), M && p3.__s == null && (p3.__s = p3.state), M && F.getDerivedStateFromProps != null && (p3.__s == p3.state && (p3.__s = m({}, p3.__s)), m(p3.__s, F.getDerivedStateFromProps(x2, p3.__s))), y3 = p3.props, d3 = p3.state, p3.__v = u4, v3) M && F.getDerivedStateFromProps == null && p3.componentWillMount != null && p3.componentWillMount(), M && p3.componentDidMount != null && p3.__h.push(p3.componentDidMount);
      else {
        if (M && F.getDerivedStateFromProps == null && x2 !== y3 && p3.componentWillReceiveProps != null && p3.componentWillReceiveProps(x2, P2), u4.__v == t3.__v || !p3.__e && p3.shouldComponentUpdate != null && p3.shouldComponentUpdate(x2, p3.__s, P2) === !1) {
          u4.__v != t3.__v && (p3.props = x2, p3.state = p3.__s, p3.__d = !1), u4.__e = t3.__e, u4.__k = t3.__k, u4.__k.some(function(n3) {
            n3 && (n3.__ = u4);
          }), w.push.apply(p3.__h, p3._sb), p3._sb = [], p3.__h.length && e3.push(p3), f4 = $(t3);
          break n;
        }
        p3.componentWillUpdate != null && p3.componentWillUpdate(x2, p3.__s, P2), M && p3.componentDidUpdate != null && p3.__h.push(function() {
          p3.componentDidUpdate(y3, d3, _2);
        });
      }
      if (p3.context = P2, p3.props = x2, p3.__P = n2, p3.__e = !1, A3 = l.__r, H2 = 0, M) p3.state = p3.__s, p3.__d = !1, A3 && A3(u4), s3 = p3.render(p3.props, p3.state, p3.context), w.push.apply(p3.__h, p3._sb), p3._sb = [];
      else do
        p3.__d = !1, A3 && A3(u4), s3 = p3.render(p3.props, p3.state, p3.context), p3.state = p3.__s;
      while (p3.__d && ++H2 < 25);
      p3.state = p3.__s, p3.getChildContext != null && (i3 = m(m({}, i3), p3.getChildContext())), M && !v3 && p3.getSnapshotBeforeUpdate != null && (_2 = p3.getSnapshotBeforeUpdate(y3, d3)), T3 = s3 != null && s3.type === S && s3.key == null ? E(s3.props.children) : s3, f4 = L(n2, g(T3) ? T3 : [T3], u4, t3, i3, r3, o3, e3, f4, c3, a3), p3.base = u4.__e, u4.__u &= -161, p3.__h.length && e3.push(p3), k3 && (p3.__E = p3.__ = null);
    } catch (n3) {
      if (e3.length = h3, u4.__v = null, c3 || o3 != null) {
        if (n3.then) {
          for (u4.__u |= c3 ? 160 : 128; f4 && f4.nodeType == 8 && f4.nextSibling; ) f4 = f4.nextSibling;
          o3 != null && (o3[o3.indexOf(f4)] = null), u4.__e = f4;
        } else if (o3 != null) for (j3 = o3.length; j3--; ) b(o3[j3]);
      } else u4.__e = t3.__e;
      u4.__k == null && (u4.__k = t3.__k || []), n3.then || B(u4), l.__e(n3, u4, t3);
    }
  } else o3 == null && u4.__v == t3.__v ? (u4.__k = t3.__k, u4.__e = t3.__e) : f4 = u4.__e = G(t3.__e, u4, t3, i3, r3, o3, e3, c3, a3);
  return (s3 = l.diffed) && s3(u4), 128 & u4.__u ? void 0 : f4;
}
function B(n2) {
  n2 && (n2.__c && (n2.__c.__e = !0), n2.__k && n2.__k.some(B));
}
function D(n2, u4, t3) {
  for (var i3 = 0; i3 < t3.length; i3++) J(t3[i3], t3[++i3], t3[++i3]);
  l.__c && l.__c(u4, n2), n2.some(function(u5) {
    try {
      n2 = u5.__h, u5.__h = [], n2.some(function(n3) {
        n3.call(u5);
      });
    } catch (n3) {
      l.__e(n3, u5.__v);
    }
  });
}
function E(n2) {
  return typeof n2 != "object" || n2 == null || n2.__b > 0 ? n2 : g(n2) ? n2.map(E) : n2.constructor !== void 0 ? null : m({}, n2);
}
function G(u4, t3, i3, r3, o3, e3, f4, c3, a3) {
  var s3, h3, p3, v3, y3, w3, _2, m3 = i3.props || d, k3 = t3.props, x2 = t3.type;
  if (x2 == "svg" ? o3 = "http://www.w3.org/2000/svg" : x2 == "math" ? o3 = "http://www.w3.org/1998/Math/MathML" : o3 || (o3 = "http://www.w3.org/1999/xhtml"), e3 != null) {
    for (s3 = 0; s3 < e3.length; s3++) if ((y3 = e3[s3]) && "setAttribute" in y3 == !!x2 && (x2 ? y3.localName == x2 : y3.nodeType == 3)) {
      u4 = y3, e3[s3] = null;
      break;
    }
  }
  if (u4 == null) {
    if (x2 == null) return document.createTextNode(k3);
    u4 = document.createElementNS(o3, x2, k3.is && k3), c3 && (l.__m && l.__m(t3, e3), c3 = !1), e3 = null;
  }
  if (x2 == null) m3 === k3 || c3 && u4.data == k3 || (u4.data = k3);
  else {
    if (e3 = x2 == "textarea" && k3.defaultValue != null ? null : e3 && n.call(u4.childNodes), !c3 && e3 != null) for (m3 = {}, s3 = 0; s3 < u4.attributes.length; s3++) m3[(y3 = u4.attributes[s3]).name] = y3.value;
    for (s3 in m3) y3 = m3[s3], s3 == "dangerouslySetInnerHTML" ? p3 = y3 : s3 == "children" || s3 in k3 || s3 == "value" && "defaultValue" in k3 || s3 == "checked" && "defaultChecked" in k3 || N(u4, s3, null, y3, o3);
    for (s3 in k3) y3 = k3[s3], s3 == "children" ? v3 = y3 : s3 == "dangerouslySetInnerHTML" ? h3 = y3 : s3 == "value" ? w3 = y3 : s3 == "checked" ? _2 = y3 : c3 && typeof y3 != "function" || m3[s3] === y3 || N(u4, s3, y3, m3[s3], o3);
    if (h3) c3 || p3 && (h3.__html == p3.__html || h3.__html == u4.innerHTML) || (u4.innerHTML = h3.__html), t3.__k = [];
    else if (p3 && (u4.innerHTML = ""), L(t3.type == "template" ? u4.content : u4, g(v3) ? v3 : [v3], t3, i3, r3, x2 == "foreignObject" ? "http://www.w3.org/1999/xhtml" : o3, e3, f4, e3 ? e3[0] : i3.__k && $(i3, 0), c3, a3), e3 != null) for (s3 = e3.length; s3--; ) b(e3[s3]);
    c3 && x2 != "textarea" || (s3 = "value", x2 == "progress" && w3 == null ? u4.removeAttribute("value") : w3 != null && (w3 !== u4[s3] || x2 == "progress" && !w3 || x2 == "option" && w3 != m3[s3]) && N(u4, s3, w3, m3[s3], o3), s3 = "checked", _2 != null && _2 != u4[s3] && N(u4, s3, _2, m3[s3], o3));
  }
  return u4;
}
function J(n2, u4, t3) {
  try {
    if (typeof n2 == "function") {
      var i3 = typeof n2.__u == "function";
      i3 && n2.__u(), i3 && u4 == null || (n2.__u = n2(u4));
    } else n2.current = u4;
  } catch (n3) {
    l.__e(n3, t3);
  }
}
function K(n2, u4, t3) {
  var i3, r3;
  if (l.unmount && l.unmount(n2), (i3 = n2.ref) && (i3.current && i3.current != n2.__e || J(i3, null, u4)), (i3 = n2.__c) != null) {
    if (i3.componentWillUnmount) try {
      i3.componentWillUnmount();
    } catch (n3) {
      l.__e(n3, u4);
    }
    i3.base = i3.__P = i3.__n = null;
  }
  if (i3 = n2.__k) for (r3 = 0; r3 < i3.length; r3++) i3[r3] && K(i3[r3], u4, t3 || typeof n2.type != "function");
  t3 || b(n2.__e), n2.__c = n2.__ = n2.__e = void 0;
}
function Q(n2, l3, u4) {
  return this.constructor(n2, u4);
}
function R(u4, t3, i3) {
  var r3, o3, e3, f4;
  t3 == document && (t3 = document.documentElement), l.__ && l.__(u4, t3), o3 = (r3 = typeof i3 == "function") ? null : i3 && i3.__k || t3.__k, e3 = [], f4 = [], q(t3, u4 = (!r3 && i3 || t3).__k = k(S, null, [u4]), o3 || d, d, t3.namespaceURI, !r3 && i3 ? [i3] : o3 ? null : t3.firstChild ? n.call(t3.childNodes) : null, e3, !r3 && i3 ? i3 : o3 ? o3.__e : t3.firstChild, r3, f4), D(e3, u4, f4), u4.props.children = null;
}
n = w.slice, l = { __e: function(n2, l3, u4, t3) {
  for (var i3, r3, o3; l3 = l3.__; ) if ((i3 = l3.__c) && !i3.__) try {
    if ((r3 = i3.constructor) && r3.getDerivedStateFromError != null && (i3.setState(r3.getDerivedStateFromError(n2)), o3 = i3.__d), i3.componentDidCatch != null && (i3.componentDidCatch(n2, t3 || {}), o3 = i3.__d), o3) return i3.__E = i3;
  } catch (l4) {
    n2 = l4;
  }
  throw n2;
} }, u = 0, t = function(n2) {
  return n2 != null && n2.constructor === void 0;
}, C.prototype.setState = function(n2, l3) {
  var u4;
  u4 = this.__s != null && this.__s != this.state ? this.__s : this.__s = m({}, this.state), typeof n2 == "function" && (n2 = n2(m({}, u4), this.props)), n2 && m(u4, n2), n2 != null && this.__v && (l3 && this._sb.push(l3), A(this));
}, C.prototype.forceUpdate = function(n2) {
  this.__v && (this.__e = !0, n2 && this.__h.push(n2), A(this));
}, C.prototype.render = S, i = [], o = typeof Promise == "function" ? Promise.prototype.then.bind(Promise.resolve()) : setTimeout, e = function(n2, l3) {
  return n2.__v.__b - l3.__v.__b;
}, H.__r = 0, f = Math.random().toString(8), c = "__d" + f, a = "__a" + f, s = /(PointerCapture)$|Capture$/i, h = 0, p = V(!1), v = V(!0), y = 0;

// node_modules/preact/hooks/dist/hooks.module.js
var t2, r2, u2, i2, o2 = 0, f2 = [], c2 = l, e2 = c2.__b, a2 = c2.__r, v2 = c2.diffed, l2 = c2.__c, m2 = c2.unmount, p2 = c2.__;
function s2(n2, t3) {
  c2.__h && c2.__h(r2, n2, o2 || t3), o2 = 0;
  var u4 = r2.__H || (r2.__H = { __: [], __h: [] });
  return n2 >= u4.__.length && u4.__.push({}), u4.__[n2];
}
function d2(n2) {
  return o2 = 1, y2(D2, n2);
}
function y2(n2, u4, i3) {
  var o3 = s2(t2++, 2);
  if (o3.t = n2, !o3.__c && (o3.__ = [i3 ? i3(u4) : D2(void 0, u4), function(n3) {
    var t3 = o3.__N ? o3.__N[0] : o3.__[0], r3 = o3.t(t3, n3);
    t3 !== r3 && (o3.__N = [r3, o3.__[1]], o3.__c.setState({}));
  }], o3.__c = r2, !r2.__f)) {
    var f4 = function(n3, t3, r3) {
      if (!o3.__c.__H) return !0;
      var u5 = !1, i4 = o3.__c.props !== n3;
      if (o3.__c.__H.__.some(function(n4) {
        if (n4.__N) {
          u5 = !0;
          var t4 = n4.__[0];
          n4.__ = n4.__N, n4.__N = void 0, t4 !== n4.__[0] && (i4 = !0);
        }
      }), c3) {
        var f5 = c3.call(this, n3, t3, r3);
        return u5 ? f5 || i4 : f5;
      }
      return !u5 || i4;
    };
    r2.__f = !0;
    var c3 = r2.shouldComponentUpdate, e3 = r2.componentWillUpdate;
    r2.componentWillUpdate = function(n3, t3, r3) {
      if (this.__e) {
        var u5 = c3;
        c3 = void 0, f4(n3, t3, r3), c3 = u5;
      }
      e3 && e3.call(this, n3, t3, r3);
    }, r2.shouldComponentUpdate = f4;
  }
  return o3.__N || o3.__;
}
function h2(n2, u4) {
  var i3 = s2(t2++, 3);
  !c2.__s && C2(i3.__H, u4) && (i3.__ = n2, i3.u = u4, r2.__H.__h.push(i3));
}
function A2(n2) {
  return o2 = 5, T2(function() {
    return { current: n2 };
  }, []);
}
function T2(n2, r3) {
  var u4 = s2(t2++, 7);
  return C2(u4.__H, r3) && (u4.__ = n2(), u4.__H = r3, u4.__h = n2), u4.__;
}
function q2(n2, t3) {
  return o2 = 8, T2(function() {
    return n2;
  }, t3);
}
function j2() {
  for (var n2; n2 = f2.shift(); ) {
    var t3 = n2.__H;
    if (n2.__P && t3) try {
      t3.__h.some(z2), t3.__h.some(B2), t3.__h = [];
    } catch (r3) {
      t3.__h = [], c2.__e(r3, n2.__v);
    }
  }
}
c2.__b = function(n2) {
  r2 = null, e2 && e2(n2);
}, c2.__ = function(n2, t3) {
  n2 && t3.__k && t3.__k.__m && (n2.__m = t3.__k.__m), p2 && p2(n2, t3);
}, c2.__r = function(n2) {
  a2 && a2(n2), t2 = 0;
  var i3 = (r2 = n2.__c).__H;
  i3 && (u2 === r2 ? (i3.__h = [], r2.__h = [], i3.__.some(function(n3) {
    n3.__N && (n3.__ = n3.__N), n3.u = n3.__N = void 0;
  })) : (i3.__h.some(z2), i3.__h.some(B2), i3.__h = [], t2 = 0)), u2 = r2;
}, c2.diffed = function(n2) {
  v2 && v2(n2);
  var t3 = n2.__c;
  t3 && t3.__H && (t3.__H.__h.length && (f2.push(t3) !== 1 && i2 === c2.requestAnimationFrame || ((i2 = c2.requestAnimationFrame) || w2)(j2)), t3.__H.__.some(function(n3) {
    n3.u && (n3.__H = n3.u, n3.u = void 0);
  })), u2 = r2 = null;
}, c2.__c = function(n2, t3) {
  t3.some(function(n3) {
    try {
      n3.__h.some(z2), n3.__h = n3.__h.filter(function(n4) {
        return !n4.__ || B2(n4);
      });
    } catch (r3) {
      t3.some(function(n4) {
        n4.__h && (n4.__h = []);
      }), t3 = [], c2.__e(r3, n3.__v);
    }
  }), l2 && l2(n2, t3);
}, c2.unmount = function(n2) {
  m2 && m2(n2);
  var t3, r3 = n2.__c;
  r3 && r3.__H && (r3.__H.__.some(function(n3) {
    try {
      z2(n3);
    } catch (n4) {
      t3 = n4;
    }
  }), r3.__H = void 0, t3 && c2.__e(t3, r3.__v));
};
var k2 = typeof requestAnimationFrame == "function";
function w2(n2) {
  var t3, r3 = function() {
    clearTimeout(u4), k2 && cancelAnimationFrame(t3), setTimeout(n2);
  }, u4 = setTimeout(r3, 35);
  k2 && (t3 = requestAnimationFrame(r3));
}
function z2(n2) {
  var t3 = r2, u4 = n2.__c;
  typeof u4 == "function" && (n2.__c = void 0, u4()), r2 = t3;
}
function B2(n2) {
  var t3 = r2;
  n2.__c = n2.__(), r2 = t3;
}
function C2(n2, t3) {
  return !n2 || n2.length !== t3.length || t3.some(function(t4, r3) {
    return t4 !== n2[r3];
  });
}
function D2(n2, t3) {
  return typeof t3 == "function" ? t3(n2) : t3;
}

// src/shared/rpc.ts
function createRpcProxy() {
  return new Proxy({}, {
    get: (_target, method) => (...args) => chrome.runtime.sendMessage({ $rpc: method, args }).then((res) => {
      if (res && typeof res == "object" && "$err" in res) throw new Error(String(res.$err));
      return res?.$res;
    })
  });
}

// src/shared/markdown.ts
var SYMBOLS = {
  alpha: "\u03B1",
  beta: "\u03B2",
  gamma: "\u03B3",
  delta: "\u03B4",
  epsilon: "\u03F5",
  theta: "\u03B8",
  lambda: "\u03BB",
  mu: "\u03BC",
  pi: "\u03C0",
  sigma: "\u03C3",
  tau: "\u03C4",
  phi: "\u03C6",
  omega: "\u03C9",
  Delta: "\u0394",
  Sigma: "\u03A3",
  Omega: "\u03A9",
  sum: "\u2211",
  prod: "\u220F",
  int: "\u222B",
  infty: "\u221E",
  partial: "\u2202",
  nabla: "\u2207",
  forall: "\u2200",
  exists: "\u2203",
  in: "\u2208",
  subset: "\u2282",
  cup: "\u222A",
  cap: "\u2229",
  le: "\u2264",
  leq: "\u2264",
  ge: "\u2265",
  geq: "\u2265",
  ne: "\u2260",
  neq: "\u2260",
  approx: "\u2248",
  equiv: "\u2261",
  pm: "\xB1",
  times: "\xD7",
  cdot: "\xB7",
  div: "\xF7",
  to: "\u2192",
  rightarrow: "\u2192",
  Rightarrow: "\u21D2",
  leftarrow: "\u2190",
  Leftarrow: "\u21D0",
  iff: "\u21D4"
}, esc = (s3) => s3.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
function readGroup(s3, pos) {
  for (; pos < s3.length && s3[pos] === " "; ) pos++;
  if (s3[pos] !== "{") {
    if (s3[pos] === "\\") {
      let m3 = /^\\[A-Za-z]+/.exec(s3.slice(pos));
      return m3 ? [m3[0], pos + m3[0].length] : [s3[pos] || "", pos + 1];
    }
    return [s3[pos] || "", pos + 1];
  }
  let depth = 0, start = pos + 1;
  for (; pos < s3.length; pos++)
    if (s3[pos] === "{") depth++;
    else if (s3[pos] === "}" && --depth === 0) return [s3.slice(start, pos), pos + 1];
  return [s3.slice(start), s3.length];
}
function texNodes(tex) {
  let out = "", i3 = 0, wrapAtom = (raw) => `<mrow>${texNodes(raw)}</mrow>`;
  for (; i3 < tex.length; ) {
    let ch = tex[i3];
    if (/\s/.test(ch)) {
      i3++;
      continue;
    }
    let atom = "";
    if (ch === "{") {
      let [g2, next] = readGroup(tex, i3);
      atom = wrapAtom(g2), i3 = next;
    } else if (ch === "\\") {
      let m3 = /^\\([A-Za-z]+|.)/.exec(tex.slice(i3)), cmd = m3 ? m3[1] : "";
      if (i3 += m3 ? m3[0].length : 1, cmd === "frac") {
        let [num, n1] = readGroup(tex, i3), [den, n2] = readGroup(tex, n1);
        atom = `<mfrac>${wrapAtom(num)}${wrapAtom(den)}</mfrac>`, i3 = n2;
      } else if (cmd === "sqrt") {
        let [rad, n1] = readGroup(tex, i3);
        atom = `<msqrt>${wrapAtom(rad)}</msqrt>`, i3 = n1;
      } else if (cmd === "text" || cmd === "mathrm" || cmd === "mathbf") {
        let [txt, n1] = readGroup(tex, i3);
        atom = `<mtext>${esc(txt)}</mtext>`, i3 = n1;
      } else {
        if (cmd === "left" || cmd === "right")
          continue;
        cmd in SYMBOLS ? atom = `<mo>${SYMBOLS[cmd]}</mo>` : atom = `<mi>${esc(cmd)}</mi>`;
      }
    } else if (/\d/.test(ch)) {
      let m3 = /^\d+(?:\.\d+)?/.exec(tex.slice(i3));
      atom = `<mn>${m3[0]}</mn>`, i3 += m3[0].length;
    } else /[A-Za-z]/.test(ch) ? (atom = `<mi>${ch}</mi>`, i3++) : (atom = `<mo>${esc(ch)}</mo>`, i3++);
    let sub = null, sup = null;
    for (; i3 < tex.length && (tex[i3] === "_" || tex[i3] === "^" || tex[i3] === " "); ) {
      if (tex[i3] === " ") {
        i3++;
        continue;
      }
      let kind = tex[i3++], [grp, next] = readGroup(tex, i3);
      i3 = next, kind === "_" ? sub = wrapAtom(grp) : sup = wrapAtom(grp);
    }
    out += sub && sup ? `<msubsup>${atom}${sub}${sup}</msubsup>` : sub ? `<msub>${atom}${sub}</msub>` : sup ? `<msup>${atom}${sup}</msup>` : atom;
  }
  return out;
}
function texToMathML(tex, display) {
  return `<math xmlns="http://www.w3.org/1998/Math/MathML" class="katex fufu-math"${display ? ' display="block"' : ""}><mrow>${texNodes(tex.trim())}</mrow></math>`;
}
var TOKEN_RE = /(\/\/[^\n]*|\/\*[\s\S]*?\*\/|#[^\n]*)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`)|\b(const|let|var|function|return|async|await|import|export|from|class|interface|type|enum|public|private|protected|internal|sealed|record|static|readonly|using|namespace|override|virtual|def|fn|pub|struct|impl|match|if|else|for|while|switch|case|break|continue|try|catch|finally|throw|new|null|true|false|undefined|void|SELECT|FROM|WHERE|JOIN|INSERT|UPDATE|DELETE)\b|\b(0x[\da-fA-F]+|\d+(?:\.\d+)?)\b|(@[A-Za-z_]\w*)/g;
function highlightCode(code, lang) {
  let out = "", last = 0;
  for (let m3 of code.matchAll(TOKEN_RE)) {
    let idx = m3.index ?? 0;
    out += esc(code.slice(last, idx));
    let cls = m3[1] ? "hl-c" : m3[2] ? "hl-s" : m3[3] ? "hl-k" : m3[4] ? "hl-n" : "hl-a";
    out += `<span class="${cls}">${esc(m3[0])}</span>`, last = idx + m3[0].length;
  }
  out += esc(code.slice(last));
  let l3 = lang.trim().toLowerCase();
  return `<pre class="code-block">${l3 ? `<span class="code-lang">${esc(l3)}</span>` : ""}<code class="hljs${l3 ? ` language-${esc(l3)}` : ""}">${out}</code></pre>`;
}
function sanitizeHtml(dirty) {
  let cleanAttrs = dirty.replace(/<(script|iframe|object|embed|form|style|base|meta)[\s\S]*?<\/\1>/gi, "").replace(/<(script|iframe|object|embed|form|input|base|meta)\b[^>]*\/?>/gi, "").replace(/\son[a-z]+\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+)/gi, "").replace(/(href|src)\s*=\s*(["'])\s*(?:javascript|vbscript|data:text\/html)[^"']*\2/gi, '$1="#"');
  if (typeof DOMParser > "u") return cleanAttrs;
  let doc = new DOMParser().parseFromString(cleanAttrs, "text/html");
  return doc.querySelectorAll("script,iframe,object,embed,form,input,base,meta,style,link").forEach((n2) => n2.remove()), doc.querySelectorAll("*").forEach((el) => {
    for (let attr of Array.from(el.attributes)) {
      let name = attr.name.toLowerCase();
      (name.startsWith("on") || (name === "href" || name === "src") && /^(javascript|vbscript|data:text\/html)/i.test(attr.value.trim())) && el.removeAttribute(attr.name);
    }
  }), doc.body.innerHTML;
}
function renderSafeMarkdown(markdown) {
  if (!markdown) return "";
  let slots = [], hold = (html) => `@@FM${slots.push(html) - 1}@@`, src = markdown.replace(/\r\n/g, `
`);
  src = src.replace(/```([^\n`]*)\n([\s\S]*?)```/g, (_2, lang, body) => hold(highlightCode(body, lang))), src = src.replace(/`([^`\n]+)`/g, (_2, c3) => hold(`<code>${esc(c3)}</code>`)), src = src.replace(/\$\$([\s\S]+?)\$\$|\\\[([\s\S]+?)\\\]/g, (_2, a3, b2) => hold(`<div class="math-block">${texToMathML(a3 || b2, !0)}</div>`)), src = src.replace(/\\\((.+?)\\\)/g, (_2, a3) => hold(texToMathML(a3, !1))), src = src.replace(/(^|[^\\$])\$(?!\s|\d[\d.,]*\s)([^$\n]+?)\$/g, (_2, pre, expr) => `${pre}${hold(texToMathML(expr, !1))}`);
  let inline = (line) => esc(line).replace(/\*\*(.+?)\*\*/g, "<strong>$1</strong>").replace(/\*(.+?)\*/g, "<em>$1</em>").replace(/~~(.+?)~~/g, "<del>$1</del>").replace(/\[([^\]]+)\]\(([^)]+)\)/g, (_2, label, rawHref) => `<a href="${/^(https?:|mailto:|file:|chrome-extension:)/i.test(rawHref.trim()) ? rawHref.trim() : "#"}" target="_blank" rel="noopener noreferrer">${label}</a>`), blocks = [], lines = src.split(`
`);
  for (let i3 = 0; i3 < lines.length; i3++) {
    let line = lines[i3];
    if (!line.trim()) continue;
    if (/^@@FM\d+@@$/.test(line.trim())) {
      blocks.push(line.trim());
      continue;
    }
    let hm = /^(#{1,6})\s+(.+)$/.exec(line);
    if (hm) {
      blocks.push(`<h${hm[1].length}>${inline(hm[2])}</h${hm[1].length}>`);
      continue;
    }
    if (/^(---|\*\*\*|___)\s*$/.test(line)) {
      blocks.push("<hr/>");
      continue;
    }
    if (line.startsWith(">")) {
      let q3 = [];
      for (; i3 < lines.length && lines[i3].startsWith(">"); ) q3.push(inline(lines[i3++].replace(/^>\s?/, "")));
      i3--, blocks.push(`<blockquote>${q3.join("<br/>")}</blockquote>`);
      continue;
    }
    if (line.includes("|") && i3 + 1 < lines.length && /^\s*\|?[\s:-]+\|[\s|:-]*$/.test(lines[i3 + 1])) {
      let splitRow = (r3) => r3.trim().replace(/^\||\|$/g, "").split("|").map((c3) => inline(c3.trim())), head = splitRow(line).map((c3) => `<th>${c3}</th>`).join("");
      i3 += 2;
      let rows = [];
      for (; i3 < lines.length && lines[i3].includes("|") && lines[i3].trim(); )
        rows.push(`<tr>${splitRow(lines[i3++]).map((c3) => `<td>${c3}</td>`).join("")}</tr>`);
      i3--, blocks.push(`<table><thead><tr>${head}</tr></thead><tbody>${rows.join("")}</tbody></table>`);
      continue;
    }
    if (/^\s*([-*+]|\d+\.)\s+/.test(line)) {
      let tag = /^\s*\d+\./.test(line) ? "ol" : "ul", items = [];
      for (; i3 < lines.length && /^\s*([-*+]|\d+\.)\s+/.test(lines[i3]); )
        items.push(`<li>${inline(lines[i3++].replace(/^\s*([-*+]|\d+\.)\s+/, ""))}</li>`);
      i3--, blocks.push(`<${tag}>${items.join("")}</${tag}>`);
      continue;
    }
    let para = [];
    for (; i3 < lines.length && lines[i3].trim() && !/^(#{1,6}\s|>|---|\s*[-*+]\s|\s*\d+\.\s|@@FM\d+@@$)/.test(lines[i3]); )
      para.push(inline(lines[i3++]));
    i3--, blocks.push(`<p>${para.join("<br/>")}</p>`);
  }
  let assembled = blocks.join(`
`).replace(/@@FM(\d+)@@/g, (_2, idx) => slots[Number(idx)] ?? "");
  return sanitizeHtml(assembled);
}

// node_modules/preact/jsx-runtime/dist/jsxRuntime.module.js
var f3 = 0;
function u3(e3, t3, n2, o3, i3, u4) {
  t3 || (t3 = {});
  var a3, c3, p3 = t3;
  if ("ref" in p3) for (c3 in p3 = {}, t3) c3 == "ref" ? a3 = t3[c3] : p3[c3] = t3[c3];
  var l3 = { type: e3, props: p3, key: n2, ref: a3, __k: null, __: null, __b: 0, __e: null, __c: null, constructor: void 0, __v: --f3, __i: -1, __u: 0, __source: i3, __self: u4 };
  if (typeof e3 == "function" && (a3 = e3.defaultProps)) for (c3 in a3) p3[c3] === void 0 && (p3[c3] = a3[c3]);
  return l.vnode && l.vnode(l3), l3;
}

// src/panel/Composer.tsx
function Composer(p3) {
  let [showTabs, setShowTabs] = d2(!1), [showSlash, setShowSlash] = d2(!1), activeTab = p3.tabs.find((t3) => t3.active), readFiles = (files) => {
    if (files)
      for (let f4 of Array.from(files)) {
        if (!f4.type.startsWith("image/")) continue;
        let r3 = new FileReader();
        r3.onload = () => typeof r3.result == "string" && p3.onAddImg({ id: `img_${Date.now()}_${Math.random().toString(36).slice(2, 5)}`, dataUrl: r3.result, mimeType: f4.type, caption: f4.name }), r3.readAsDataURL(f4);
      }
  };
  return /* @__PURE__ */ u3("div", { className: "composer", onDragOver: (e3) => e3.preventDefault(), onDrop: (e3) => {
    e3.preventDefault(), readFiles(e3.dataTransfer?.files ?? null);
  }, children: [
    activeTab && p3.tabOwner && p3.tabOwner !== p3.sessionKey && /* @__PURE__ */ u3("div", { className: "banner-warn", children: [
      /* @__PURE__ */ u3("span", { children: [
        "\u6B64\u6807\u7B7E\u9875\u6B63\u88AB\u4F1A\u8BDD (",
        p3.tabOwner,
        ") \u5360\u7528"
      ] }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => p3.onTakeOver(activeTab.tabId), children: "\u63A5\u7BA1" })
    ] }),
    /* @__PURE__ */ u3("div", { className: "chip-row", style: { fontSize: 11.5 }, children: [
      /* @__PURE__ */ u3("select", { className: "select", style: { padding: "3px 5px", fontSize: 11.5 }, value: p3.tabMode, onChange: (e3) => {
        let m3 = e3.target.value;
        p3.onTabMode(m3), setShowTabs(m3 === "add");
      }, children: [
        /* @__PURE__ */ u3("option", { value: "follow", children: "\u8DDF\u968F\u5F53\u524D\u9875" }),
        /* @__PURE__ */ u3("option", { value: "pin", children: "\u56FA\u5B9A\u6807\u7B7E" }),
        /* @__PURE__ */ u3("option", { value: "add", children: "\u591A\u6807\u7B7E (@tabs)" }),
        /* @__PURE__ */ u3("option", { value: "none", children: "\u4E0D\u9644\u5E26" })
      ] }),
      p3.tabMode === "pin" && /* @__PURE__ */ u3("select", { className: "select", style: { flex: 1, minWidth: 0, padding: "3px 5px", fontSize: 11.5 }, value: p3.pinnedTabId ?? "", onChange: (e3) => p3.onPinTab(e3.target.value ? +e3.target.value : null), children: [
        /* @__PURE__ */ u3("option", { value: "", children: "\u9009\u62E9\u6807\u7B7E\u9875\u2026" }),
        p3.tabs.map((t3) => /* @__PURE__ */ u3("option", { value: t3.tabId, children: t3.title.slice(0, 42) }, t3.tabId))
      ] }),
      p3.tabMode === "add" && /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => setShowTabs((v3) => !v3), children: [
        "\u5DF2\u9009 ",
        p3.multiTabIds.length,
        " \u9875"
      ] }),
      p3.tabMode === "follow" && activeTab && /* @__PURE__ */ u3("span", { style: { flex: 1, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", color: "var(--muted)" }, children: activeTab.title })
    ] }),
    showTabs && /* @__PURE__ */ u3("div", { className: "card-box", style: { maxHeight: 110, overflowY: "auto" }, children: p3.tabs.map((t3) => /* @__PURE__ */ u3("label", { style: { display: "flex", gap: 6, fontSize: 12 }, children: [
      /* @__PURE__ */ u3("input", { type: "checkbox", checked: p3.multiTabIds.includes(t3.tabId), onChange: () => p3.onToggleMulti(t3.tabId) }),
      /* @__PURE__ */ u3("span", { style: { overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }, children: t3.title })
    ] }, t3.tabId)) }),
    /* @__PURE__ */ u3("div", { className: "chip-row", children: [
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onInspect, children: "\u2316 \u62FE\u53D6" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onCapture, children: "\u2702 \u622A\u56FE" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onCollectMd, children: "\u6B63\u6587 MD" }),
      /* @__PURE__ */ u3("button", { className: `btn-ghost ${p3.debuggerOn ? "active" : ""}`, onClick: p3.onToggleDbg, children: p3.debuggerOn ? "\u6293\u9519\u4E2D" : "\u6293\u9519" }),
      p3.debuggerOn && /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onSendDbg, children: "\u63D0\u53D6\u62A5\u9519" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onOpenTeach, children: "\u25CF Teach" }),
      /* @__PURE__ */ u3("button", { className: `btn-ghost ${showSlash ? "active" : ""}`, onClick: () => setShowSlash((v3) => !v3), children: [
        "/",
        p3.shortcuts.length
      ] })
    ] }),
    showSlash && /* @__PURE__ */ u3("div", { className: "card-box", style: { maxHeight: 110, overflowY: "auto" }, children: p3.shortcuts.length === 0 ? /* @__PURE__ */ u3("span", { style: { color: "var(--muted)" }, children: "\u6682\u65E0\u5FEB\u6377\u6307\u4EE4" }) : p3.shortcuts.map((s3) => /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", marginBottom: 3 }, children: [
      /* @__PURE__ */ u3("span", { children: [
        /* @__PURE__ */ u3("code", { children: [
          "/",
          s3.slash
        ] }),
        " ",
        s3.title
      ] }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => {
        setShowSlash(!1), p3.onRunShortcut(s3);
      }, children: "\u8FD0\u884C" })
    ] }, s3.id)) }),
    p3.attachments.length > 0 && /* @__PURE__ */ u3("div", { className: "chip-row", children: p3.attachments.map((a3) => /* @__PURE__ */ u3("div", { style: { position: "relative", width: 58, height: 42, border: "1px solid var(--border)", borderRadius: 6, overflow: "hidden" }, children: [
      /* @__PURE__ */ u3("img", { src: a3.dataUrl, style: { width: "100%", height: "100%", objectFit: "cover" } }),
      /* @__PURE__ */ u3("button", { onClick: () => p3.onDelImg(a3.id), style: { position: "absolute", top: 1, right: 1, background: "#000a", color: "#fff", border: 0, cursor: "pointer", fontSize: 10 }, children: "\u2715" })
    ] }, a3.id)) }),
    p3.queuedTexts.length > 0 && /* @__PURE__ */ u3("div", { className: "banner-info", style: { display: "flex", justifyContent: "space-between" }, children: [
      /* @__PURE__ */ u3("span", { children: [
        "\u6392\u961F\uFF1A",
        p3.queuedTexts.length
      ] }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onDequeue, children: "\u64A4\u56DE\u961F\u5C3E" })
    ] }),
    /* @__PURE__ */ u3(
      "textarea",
      {
        className: "textarea",
        rows: 3,
        placeholder: "Enter \u53D1\u9001\uFF0CShift+Enter \u6362\u884C\uFF0C\u652F\u6301\u7C98\u8D34/\u62D6\u5165\u622A\u56FE\u2026",
        value: p3.draft,
        onInput: (e3) => p3.onDraft(e3.target.value),
        onPaste: (e3) => {
          let dt = new DataTransfer();
          for (let it of Array.from(e3.clipboardData?.items ?? [])) if (it.type.startsWith("image/")) {
            let f4 = it.getAsFile();
            f4 && dt.items.add(f4);
          }
          dt.files.length && readFiles(dt.files);
        },
        onKeyDown: (e3) => {
          e3.key === "Enter" && !e3.shiftKey && (e3.preventDefault(), (p3.draft.trim() || p3.attachments.length) && p3.onSend(p3.busy ? { steer: !0 } : {}));
        }
      }
    ),
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", gap: 5, flexWrap: "wrap" }, children: [
      /* @__PURE__ */ u3("div", { className: "chip-row", children: [
        /* @__PURE__ */ u3("select", { className: "select", style: { maxWidth: 128, padding: "3px 5px", fontSize: 11.5 }, value: p3.model, onChange: (e3) => {
          let id = e3.target.value;
          p3.onModel(p3.models.find((m3) => m3.id === id)?.provider ?? "fumo", id);
        }, children: p3.models.length ? p3.models.map((m3) => /* @__PURE__ */ u3("option", { value: m3.id, children: m3.label }, `${m3.provider}/${m3.id}`)) : /* @__PURE__ */ u3("option", { value: p3.model, children: p3.model || "\u9ED8\u8BA4\u6A21\u578B" }) }),
        /* @__PURE__ */ u3("select", { className: "select", style: { padding: "3px 5px", fontSize: 11.5 }, value: p3.thinking, onChange: (e3) => p3.onThinking(e3.target.value), children: p3.thinkingLevels.map((l3) => /* @__PURE__ */ u3("option", { value: l3, children: [
          "T:",
          l3
        ] }, l3)) }),
        /* @__PURE__ */ u3("select", { className: "select", style: { padding: "3px 5px", fontSize: 11.5 }, value: p3.executionMode, onChange: (e3) => p3.onMode(e3.target.value), children: [
          /* @__PURE__ */ u3("option", { value: "manual", children: "manual" }),
          /* @__PURE__ */ u3("option", { value: "auto", children: "auto" }),
          /* @__PURE__ */ u3("option", { value: "full", children: "full" })
        ] }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onCompact, children: "\u538B\u7F29" })
      ] }),
      /* @__PURE__ */ u3("div", { className: "chip-row", children: [
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: p3.onSaveDraft, disabled: !p3.draft.trim() && !p3.attachments.length, children: "\u5B58\u8349\u7A3F" }),
        p3.busy ? /* @__PURE__ */ u3(S, { children: [
          /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: p3.onStop, children: "\u23F9" }),
          /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => p3.onSend({ followUp: !0 }), disabled: !p3.draft.trim() && !p3.attachments.length, children: "\u6392\u961F" }),
          /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: () => p3.onSend({ steer: !0 }), disabled: !p3.draft.trim() && !p3.attachments.length, children: "\u63D2\u8BDD" })
        ] }) : /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: () => p3.onSend({}), disabled: !p3.draft.trim() && !p3.attachments.length, children: "\u21B5" })
      ] })
    ] })
  ] });
}

// src/shared/constants.ts
var DEFAULT_SENSITIVE_DOMAIN_PATTERNS = [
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

// src/shared/schedules.ts
var parseHm = (s3) => {
  let m3 = /^(\d{1,2}):(\d{2})$/.exec(s3.trim());
  return m3 ? [Math.min(23, +m3[1]), Math.min(59, +m3[2])] : [9, 0];
}, maxDay = (y3, m0) => new Date(y3, m0 + 1, 0).getDate();
function computeNextRunMs(s3, nowMs = Date.now()) {
  if (!s3.enabled) return null;
  if (s3.mode === "once" && s3.runAtMs && s3.runAtMs > nowMs) return s3.runAtMs;
  let [h3, m3] = parseHm(s3.time), base = new Date(nowMs);
  if (base.setHours(h3, m3, 0, 0), s3.mode === "once" || s3.mode === "daily")
    return base.getTime() <= nowMs && base.setDate(base.getDate() + 1), base.getTime();
  if (s3.mode === "weekly") {
    let diff = ((s3.dayOfWeek ?? base.getDay()) - base.getDay() + 7) % 7;
    return diff === 0 && base.getTime() <= nowMs && (diff = 7), base.setDate(base.getDate() + diff), base.getTime();
  }
  if (s3.mode === "monthly") {
    let dom = Math.min(31, Math.max(1, s3.dayOfMonth ?? 1)), cur = new Date(nowMs);
    for (let k3 = 0; k3 < 24; k3++) {
      let y3 = cur.getFullYear() + Math.floor((cur.getMonth() + k3) / 12), mo = (cur.getMonth() + k3) % 12, c3 = new Date(y3, mo, Math.min(dom, maxDay(y3, mo)), h3, m3, 0, 0);
      if (c3.getTime() > nowMs) return c3.getTime();
    }
  }
  if (s3.mode === "yearly") {
    let mo = Math.min(11, Math.max(0, (s3.month ?? 1) - 1)), dom = Math.min(31, Math.max(1, s3.dayOfMonth ?? 1));
    for (let y3 = new Date(nowMs).getFullYear(), end = y3 + 5; y3 < end; y3++) {
      let c3 = new Date(y3, mo, Math.min(dom, maxDay(y3, mo)), h3, m3, 0, 0);
      if (c3.getTime() > nowMs) return c3.getTime();
    }
  }
  return null;
}
function formatScheduleSummary(s3) {
  if (!s3?.enabled) return "\u672A\u5F00\u542F\u5B9A\u65F6";
  let w3 = ["\u5468\u65E5", "\u5468\u4E00", "\u5468\u4E8C", "\u5468\u4E09", "\u5468\u56DB", "\u5468\u4E94", "\u5468\u516D"];
  return s3.mode === "once" ? `\u5355\u6B21 \xB7 ${s3.nextRunMs ? new Date(s3.nextRunMs).toLocaleString() : s3.time}` : s3.mode === "daily" ? `\u6BCF\u5929 ${s3.time}` : s3.mode === "weekly" ? `\u6BCF${w3[s3.dayOfWeek ?? 1]} ${s3.time}` : s3.mode === "monthly" ? `\u6BCF\u6708 ${s3.dayOfMonth ?? 1} \u65E5 ${s3.time}` : `\u6BCF\u5E74 ${s3.month ?? 1} \u6708 ${s3.dayOfMonth ?? 1} \u65E5 ${s3.time}`;
}

// src/shared/redaction.ts
var SECRET_HEADERS = /* @__PURE__ */ new Set([
  "authorization",
  "proxy-authorization",
  "cookie",
  "set-cookie",
  "x-api-key",
  "x-auth-token",
  "x-csrf-token",
  "x-xsrf-token",
  "x-session-token",
  "x-access-token"
]), SECRET_QUERY = /* @__PURE__ */ new Set([
  "token",
  "access_token",
  "id_token",
  "refresh_token",
  "api_key",
  "apikey",
  "key",
  "secret",
  "password",
  "passwd",
  "code",
  "auth",
  "signature",
  "x-amz-signature",
  "x-amz-security-token"
]);
function redactText(s3) {
  return s3 && s3.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]").replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]").replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3").replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
}
function redactUrl(rawUrl) {
  if (!rawUrl) return rawUrl;
  try {
    let u4 = new URL(rawUrl);
    (u4.username || u4.password) && (u4.username = u4.username ? "[REDACTED]" : "", u4.password = u4.password ? "[REDACTED]" : "");
    for (let k3 of Array.from(u4.searchParams.keys()))
      SECRET_QUERY.has(k3.toLowerCase()) && u4.searchParams.set(k3, "[REDACTED]");
    return redactText(u4.toString());
  } catch {
    return redactText(rawUrl);
  }
}
function redactHeaders(headers) {
  let out = {};
  if (!headers) return out;
  let pairs = Array.isArray(headers) ? headers.map((h3) => [h3.name, h3.value]) : Object.entries(headers);
  for (let [k3, v3] of pairs)
    k3 && (out[k3] = SECRET_HEADERS.has(k3.toLowerCase()) ? "[REDACTED]" : redactText(String(v3 ?? "")));
  return out;
}

// src/panel/Panels.tsx
var rpc = createRpcProxy();
function GitDiffPane({ projectPath }) {
  let [files, setFiles] = d2([]), [selected, setSelected] = d2(null), [hunks, setHunks] = d2([]), [err, setErr] = d2(null), load = q2(async () => {
    if (projectPath) {
      setErr(null);
      try {
        let d3 = await rpc.gitChanges(projectPath);
        setFiles(d3?.files ?? []), d3?.error && setErr(d3.error);
      } catch (e3) {
        setErr(e3 instanceof Error ? e3.message : String(e3));
      }
    }
  }, [projectPath]);
  return h2(() => {
    setSelected(null), setHunks([]), load();
  }, [load]), /* @__PURE__ */ u3("div", { style: { display: "flex", flexDirection: "column", flex: 1, minHeight: 0 }, children: [
    /* @__PURE__ */ u3("div", { className: "topbar", style: { justifyContent: "space-between" }, children: [
      /* @__PURE__ */ u3("strong", { children: [
        "Git \u53D8\u66F4 (",
        files.length,
        ")"
      ] }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: load, children: "\u27F3" })
    ] }),
    err && /* @__PURE__ */ u3("div", { className: "banner-warn", style: { margin: 8 }, children: err }),
    /* @__PURE__ */ u3("div", { className: "scroll-y", style: { display: "flex", flexDirection: "column", gap: 5 }, children: [
      projectPath ? files.map((f4) => /* @__PURE__ */ u3(
        "button",
        {
          className: `btn-ghost ${selected === f4.path ? "active" : ""}`,
          style: { justifyContent: "space-between", width: "100%" },
          onClick: async () => {
            setSelected(f4.path);
            let d3 = await rpc.gitDiff(projectPath, f4.path);
            setHunks(d3?.hunks ?? []), d3?.error && setErr(d3.error);
          },
          children: [
            /* @__PURE__ */ u3("span", { style: { overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }, children: f4.path }),
            /* @__PURE__ */ u3("span", { style: { fontSize: 11 }, children: [
              /* @__PURE__ */ u3("span", { style: { color: "#34d399" }, children: [
                "+",
                f4.addedLines
              ] }),
              " ",
              /* @__PURE__ */ u3("span", { style: { color: "#ef4444" }, children: [
                "-",
                f4.removedLines
              ] })
            ] })
          ]
        },
        f4.path
      )) : /* @__PURE__ */ u3("span", { style: { color: "var(--muted)" }, children: "\u6253\u5F00\u4F1A\u8BDD\u540E\u67E5\u770B\u5DE5\u4F5C\u533A\u53D8\u66F4" }),
      selected && hunks.length > 0 && /* @__PURE__ */ u3("div", { className: "card-box", style: { padding: 0, overflow: "hidden", marginTop: 4 }, children: [
        /* @__PURE__ */ u3("div", { style: { padding: "4px 8px", borderBottom: "1px solid var(--border)", fontSize: 11.5, fontWeight: 600 }, children: selected }),
        /* @__PURE__ */ u3("div", { style: { maxHeight: 340, overflow: "auto", fontFamily: "Consolas,monospace", fontSize: 11.5 }, children: hunks.map((h3, i3) => /* @__PURE__ */ u3("div", { children: [
          /* @__PURE__ */ u3("div", { style: { padding: "2px 8px", background: "var(--surface)", color: "var(--accent)" }, children: h3.header }),
          h3.lines.map((l3, j3) => /* @__PURE__ */ u3("div", { className: l3.kind === "Add" ? "diff-add" : l3.kind === "Remove" ? "diff-rem" : "diff-ctx", style: { padding: "1px 8px", whiteSpace: "pre" }, children: [
            l3.kind === "Add" ? "+" : l3.kind === "Remove" ? "-" : " ",
            " ",
            l3.text
          ] }, j3))
        ] }, i3)) })
      ] })
    ] })
  ] });
}
function InspectPane({ inspect, onInject, onCopy }) {
  return inspect ? /* @__PURE__ */ u3("div", { className: "scroll-y", style: { display: "flex", flexDirection: "column", gap: 8 }, children: [
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", alignItems: "center" }, children: [
      /* @__PURE__ */ u3("strong", { children: [
        "Inspect Pro \xB7 <",
        inspect.tagName,
        ">"
      ] }),
      /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: () => onInject(inspect), children: "\u9001\u5165\u8349\u7A3F" })
    ] }),
    inspect.screenshotDataUrl && /* @__PURE__ */ u3("img", { src: inspect.screenshotDataUrl, alt: "el", style: { maxWidth: "100%", borderRadius: 6, border: "1px solid var(--border)" } }),
    /* @__PURE__ */ u3("div", { className: "card-box", children: [
      /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between" }, children: [
        /* @__PURE__ */ u3("b", { children: "CSS \u9009\u62E9\u5668" }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => onCopy(inspect.selector), children: "\u590D\u5236" })
      ] }),
      /* @__PURE__ */ u3("pre", { className: "code-block", children: inspect.selector }),
      /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between" }, children: [
        /* @__PURE__ */ u3("b", { children: "Playwright" }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => onCopy(inspect.playwrightSelector), children: "\u590D\u5236" })
      ] }),
      /* @__PURE__ */ u3("pre", { className: "code-block", children: inspect.playwrightSelector })
    ] }),
    inspect.framework.kind !== "unknown" && /* @__PURE__ */ u3("div", { className: "card-box", children: [
      /* @__PURE__ */ u3("b", { children: [
        inspect.framework.kind.toUpperCase(),
        " \xB7 ",
        inspect.framework.componentName || "\u7EC4\u4EF6"
      ] }),
      inspect.framework.sourceFile && /* @__PURE__ */ u3("div", { children: [
        "\u6E90\u7801\uFF1A",
        /* @__PURE__ */ u3("code", { children: [
          inspect.framework.sourceFile,
          ":",
          inspect.framework.lineNumber ?? 1
        ] })
      ] }),
      inspect.framework.componentChain.length > 0 && /* @__PURE__ */ u3("div", { style: { color: "var(--muted)", marginTop: 3 }, children: inspect.framework.componentChain.slice(0, 6).join(" \u2190 ") })
    ] }),
    /* @__PURE__ */ u3("div", { className: "card-box", style: { fontSize: 12, display: "flex", flexDirection: "column", gap: 3 }, children: [
      /* @__PURE__ */ u3("div", { children: [
        "\u5C3A\u5BF8\uFF1A",
        inspect.rect.width,
        "\xD7",
        inspect.rect.height,
        " (DPR ",
        inspect.rect.dpr,
        ") \xB7 \u5185\u5BB9 ",
        inspect.boxModel.content.width,
        "\xD7",
        inspect.boxModel.content.height
      ] }),
      /* @__PURE__ */ u3("div", { children: [
        "\u76D2\u6A21\u578B\uFF1AMargin ",
        inspect.boxModel.margin.join("/"),
        " \xB7 Border ",
        inspect.boxModel.border.join("/"),
        " \xB7 Padding ",
        inspect.boxModel.padding.join("/")
      ] }),
      inspect.flexGrid && /* @__PURE__ */ u3("div", { children: [
        "\u5E03\u5C40\uFF1A",
        inspect.flexGrid.display,
        inspect.flexGrid.flexDirection ? ` (${inspect.flexGrid.flexDirection})` : "",
        inspect.flexGrid.gap && inspect.flexGrid.gap !== "normal" ? ` \xB7 gap ${inspect.flexGrid.gap}` : "",
        inspect.flexGrid.gridTemplateColumns ? ` \xB7 cols ${inspect.flexGrid.gridTemplateColumns}` : ""
      ] }),
      /* @__PURE__ */ u3("div", { children: [
        "\u5B57\u4F53\uFF1A",
        inspect.computedStyle.fontSize,
        " \xB7 ",
        inspect.computedStyle.color,
        " \xB7 ARIA: ",
        inspect.aria.role || "-",
        ' "',
        inspect.aria.name,
        '"'
      ] })
    ] })
  ] }) : /* @__PURE__ */ u3("div", { style: { padding: 14, color: "var(--muted)" }, children: "\u70B9\u51FB\u201C\u62FE\u53D6\u201D\u6216\u6309 Ctrl+Shift+X \u67E5\u770B\u76D2\u6A21\u578B\u3001ARIA \u4E0E React/Vue \u6E90\u7801\u7EBF\u7D22\u3002" });
}
function TeachModal({ open, recording, steps, activeUrl, onSave, onClose }) {
  let [slash, setSlash] = d2("check-flow"), [title, setTitle] = d2("\u7F51\u9875\u5DE5\u4F5C\u6D41"), [narration, setNarration] = d2(""), [listening, setListening] = d2(!1), [schedEnabled, setSchedEnabled] = d2(!1), [mode2, setMode] = d2("daily"), [time, setTime] = d2("09:00"), [dow, setDow] = d2(1), [dom, setDom] = d2(1), recRef = A2(null), sched = T2(() => {
    if (!schedEnabled) return;
    let base = { id: "s", enabled: !0, mode: mode2, time, dayOfWeek: dow, dayOfMonth: dom };
    return base.nextRunMs = computeNextRunMs(base) ?? void 0, base;
  }, [schedEnabled, mode2, time, dow, dom]);
  if (!open) return null;
  let toggleVoice = () => {
    if (listening)
      return recRef.current?.stop(), setListening(!1);
    let SR = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!SR) return setNarration((p3) => (p3 ? p3 + `
` : "") + "[\u672A\u68C0\u6D4B\u5230 Web Speech \u8BC6\u522B\uFF0C\u53EF\u76F4\u63A5\u8F93\u5165\u8BF4\u660E]");
    let rec = new SR();
    rec.lang = "zh-CN", rec.continuous = !0, rec.onresult = (e3) => {
      let txt = [...e3.results].slice(e3.resultIndex).filter((r3) => r3.isFinal).map((r3) => r3[0].transcript).join(" ");
      txt && setNarration((p3) => (p3 ? p3 + " " : "") + txt);
    }, rec.onend = rec.onerror = () => setListening(!1), recRef.current = rec, setListening(!0), rec.start();
  }, domain = (() => {
    try {
      return new URL(activeUrl).hostname;
    } catch {
      return "*";
    }
  })();
  return /* @__PURE__ */ u3("div", { className: "modal-mask", children: /* @__PURE__ */ u3("div", { className: "modal-card", children: [
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between" }, children: [
      /* @__PURE__ */ u3("strong", { children: "Teach \u5F55\u5236\u4E0E\u5B9A\u65F6\u5DE5\u4F5C\u6D41" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: onClose, children: "\u2715" })
    ] }),
    /* @__PURE__ */ u3("div", { className: "chip-row", children: [
      recording ? /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: () => void rpc.stopTeach(), children: "\u505C\u6B62\u5F55\u5236" }) : /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: () => void rpc.startTeach(), children: "\u5F00\u59CB\u5F55\u5236" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => void rpc.clearTeach(), disabled: !steps.length, children: [
        "\u6E05\u7A7A (",
        steps.length,
        ")"
      ] }),
      /* @__PURE__ */ u3("button", { className: `btn-ghost ${listening ? "active" : ""}`, onClick: toggleVoice, children: listening ? "\u505C\u6B62\u8BED\u97F3" : "\u8BED\u97F3\u65C1\u767D" })
    ] }),
    /* @__PURE__ */ u3("div", { style: { display: "grid", gridTemplateColumns: "1fr 1fr", gap: 6 }, children: [
      /* @__PURE__ */ u3("input", { className: "input", value: slash, onInput: (e3) => setSlash(e3.target.value), placeholder: "slash \u547D\u4EE4" }),
      /* @__PURE__ */ u3("input", { className: "input", value: title, onInput: (e3) => setTitle(e3.target.value), placeholder: "\u6807\u9898" })
    ] }),
    /* @__PURE__ */ u3("textarea", { className: "textarea", rows: 3, value: narration, onInput: (e3) => setNarration(e3.target.value), placeholder: "\u53EF\u9009\u65C1\u767D\u8BF4\u660E\u2026" }),
    steps.length > 0 && /* @__PURE__ */ u3("div", { className: "card-box", style: { maxHeight: 110, overflowY: "auto", fontSize: 11.5 }, children: steps.map((s3, i3) => /* @__PURE__ */ u3("div", { children: [
      i3 + 1,
      ". ",
      s3.kind,
      " \xB7 ",
      s3.name || s3.selector
    ] }, i3)) }),
    /* @__PURE__ */ u3("div", { className: "card-box", children: [
      /* @__PURE__ */ u3("label", { style: { display: "flex", gap: 6, alignItems: "center" }, children: [
        /* @__PURE__ */ u3("input", { type: "checkbox", checked: schedEnabled, onChange: (e3) => setSchedEnabled(e3.target.checked) }),
        /* @__PURE__ */ u3("b", { children: "Chrome Alarms \u5B9A\u65F6\u6267\u884C" })
      ] }),
      schedEnabled && /* @__PURE__ */ u3("div", { className: "chip-row", style: { marginTop: 6 }, children: [
        /* @__PURE__ */ u3("select", { className: "select", value: mode2, onChange: (e3) => setMode(e3.target.value), children: [
          /* @__PURE__ */ u3("option", { value: "once", children: "\u5355\u6B21" }),
          /* @__PURE__ */ u3("option", { value: "daily", children: "\u6BCF\u5929" }),
          /* @__PURE__ */ u3("option", { value: "weekly", children: "\u6BCF\u5468" }),
          /* @__PURE__ */ u3("option", { value: "monthly", children: "\u6BCF\u6708" }),
          /* @__PURE__ */ u3("option", { value: "yearly", children: "\u6BCF\u5E74" })
        ] }),
        /* @__PURE__ */ u3("input", { className: "input", type: "time", value: time, onChange: (e3) => setTime(e3.target.value) }),
        mode2 === "weekly" && /* @__PURE__ */ u3("select", { className: "select", value: dow, onChange: (e3) => setDow(+e3.target.value), children: ["\u65E5", "\u4E00", "\u4E8C", "\u4E09", "\u56DB", "\u4E94", "\u516D"].map((n2, i3) => /* @__PURE__ */ u3("option", { value: i3, children: [
          "\u5468",
          n2
        ] }, i3)) }),
        (mode2 === "monthly" || mode2 === "yearly") && /* @__PURE__ */ u3("input", { className: "input", type: "number", min: 1, max: 31, style: { width: 60 }, value: dom, onChange: (e3) => setDom(+e3.target.value) }),
        sched && /* @__PURE__ */ u3("span", { style: { color: "var(--muted)", fontSize: 11.5 }, children: formatScheduleSummary(sched) })
      ] })
    ] }),
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "flex-end", gap: 8 }, children: [
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: onClose, children: "\u5173\u95ED" }),
      /* @__PURE__ */ u3("button", { className: "btn-primary", disabled: !slash.trim(), onClick: async () => {
        await onSave({ slash, title, domain, steps, narration, schedule: sched }), onClose();
      }, children: "\u4FDD\u5B58" })
    ] })
  ] }) });
}
function SettingsModal({ open, hosts, nativeConnected, nativeError, sensitiveDomains, onReload, onClose }) {
  let [url, setUrl] = d2("http://127.0.0.1:54321"), [code, setCode] = d2(""), [label, setLabel] = d2("\u8FDC\u7A0B\u4E3B\u673A"), [msg, setMsg] = d2(""), [domTxt, setDomTxt] = d2(sensitiveDomains.join(`
`));
  if (!open) return null;
  let remoteHosts = hosts.filter((h3) => h3.hostType === "remote");
  return /* @__PURE__ */ u3("div", { className: "modal-mask", children: /* @__PURE__ */ u3("div", { className: "modal-card", children: [
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between" }, children: [
      /* @__PURE__ */ u3("strong", { children: "\u8FDE\u63A5\u914D\u5BF9\u3001\u5B89\u5168\u57DF\u540D\u4E0E Native Host" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: onClose, children: "\u2715" })
    ] }),
    /* @__PURE__ */ u3("div", { className: "card-box", style: { fontSize: 12 }, children: [
      /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", alignItems: "center" }, children: [
        /* @__PURE__ */ u3("b", { children: [
          "Native Messaging\uFF1A",
          nativeConnected ? "\u5DF2\u8FDE\u63A5 (\u514D PIN)" : "\u672A\u8FDE\u63A5"
        ] }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => {
          navigator.clipboard.writeText(`fufucode browser-relay install --id ${chrome.runtime.id}`), setMsg("\u5DF2\u590D\u5236\u5B89\u88C5\u547D\u4EE4");
        }, children: "\u590D\u5236\u5B89\u88C5\u547D\u4EE4" })
      ] }),
      !nativeConnected && nativeError && /* @__PURE__ */ u3("div", { style: { color: "var(--muted)", marginTop: 4 }, children: nativeError })
    ] }),
    /* @__PURE__ */ u3("div", { className: "card-box", style: { display: "flex", flexDirection: "column", gap: 6 }, children: [
      /* @__PURE__ */ u3("b", { children: "\u6DFB\u52A0\u5C40\u57DF\u7F51 / \u672C\u673A\u914D\u5BF9 (6 \u4F4D\u7801\u6216 4 \u4F4D PIN)" }),
      /* @__PURE__ */ u3("input", { className: "input", value: url, onInput: (e3) => setUrl(e3.target.value), placeholder: "http://127.0.0.1:54321" }),
      /* @__PURE__ */ u3("div", { style: { display: "grid", gridTemplateColumns: "1fr 120px", gap: 6 }, children: [
        /* @__PURE__ */ u3("input", { className: "input", value: label, onInput: (e3) => setLabel(e3.target.value), placeholder: "\u5907\u6CE8" }),
        /* @__PURE__ */ u3("input", { className: "input", value: code, onInput: (e3) => setCode(e3.target.value), placeholder: "\u914D\u5BF9\u7801/PIN" })
      ] }),
      msg && /* @__PURE__ */ u3("div", { className: "banner-info", children: msg }),
      /* @__PURE__ */ u3(
        "button",
        {
          className: "btn-primary",
          style: { alignSelf: "flex-end" },
          disabled: !url.trim() || !code.trim(),
          onClick: async () => {
            let r3 = await rpc.pairRemote(url, code, label);
            setMsg(r3.ok ? "\u914D\u5BF9\u6210\u529F" : r3.error || "\u5931\u8D25"), r3.ok && (setCode(""), await onReload());
          },
          children: "\u914D\u5BF9"
        }
      )
    ] }),
    remoteHosts.length > 0 && /* @__PURE__ */ u3("div", { className: "card-box", children: remoteHosts.map((h3) => /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", marginBottom: 4 }, children: [
      /* @__PURE__ */ u3("span", { children: [
        h3.label,
        " (",
        h3.url,
        ")"
      ] }),
      /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: async () => {
        await rpc.removeRemote(h3.id), await onReload();
      }, children: "\u79FB\u9664" })
    ] }, h3.id)) }),
    /* @__PURE__ */ u3("div", { className: "card-box", style: { display: "flex", flexDirection: "column", gap: 6 }, children: [
      /* @__PURE__ */ u3("b", { children: [
        "\u81EA\u5B9A\u4E49\u654F\u611F\u57DF\u540D\u89C4\u5219 (\u5185\u7F6E: ",
        DEFAULT_SENSITIVE_DOMAIN_PATTERNS.slice(0, 4).join(", "),
        ")"
      ] }),
      /* @__PURE__ */ u3("textarea", { className: "textarea", rows: 3, value: domTxt, onInput: (e3) => setDomTxt(e3.target.value), placeholder: "\u6BCF\u884C\u4E00\u4E2A\u57DF\u540D\u901A\u914D\u7B26\u2026" }),
      /* @__PURE__ */ u3("button", { className: "btn-primary", style: { alignSelf: "flex-end" }, onClick: async () => {
        await rpc.setSensitiveDomains(domTxt.split(/\r?\n/).map((x2) => x2.trim()).filter(Boolean)), setMsg("\u5DF2\u4FDD\u5B58\u5B89\u5168\u57DF\u540D\u89C4\u5219");
      }, children: "\u4FDD\u5B58\u89C4\u5219" })
    ] })
  ] }) });
}
function DevToolsView() {
  let tabId = chrome.devtools.inspectedWindow.tabId, [failures, setFailures] = d2([]), [nodeInfo, setNodeInfo] = d2({}), [status, setStatus] = d2(""), [capturing, setCapturing] = d2(!1), scan = q2(() => {
    chrome.devtools.network.getHAR((har) => {
      let bad = (har?.entries ?? []).filter((e3) => (e3.response?.status ?? 0) >= 400 || (e3.response?.status ?? 0) === 0).map((e3) => ({
        method: e3.request?.method || "GET",
        url: redactUrl(e3.request?.url || ""),
        status: e3.response?.status || 0,
        statusText: e3.response?.statusText || "",
        requestHeaders: redactHeaders(e3.request?.headers),
        responseBodySnippet: e3.response?.content?.text ? redactText(e3.response.content.text.slice(0, 1200)) : void 0,
        timestamp: e3.startedDateTime || ""
      }));
      setFailures(bad.slice(-40).reverse());
    }), chrome.devtools.inspectedWindow.eval(`(() => {
      const errs = [...document.querySelectorAll('vite-error-overlay,nextjs-portal')].map(n => n.shadowRoot?.textContent?.trim().slice(0, 1800)).filter(Boolean);
      const el = $0; if (!el) return { devErrors: errs, pageUrl: location.href };
      const fk = Object.keys(el).find(k => k.startsWith('__reactFiber$') || k.startsWith('__reactInternalInstance$'));
      let chain = [], src, line; let f = fk ? el[fk] : (el.__vueParentComponent || el.__vue__);
      for (let i = 0; i < 16 && f; i++, f = f.return || f.parent || f.$parent) {
        const t = f.type || f.$options, n = typeof t === 'function' ? (t.displayName || t.name) : (t?.displayName || t?.name || t?.__name || t?.render?.displayName || t?.render?.name);
        if (n) chain.push(n);
        src ||= f._debugSource?.fileName || t?.__file;
        line ||= f._debugSource?.lineNumber;
        if (!src && typeof f._debugStack?.stack === 'string') { const m = /\\((?:https?:\\/\\/[^/]+)?([^():\\s]+):(\\d+):\\d+\\)/.exec(f._debugStack.stack); if (m) { src = m[1]; line = +m[2]; } }
      }
      return { selector: el.tagName.toLowerCase() + (el.id ? '#' + el.id : ''), componentName: chain[0], chain, sourceFile: src, lineNumber: line, devErrors: errs, pageUrl: location.href };
    })()`, (r3, e3) => {
      !e3 && r3 && setNodeInfo(r3);
    });
  }, []);
  return h2(() => {
    scan();
    let onReq = (req) => {
      (req.response?.status ?? 0) >= 400 && scan();
    };
    return chrome.devtools.network.onRequestFinished.addListener(onReq), () => chrome.devtools.network.onRequestFinished.removeListener(onReq);
  }, [scan]), /* @__PURE__ */ u3("div", { className: "scroll-y", style: { display: "flex", flexDirection: "column", gap: 10 }, children: [
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", alignItems: "center" }, children: [
      /* @__PURE__ */ u3("strong", { children: "FuFuCode F12 \u8BCA\u65AD (\u96F6\u9EC4\u6761 HAR + \u7EC4\u4EF6\u900F\u89C6)" }),
      /* @__PURE__ */ u3("div", { className: "chip-row", children: [
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: scan, children: "\u5237\u65B0" }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
          try {
            let r3 = await rpc.toggleErrorCapture(tabId);
            setCapturing(r3.attached), setStatus(r3.attached ? "Console \u6355\u83B7\u5DF2\u5F00\u542F" : "\u5DF2\u505C\u6B62");
          } catch (e3) {
            setStatus(e3 instanceof Error ? e3.message : String(e3));
          }
        }, children: capturing ? "\u505C\u6B62\u6293\u9519" : "\u9644\u52A0 Console" }),
        /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: async () => {
          let cleanUrl = redactUrl(nodeInfo.pageUrl || ""), txt = [
            ...nodeInfo.devErrors?.length ? ["## \u5F00\u53D1\u62A5\u9519", ...nodeInfo.devErrors.map(redactText)] : [],
            ...failures.length ? ["## 4xx/5xx \u8BF7\u6C42", ...failures.slice(0, 15).map((f4) => `- [${f4.status}] ${f4.method} \`${f4.url}\`${f4.responseBodySnippet ? `
  \`\`\`
  ${f4.responseBodySnippet.slice(0, 500)}
  \`\`\`` : ""}`)] : [],
            ...nodeInfo.selector ? [`## $0: \`${nodeInfo.selector}\` (${nodeInfo.componentName || "-"} ${nodeInfo.sourceFile ? `${nodeInfo.sourceFile}:${nodeInfo.lineNumber ?? 1}` : ""})`] : []
          ].join(`
`), r3 = await rpc.panelCollect({ tabId, url: cleanUrl, kind: "F12 \u8BCA\u65AD", title: `HAR(${failures.length})`, content: txt });
          setStatus(r3.ok ? r3.message || "\u5DF2\u53D1\u9001" : "\u53D1\u9001\u5931\u8D25");
        }, children: "\u9001\u5165 FuFuCode" })
      ] })
    ] }),
    status && /* @__PURE__ */ u3("div", { className: "banner-info", children: status }),
    nodeInfo.selector && /* @__PURE__ */ u3("div", { className: "card-box", children: [
      /* @__PURE__ */ u3("b", { children: "$0" }),
      " ",
      /* @__PURE__ */ u3("code", { children: nodeInfo.selector }),
      " ",
      nodeInfo.componentName && `\xB7 ${nodeInfo.componentName}`,
      " ",
      nodeInfo.sourceFile && `(${nodeInfo.sourceFile}:${nodeInfo.lineNumber ?? 1})`
    ] }),
    /* @__PURE__ */ u3("div", { className: "card-box", children: [
      /* @__PURE__ */ u3("b", { children: [
        "\u5F02\u5E38\u8BF7\u6C42 (",
        failures.length,
        ")"
      ] }),
      failures.map((f4, i3) => /* @__PURE__ */ u3("div", { style: { marginTop: 6, fontSize: 12 }, children: [
        /* @__PURE__ */ u3("span", { style: { color: "#ef4444" }, children: [
          "[",
          f4.status,
          "]"
        ] }),
        " ",
        f4.method,
        " ",
        /* @__PURE__ */ u3("code", { children: f4.url })
      ] }, i3))
    ] })
  ] });
}

// src/panel/App.tsx
var rpc2 = createRpcProxy();
function normalizeUiReq(raw) {
  let pl = raw?.payload && typeof raw.payload == "object" ? raw.payload : {};
  return {
    id: String(raw?.id ?? ""),
    method: raw?.method ?? "confirm",
    title: raw?.title ?? pl.title,
    message: raw?.message ?? pl.message ?? raw?.summary,
    toolName: raw?.toolName ?? pl.toolName,
    arguments: raw?.arguments ?? (typeof pl == "string" ? pl : void 0),
    directory: raw?.directory ?? pl.directory,
    shell: raw?.shell ?? pl.shell,
    command: raw?.command ?? pl.command,
    allowSession: !!(raw?.allowSession ?? pl.allowSession),
    securityRequired: !!(raw?.securityRequired ?? pl.securityRequired),
    options: raw?.options ?? pl.options,
    placeholder: raw?.placeholder ?? pl.placeholder,
    prefill: raw?.prefill ?? pl.prefill,
    receivedAtUtc: raw?.receivedAtUtc,
    timeoutSec: raw?.timeoutSec
  };
}
function normalizeSnapshot(raw) {
  if (!raw || typeof raw != "object") return raw;
  let s3 = raw.session ?? {}, entries = (Array.isArray(raw.entries) ? raw.entries : Array.isArray(raw.messages) ? raw.messages : []).map((m3) => ({
    id: String(m3.id ?? ""),
    parentId: m3.parentId ?? null,
    role: m3.role ?? "assistant",
    timestampUtc: m3.timestampUtc ?? "",
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    blocks: (m3.blocks ?? []).map((b2) => ({
      kind: b2.kind === "toolCall" ? "ToolCall" : b2.kind === "thinking" ? "Thinking" : b2.kind === "text" ? "Text" : b2.kind ?? "Text",
      text: b2.text,
      toolName: b2.toolName,
      toolCallId: b2.toolCallId,
      arguments: b2.arguments ?? b2.inputJson,
      output: b2.output,
      isError: b2.isError,
      mimeType: b2.mimeType,
      data: b2.data
    }))
  }));
  return {
    session: {
      id: s3.id ?? "",
      projectId: s3.projectId ?? "",
      projectPath: s3.projectPath ?? "",
      projectName: s3.projectName ?? "",
      name: s3.name ?? null,
      backend: s3.backend ?? "fumo",
      activity: s3.activity ?? "Idle",
      model: s3.model ?? null,
      thinking: s3.thinking ?? s3.thinkingLevel ?? "off",
      executionMode: s3.executionMode ?? "manual"
    },
    pendingUi: Array.isArray(raw.pendingUi) ? raw.pendingUi.map(normalizeUiReq) : [],
    queuedTexts: raw.queuedTexts ?? s3.queuedTexts ?? [],
    entries,
    hasMoreEntries: !!(raw.hasMoreEntries ?? raw.hasEarlier)
  };
}
function App() {
  let isFullTab = T2(() => new URLSearchParams(location.search).get("mode") === "fulltab", []), [drawerTab, setDrawerTab] = d2("chat"), [rightTab, setRightTab] = d2("diff"), [hosts, setHosts] = d2([]), [selectedHostId, setSelectedHostId] = d2(null), [nativeConnected, setNativeConnected] = d2(!1), [nativeError, setNativeError] = d2(null), [reverseConnected, setReverseConnected] = d2(!1), [tree, setTree] = d2(null), [snapshot, setSnapshot] = d2(null), [streamText, setStreamText] = d2(""), [streamThink, setStreamThink] = d2(""), [activeTools, setActiveTools] = d2([]), [models, setModels] = d2([]), [thinkingLevels, setThinkingLevels] = d2(["off", "low", "medium", "high", "xhigh", "max"]), [tabs, setTabs] = d2([]), [activeTabInfo, setActiveTabInfo] = d2(null), [tabMode, setTabMode] = d2("follow"), [pinnedTabId, setPinnedTabId] = d2(null), [multiTabIds, setMultiTabIds] = d2([]), [debuggerOn, setDebuggerOn] = d2(!1), [draft, setDraft] = d2(""), [attachments, setAttachments] = d2([]), [inspectResult, setInspectResult] = d2(null), [pendingUi, setPendingUi] = d2([]), [reverseConfirms, setReverseConfirms] = d2([]), [uiTexts, setUiTexts] = d2({}), [teachOpen, setTeachOpen] = d2(!1), [teachState, setTeachState] = d2({ recording: !1, steps: [] }), [shortcuts, setShortcuts] = d2([]), [settingsOpen, setSettingsOpen] = d2(!1), [sensitiveDomains, setSensitiveDomains] = d2([]), [toast, setToast] = d2(null), bottomRef = A2(null), flash = q2((m3) => {
    setToast(m3), setTimeout(() => setToast((p3) => p3 === m3 ? null : p3), 3e3);
  }, []), refreshMeta = q2(async (sid) => {
    let [t3, m3] = await Promise.all([rpc2.workspaceTree().catch(() => null), rpc2.getModels(sid || "").catch(() => null)]);
    if (t3 && setTree(t3), m3 && typeof m3 == "object") {
      let d3 = m3;
      setModels(d3.models ?? []), Array.isArray(d3.thinkingLevels) && setThinkingLevels(d3.thinkingLevels);
    }
  }, []), openSession = q2(async (sid) => {
    try {
      let snap = normalizeSnapshot(await rpc2.openSession(sid));
      setSnapshot(snap), setPendingUi(snap?.pendingUi ?? []), setStreamText(""), setStreamThink(""), setActiveTools([]), isFullTab || setDrawerTab("chat"), refreshMeta(sid);
    } catch (e3) {
      flash(e3 instanceof Error ? e3.message : String(e3));
    }
  }, [flash, isFullTab, refreshMeta]), boot = q2(async () => {
    let res = await rpc2.initPanel();
    if (setHosts(res.hosts ?? []), setSelectedHostId(res.selectedHostId), setNativeConnected(res.nativeConnected), setNativeError(res.nativeError), setTabs(res.tabs ?? []), setActiveTabInfo(res.activeTab), setTeachState(res.teachState), setShortcuts(res.shortcuts ?? []), setSensitiveDomains(res.customSensitiveDomains ?? []), setReverseConfirms(res.pendingConfirmations ?? []), res.pendingDrafts?.attachments?.length) {
      setAttachments((p3) => [
        ...p3,
        ...res.pendingDrafts.attachments.map((a3, idx) => ({ id: `att_${Date.now()}_${idx}`, dataUrl: a3.dataUrl, mimeType: "image/png", caption: a3.note }))
      ]);
      let notes = res.pendingDrafts.attachments.map((a3) => a3.note).filter(Boolean).join(`
`);
      notes && setDraft((d3) => d3 ? `${d3}
${notes}` : notes);
    }
    if (res.pendingDrafts?.inspect) {
      let insp = res.pendingDrafts.inspect;
      setInspectResult(insp), setRightTab("inspect"), isFullTab || setDrawerTab("inspect"), insp.screenshotDataUrl && setAttachments((p3) => [...p3, { id: `insp_${Date.now()}`, dataUrl: insp.screenshotDataUrl, mimeType: "image/png", caption: insp.selector }]);
    }
    if (res.selectedHostId) {
      let t3 = await rpc2.workspaceTree().catch(() => null);
      if (t3) {
        setTree(t3);
        let sid = res.activeSessionId || t3.activeSessionId || t3.projects?.[0]?.sessions?.[0]?.id;
        sid ? await openSession(sid) : refreshMeta(null);
      }
    }
  }, [isFullTab, openSession, refreshMeta]);
  h2(() => {
    boot();
    let port = chrome.runtime.connect({ name: "fufucode-panel" });
    return port.onMessage.addListener((m3) => {
      if (m3?.t) {
        if (m3.t === "native:state")
          setNativeConnected(!!m3.connected), setNativeError(m3.error ?? null);
        else if (m3.t === "host:reverseState") setReverseConnected(!!m3.connected);
        else if (m3.t === "tab:activeChanged")
          setActiveTabInfo(m3.tab), rpc2.listTabs().then(setTabs).catch(() => {
          });
        else if (m3.t === "teach:state") setTeachState(m3.state);
        else if (m3.t === "reverse:confirmRequested") setReverseConfirms((p3) => [...p3.filter((x2) => x2.confirmId !== m3.request.confirmId), m3.request]);
        else if (m3.t === "reverse:confirmClosed") setReverseConfirms((p3) => p3.filter((x2) => x2.confirmId !== m3.confirmId));
        else if (m3.t === "draft:attachment")
          setAttachments((p3) => [...p3, { id: `att_${Date.now()}`, dataUrl: m3.dataUrl, mimeType: "image/png", caption: m3.note }]), m3.note && setDraft((d3) => d3 ? `${d3}
${m3.note}` : m3.note);
        else if (m3.t === "draft:inspect") {
          let r3 = m3.inspect;
          setInspectResult(r3), setRightTab("inspect"), isFullTab || setDrawerTab("inspect"), r3.screenshotDataUrl && setAttachments((p3) => [...p3, { id: `i_${Date.now()}`, dataUrl: r3.screenshotDataUrl, mimeType: "image/png", caption: r3.selector }]);
        } else if (m3.t === "draft:collect") setDraft((d3) => `${d3 ? d3 + `

` : ""}\u3010${m3.payload.kind || "\u91C7\u96C6"} \xB7 ${m3.payload.title}\u3011
${m3.payload.url}

${m3.payload.content}`);
        else if (m3.t === "relay:frame" && m3.frame) {
          let { t: ft, payload: fp = {} } = m3.frame;
          if (ft === "snapshot") {
            let ns = normalizeSnapshot(fp);
            setSnapshot(ns), setPendingUi(ns.pendingUi ?? []), setStreamText(""), setStreamThink(""), setActiveTools([]);
          } else if (ft === "text_delta" || ft === "textDelta") setStreamText((s3) => s3 + String(fp.delta ?? ""));
          else if (ft === "thinking_delta" || ft === "thinkingDelta") setStreamThink((s3) => s3 + String(fp.delta ?? ""));
          else if (ft === "tool_start" || ft === "blockStarted" && fp.kind === "ToolCall") setActiveTools((a3) => [...a3.filter((x2) => x2.toolCallId !== fp.toolCallId), { toolCallId: fp.toolCallId, toolName: fp.toolName }]);
          else if (ft === "tool_end" || ft === "blockFinished" && fp.block?.kind === "toolCall") setActiveTools((a3) => a3.filter((x2) => x2.toolCallId !== (fp.toolCallId ?? fp.block?.toolCallId)));
          else if ((ft === "turn_end" || ft === "turnSettled" || ft === "history_sync") && m3.sessionId) openSession(m3.sessionId);
          else if (ft === "ui_requested" || ft === "uiRequest") {
            let req = normalizeUiReq(fp);
            setPendingUi((p3) => [...p3.filter((x2) => x2.id !== req.id), req]);
          } else if (ft === "ui_closed" || ft === "uiRequestClosed") {
            let cid = fp.id ?? fp.approvalId;
            setPendingUi((p3) => p3.filter((x2) => x2.id !== cid));
          } else ft === "approval_decided" ? setPendingUi((p3) => p3.filter((x2) => x2.id !== fp.approvalId && x2.id !== fp.requestId)) : ft === "mode_changed" ? setSnapshot((p3) => p3 && { ...p3, session: { ...p3.session, executionMode: fp.mode } }) : ft === "status" && setSnapshot((p3) => p3 && { ...p3, session: { ...p3.session, activity: fp.activity ?? p3.session.activity, model: fp.model ?? p3.session.model, thinking: fp.thinking ?? fp.thinkingLevel ?? p3.session.thinking, executionMode: fp.executionMode ?? p3.session.executionMode }, queuedTexts: fp.queuedTexts ?? p3.queuedTexts });
        }
      }
    }), () => port.disconnect();
  }, [boot, isFullTab, openSession]), h2(() => {
    bottomRef.current?.scrollIntoView({ behavior: "smooth" });
  }, [snapshot?.entries.length, streamText, activeTools.length]);
  let activeSessionId = snapshot?.session.id ?? null, activeProjectPath = snapshot?.session.projectPath ?? tree?.activeProjectPath ?? null, busy = snapshot?.session.activity === "Running" || snapshot?.session.activity === "Compacting", currentTab = tabs.find((t3) => t3.active), selectedHost = hosts.find((h3) => h3.id === selectedHostId), online = selectedHost?.hostType === "native" ? nativeConnected : reverseConnected || !!selectedHost, injectInspectToDraft = q2((r3) => {
    let lines = [
      `## Inspect Pro <${r3.tagName}>`,
      `- CSS: \`${r3.selector}\``,
      `- Playwright: \`${r3.playwrightSelector}\``,
      ...r3.framework.componentName ? [`- \u7EC4\u4EF6: \`${r3.framework.componentName}\`${r3.framework.sourceFile ? ` (${r3.framework.sourceFile}:${r3.framework.lineNumber ?? 1})` : ""}`] : [],
      `- \u5C3A\u5BF8: ${r3.rect.width}\xD7${r3.rect.height} (DPR ${r3.rect.dpr}) \xB7 Margin ${r3.boxModel.margin.join("/")} \xB7 Padding ${r3.boxModel.padding.join("/")}`,
      ...r3.flexGrid ? [`- \u5E03\u5C40: ${r3.flexGrid.display}${r3.flexGrid.flexDirection ? ` (${r3.flexGrid.flexDirection})` : ""}${r3.flexGrid.gap && r3.flexGrid.gap !== "normal" ? ` \xB7 gap ${r3.flexGrid.gap}` : ""}`] : [],
      `- ARIA: ${r3.aria.role || "-"} "${r3.aria.name}"`,
      `\`\`\`html
${r3.outerHtmlSnippet}
\`\`\``
    ].join(`
`);
    setDraft((d3) => `${d3 ? d3 + `

` : ""}${lines}`), r3.screenshotDataUrl && setAttachments((p3) => p3.some((x2) => x2.dataUrl === r3.screenshotDataUrl) ? p3 : [...p3, { id: `insp_${Date.now()}`, dataUrl: r3.screenshotDataUrl, mimeType: "image/png", caption: r3.selector }]), isFullTab || setDrawerTab("chat");
  }, [isFullTab]), withTabContext = (raw) => {
    let picked = tabMode === "follow" ? currentTab ? [currentTab] : [] : tabMode === "pin" ? tabs.filter((t3) => t3.tabId === pinnedTabId) : tabMode === "add" ? tabs.filter((t3) => multiTabIds.includes(t3.tabId)) : [];
    return picked.length ? `${picked.map((t3) => `<chrome-tab id="${t3.tabId}" title="${t3.title.replace(/"/g, "&quot;")}" url="${t3.url}" />`).join(`
`)}

${raw}` : raw;
  }, renderTree = () => /* @__PURE__ */ u3("div", { className: "scroll-y", style: { display: "flex", flexDirection: "column", gap: 8 }, children: [
    /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between" }, children: [
      /* @__PURE__ */ u3("b", { children: "\u9879\u76EE\u4E0E\u4F1A\u8BDD" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
        let p3 = prompt("\u9879\u76EE\u672C\u5730\u8DEF\u5F84\uFF08\u7559\u7A7A\u4F7F\u7528\u5F53\u524D\u5DE5\u4F5C\u533A\uFF09\uFF1A", activeProjectPath || "");
        if (p3 === null) return;
        let snap = await rpc2.createSession(p3.trim() || activeProjectPath || "", "\u6D4F\u89C8\u5668\u534F\u540C\u4F1A\u8BDD");
        setSnapshot(snap), setPendingUi(snap.pendingUi ?? []), refreshMeta(snap.session.id), isFullTab || setDrawerTab("chat");
      }, children: "+ \u65B0\u5EFA" })
    ] }),
    (tree?.projects ?? []).map((proj) => /* @__PURE__ */ u3("div", { className: "card-box", style: { padding: 7 }, children: [
      /* @__PURE__ */ u3("div", { style: { fontWeight: 600, fontSize: 12, marginBottom: 4, display: "flex", justifyContent: "space-between" }, children: [
        /* @__PURE__ */ u3("span", { title: proj.path, children: proj.name }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", style: { padding: "1px 6px" }, onClick: async () => {
          let s3 = await rpc2.createSession(proj.id);
          setSnapshot(s3), refreshMeta(s3.session.id), isFullTab || setDrawerTab("chat");
        }, children: "+" })
      ] }),
      proj.sessions.map((s3) => /* @__PURE__ */ u3("div", { onClick: () => void openSession(s3.id), style: { display: "flex", alignItems: "center", gap: 4, padding: "4px 6px", borderRadius: 6, cursor: "pointer", background: s3.id === activeSessionId ? "var(--accent-soft)" : "transparent", border: s3.id === activeSessionId ? "1px solid var(--accent)" : "1px solid transparent" }, children: [
        /* @__PURE__ */ u3("span", { className: s3.activity === "Running" ? "dot-live" : "dot-off", style: { opacity: s3.activity === "Running" ? 1 : 0.35 } }),
        /* @__PURE__ */ u3("span", { style: { flex: 1, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontSize: 12 }, children: s3.name }),
        s3.pendingApprovals > 0 && /* @__PURE__ */ u3("span", { style: { fontSize: 10, padding: "0 4px", borderRadius: 4, background: "var(--warn)", color: "#000", fontWeight: 700 }, children: s3.pendingApprovals }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", style: { padding: "1px 4px" }, title: "\u5206\u53C9", onClick: async (e3) => {
          e3.stopPropagation();
          let c3 = await rpc2.forkSession(s3.id);
          setSnapshot(c3), refreshMeta(c3.session.id);
        }, children: "\u2442" }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", style: { padding: "1px 4px" }, title: "\u91CD\u547D\u540D", onClick: async (e3) => {
          e3.stopPropagation();
          let n2 = prompt("\u91CD\u547D\u540D\uFF1A", s3.name);
          n2 && (await rpc2.patchSession(s3.id, n2), refreshMeta(activeSessionId));
        }, children: "\u270E" }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", style: { padding: "1px 4px" }, title: "\u5220\u9664", onClick: async (e3) => {
          e3.stopPropagation(), confirm(`\u5220\u9664\u201C${s3.name}\u201D\uFF1F`) && (await rpc2.deleteSession(s3.id), refreshMeta(null));
        }, children: "\u2715" })
      ] }, s3.id))
    ] }, proj.id))
  ] });
  return /* @__PURE__ */ u3("div", { className: "shell", children: [
    /* @__PURE__ */ u3("div", { className: "topbar", children: [
      /* @__PURE__ */ u3("span", { className: online ? "dot-live" : "dot-off" }),
      /* @__PURE__ */ u3("select", { className: "select", style: { flex: 1, minWidth: 0 }, value: selectedHostId ?? "", onChange: async (e3) => {
        let id = e3.target.value;
        await rpc2.selectHost(id), setSelectedHostId(id), await refreshMeta(null);
      }, children: hosts.length === 0 ? /* @__PURE__ */ u3("option", { value: "", children: "\u672A\u68C0\u6D4B\u5230\u8FD0\u884C\u4E2D\u5BBF\u4E3B" }) : hosts.map((h3) => /* @__PURE__ */ u3("option", { value: h3.id, children: [
        h3.label,
        h3.sessionTitle ? ` \xB7 ${h3.sessionTitle}` : ""
      ] }, h3.id)) }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => void boot(), title: "\u5237\u65B0", children: "\u27F3" }),
      activeSessionId && /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => {
        let cmd = `fufucode --project "${activeProjectPath || "."}" --resume ${activeSessionId}`;
        navigator.clipboard.writeText(cmd), flash("\u5DF2\u590D\u5236\uFF1A" + cmd);
      }, title: "\u7EC8\u7AEF\u63A5\u529B", children: ">_" }),
      !isFullTab && /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => void rpc2.openFullTab(), title: "\u5168\u5C4F\u63A7\u5236\u53F0", children: "\u229E" }),
      /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => setSettingsOpen(!0), title: "\u914D\u5BF9\u4E0E\u5B89\u5168\u8BBE\u7F6E", children: "\u2699" })
    ] }),
    !isFullTab && /* @__PURE__ */ u3("div", { className: "topbar", style: { padding: "4px 10px", gap: 4 }, children: ["chat", "tree", "diff", "inspect"].map((t3) => /* @__PURE__ */ u3("button", { className: `btn-ghost ${drawerTab === t3 ? "active" : ""}`, onClick: () => setDrawerTab(t3), children: { chat: "\u5BF9\u8BDD", tree: "\u4F1A\u8BDD\u6811", diff: "Diff", inspect: "Inspect" }[t3] }, t3)) }),
    activeTabInfo?.siteContext && /* @__PURE__ */ u3("div", { className: "topbar", style: { background: "var(--accent-soft)", justifyContent: "space-between", padding: "5px 10px" }, children: [
      /* @__PURE__ */ u3("span", { style: { overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontWeight: 500 }, children: activeTabInfo.siteContext.label }),
      /* @__PURE__ */ u3("div", { className: "chip-row", children: [
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
          if (!activeTabInfo.tabId) return;
          let c3 = await rpc2.collectMarkdown(activeTabInfo.tabId);
          setDraft(`\u8BF7\u6392\u67E5 ${activeTabInfo.siteContext?.label}\uFF1A
${c3.url}

${c3.content.slice(0, 6e3)}`);
        }, children: "\u6392\u67E5" }),
        /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
          if (!activeTabInfo.tabId) return;
          let c3 = await rpc2.collectMarkdown(activeTabInfo.tabId);
          setDraft(`\u7ED3\u5408\u672C\u5730 Diff \u5BA1\u67E5 ${activeTabInfo.siteContext?.label}\uFF1A
${c3.url}

${c3.content.slice(0, 6e3)}`);
        }, children: "\u5BA1 Diff" })
      ] })
    ] }),
    toast && /* @__PURE__ */ u3("div", { className: "banner-info", style: { margin: "6px 10px 0" }, children: toast }),
    /* @__PURE__ */ u3("div", { className: "workspace-grid", children: [
      isFullTab && /* @__PURE__ */ u3("div", { className: "col-left", children: renderTree() }),
      /* @__PURE__ */ u3("div", { className: "col-center", children: [
        !isFullTab && drawerTab === "tree" && renderTree(),
        !isFullTab && drawerTab === "diff" && /* @__PURE__ */ u3(GitDiffPane, { projectPath: activeProjectPath }),
        !isFullTab && drawerTab === "inspect" && /* @__PURE__ */ u3(InspectPane, { inspect: inspectResult, onInject: injectInspectToDraft, onCopy: (s3) => {
          navigator.clipboard.writeText(s3), flash("\u5DF2\u590D\u5236");
        } }),
        (isFullTab || drawerTab === "chat") && /* @__PURE__ */ u3(S, { children: [
          /* @__PURE__ */ u3("div", { style: { display: "flex", justifyContent: "space-between", alignItems: "center", padding: "5px 10px", borderBottom: "1px solid var(--border)", fontSize: 11.5, color: "var(--muted)" }, children: [
            /* @__PURE__ */ u3("span", { children: [
              snapshot?.entries.length ?? 0,
              " \u6761\u8BB0\u5F55"
            ] }),
            /* @__PURE__ */ u3("div", { className: "chip-row", children: [
              snapshot?.hasMoreEntries && /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
                let id = snapshot.entries[0]?.id;
                if (!activeSessionId || !id) return;
                let d3 = await rpc2.getEntries(activeSessionId, id, 30);
                d3?.entries?.length && setSnapshot((p3) => p3 && { ...p3, entries: [...d3.entries, ...p3.entries], hasMoreEntries: !!d3.hasMore });
              }, children: "\u66F4\u65E9" }),
              /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: () => {
                snapshot?.entries.length && (navigator.clipboard.writeText(snapshot.entries.map((e3) => `### ${e3.role}
${e3.blocks.map((b2) => b2.text || "").join(`
`)}`).join(`

---

`)), flash("\u5DF2\u590D\u5236\u5BF9\u8BDD Markdown"));
              }, children: "\u5BFC\u51FA MD" }),
              /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
                try {
                  let r3 = await rpc2.exportGif(activeSessionId || "default");
                  Object.assign(document.createElement("a"), { href: r3.dataUrl, download: `fufucode-${Date.now()}.gif` }).click(), flash(`\u5DF2\u5BFC\u51FA ${r3.frameCount} \u5E27 GIF`);
                } catch (e3) {
                  flash(e3 instanceof Error ? e3.message : String(e3));
                }
              }, children: "\u5BFC\u51FA GIF" })
            ] })
          ] }),
          /* @__PURE__ */ u3("div", { className: "scroll-y", children: [
            (snapshot?.entries ?? []).map((entry) => {
              let tools = entry.blocks.filter((b2) => b2.kind === "ToolCall" || b2.kind === "ToolResult"), normal = entry.blocks.filter((b2) => b2.kind !== "ToolCall" && b2.kind !== "ToolResult");
              return /* @__PURE__ */ u3("div", { className: `msg ${entry.role === "user" ? "user" : ""}`, children: [
                /* @__PURE__ */ u3("div", { className: "msg-role", children: [
                  /* @__PURE__ */ u3("span", { children: entry.role === "user" ? "\u4F60" : "FuFuCode" }),
                  /* @__PURE__ */ u3("span", { children: entry.timestampUtc ? new Date(entry.timestampUtc).toLocaleTimeString() : "" })
                ] }),
                tools.length > 0 && /* @__PURE__ */ u3("details", { className: "tool-pill", children: [
                  /* @__PURE__ */ u3("summary", { children: [
                    tools.filter((b2) => b2.kind === "ToolCall").length || tools.length,
                    " \u6B65\u5DE5\u5177\u8C03\u7528"
                  ] }),
                  tools.map((b2, i3) => /* @__PURE__ */ u3("pre", { children: [
                    /* @__PURE__ */ u3("b", { children: b2.toolName || b2.kind }),
                    b2.arguments ? `
${b2.arguments.slice(0, 600)}` : "",
                    b2.output ? `
\u2192 ${b2.output.slice(0, 600)}` : ""
                  ] }, i3))
                ] }),
                normal.map((b2, i3) => b2.kind === "Thinking" && b2.text ? /* @__PURE__ */ u3("details", { className: "tool-pill", children: [
                  /* @__PURE__ */ u3("summary", { children: "\u601D\u8003\u8FC7\u7A0B" }),
                  /* @__PURE__ */ u3("pre", { style: { whiteSpace: "pre-wrap" }, children: b2.text })
                ] }, i3) : b2.kind === "Image" && b2.data ? /* @__PURE__ */ u3("img", { src: `data:${b2.mimeType || "image/png"};base64,${b2.data}`, style: { maxWidth: "100%", borderRadius: 6, marginTop: 4 } }, i3) : b2.text ? /* @__PURE__ */ u3("div", { className: "msg-body", dangerouslySetInnerHTML: { __html: renderSafeMarkdown(b2.text) } }, i3) : null)
              ] }, entry.id);
            }),
            (streamThink || streamText || activeTools.length > 0) && /* @__PURE__ */ u3("div", { className: "msg", style: { borderColor: "rgba(75,188,224,0.45)" }, children: [
              /* @__PURE__ */ u3("div", { className: "msg-role", children: [
                /* @__PURE__ */ u3("span", { children: "FuFuCode \xB7 \u8F93\u51FA\u4E2D" }),
                /* @__PURE__ */ u3("span", { className: "dot-live" })
              ] }),
              streamThink && /* @__PURE__ */ u3("details", { className: "tool-pill", open: !0, children: [
                /* @__PURE__ */ u3("summary", { children: "\u601D\u8003\u4E2D\u2026" }),
                /* @__PURE__ */ u3("pre", { style: { whiteSpace: "pre-wrap" }, children: streamThink })
              ] }),
              activeTools.map((t3) => /* @__PURE__ */ u3("div", { className: "banner-info", style: { marginBottom: 4 }, children: [
                "\u8C03\u7528\uFF1A",
                /* @__PURE__ */ u3("b", { children: t3.toolName })
              ] }, t3.toolCallId)),
              streamText && /* @__PURE__ */ u3("div", { className: "msg-body", dangerouslySetInnerHTML: { __html: renderSafeMarkdown(streamText) } })
            ] }),
            /* @__PURE__ */ u3("div", { ref: bottomRef })
          ] }),
          (pendingUi.length > 0 || reverseConfirms.length > 0) && /* @__PURE__ */ u3("div", { style: { display: "flex", flexDirection: "column", gap: 6, padding: "6px 10px 0" }, children: [
            reverseConfirms.map((c3) => /* @__PURE__ */ u3("div", { className: "card-box", style: { borderColor: "var(--warn)", background: "rgba(245,158,11,0.1)" }, children: [
              /* @__PURE__ */ u3("b", { children: [
                "\u6269\u5C55\u5B89\u5168\u786E\u8BA4 \xB7 ",
                c3.domain
              ] }),
              /* @__PURE__ */ u3("div", { style: { fontSize: 12 }, children: c3.reason }),
              /* @__PURE__ */ u3("pre", { className: "code-block", children: c3.summary }),
              /* @__PURE__ */ u3("div", { className: "chip-row", style: { justifyContent: "flex-end" }, children: [
                /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: () => void rpc2.decideConfirm(c3.confirmId, !1), children: "\u62D2\u7EDD" }),
                /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: () => void rpc2.decideConfirm(c3.confirmId, !0), children: "\u5141\u8BB8\u4E00\u6B21" })
              ] })
            ] }, c3.confirmId)),
            pendingUi.map((req) => /* @__PURE__ */ u3("div", { className: "card-box", style: { borderColor: "var(--accent)" }, children: [
              /* @__PURE__ */ u3("b", { children: req.title || "\u8BF7\u6C42\u786E\u8BA4" }),
              req.message && /* @__PURE__ */ u3("div", { style: { fontSize: 12, marginTop: 3, whiteSpace: "pre-wrap" }, children: req.message }),
              req.command && /* @__PURE__ */ u3("pre", { className: "code-block", children: req.command }),
              req.method === "confirm" && /* @__PURE__ */ u3("div", { className: "chip-row", style: { justifyContent: "flex-end", marginTop: 6 }, children: [
                /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: async () => {
                  await rpc2.uiResponse(activeSessionId, req.id, "deny", void 0, !0), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                }, children: "\u62D2\u7EDD" }),
                req.allowSession && /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
                  await rpc2.uiResponse(activeSessionId, req.id, "approve-session"), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                }, children: "\u672C\u4F1A\u8BDD\u5141\u8BB8" }),
                /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: async () => {
                  await rpc2.uiResponse(activeSessionId, req.id, "approve"), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                }, children: "\u5141\u8BB8" })
              ] }),
              req.method === "select" && /* @__PURE__ */ u3("div", { className: "chip-row", style: { marginTop: 6 }, children: [
                (req.options ?? []).map((o3) => /* @__PURE__ */ u3("button", { className: "btn-ghost", onClick: async () => {
                  await rpc2.uiResponse(activeSessionId, req.id, void 0, o3), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                }, children: o3 }, o3)),
                /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: async () => {
                  await rpc2.uiResponse(activeSessionId, req.id, void 0, void 0, !0), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                }, children: "\u53D6\u6D88" })
              ] }),
              (req.method === "input" || req.method === "editor") && /* @__PURE__ */ u3("div", { style: { display: "flex", flexDirection: "column", gap: 6, marginTop: 6 }, children: [
                req.method === "input" ? /* @__PURE__ */ u3("input", { className: "input", value: uiTexts[req.id] ?? req.prefill ?? "", onInput: (e3) => setUiTexts((p3) => ({ ...p3, [req.id]: e3.target.value })) }) : /* @__PURE__ */ u3("textarea", { className: "textarea", rows: 3, value: uiTexts[req.id] ?? req.prefill ?? "", onInput: (e3) => setUiTexts((p3) => ({ ...p3, [req.id]: e3.target.value })) }),
                /* @__PURE__ */ u3("div", { className: "chip-row", style: { justifyContent: "flex-end" }, children: [
                  /* @__PURE__ */ u3("button", { className: "btn-danger", onClick: async () => {
                    await rpc2.uiResponse(activeSessionId, req.id, void 0, void 0, !0), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                  }, children: "\u53D6\u6D88" }),
                  /* @__PURE__ */ u3("button", { className: "btn-primary", onClick: async () => {
                    await rpc2.uiResponse(activeSessionId, req.id, void 0, uiTexts[req.id] ?? req.prefill ?? ""), setPendingUi((p3) => p3.filter((x2) => x2.id !== req.id));
                  }, children: "\u63D0\u4EA4" })
                ] })
              ] })
            ] }, req.id))
          ] }),
          /* @__PURE__ */ u3(
            Composer,
            {
              draft,
              onDraft: setDraft,
              attachments,
              onAddImg: (i3) => setAttachments((p3) => [...p3, i3]),
              onDelImg: (id) => setAttachments((p3) => p3.filter((x2) => x2.id !== id)),
              busy,
              queuedTexts: snapshot?.queuedTexts ?? [],
              model: snapshot?.session.model ?? "",
              models,
              thinking: snapshot?.session.thinking ?? "off",
              thinkingLevels,
              executionMode: snapshot?.session.executionMode ?? "manual",
              tabMode,
              onTabMode: setTabMode,
              tabs,
              pinnedTabId,
              onPinTab: setPinnedTabId,
              multiTabIds,
              onToggleMulti: (id) => setMultiTabIds((p3) => p3.includes(id) ? p3.filter((x2) => x2 !== id) : [...p3, id]),
              tabOwner: currentTab?.inChatKey ?? null,
              sessionKey: activeSessionId || "default",
              onTakeOver: async (id) => setTabs(await rpc2.takeOverTab(id, activeSessionId || "default", snapshot?.session.name || "\u534F\u540C")),
              debuggerOn,
              shortcuts,
              onSend: async ({ steer, followUp }) => {
                if (!activeSessionId) return flash("\u8BF7\u5148\u65B0\u5EFA\u6216\u6253\u5F00\u4F1A\u8BDD");
                await rpc2.sendPrompt(activeSessionId, withTabContext(draft.trim()), attachments.map((a3) => ({ data: a3.dataUrl.split(",")[1] || a3.dataUrl, mimeType: a3.mimeType })), !!steer, !!followUp), setDraft(""), setAttachments([]);
              },
              onSaveDraft: async () => {
                let r3 = await rpc2.panelCollect({ title: activeTabInfo?.title || "\u8349\u7A3F", url: activeTabInfo?.url || "", kind: "\u76F4\u6295", content: draft.trim(), images: attachments.map((a3) => ({ data: a3.dataUrl, mimeType: a3.mimeType, caption: a3.caption })) });
                flash(r3.message || "\u5DF2\u6295\u9012\u8349\u7A3F"), setDraft(""), setAttachments([]);
              },
              onStop: () => void (activeSessionId && rpc2.stopSession(activeSessionId)),
              onDequeue: async () => {
                let r3 = await rpc2.dequeueLast(activeSessionId);
                r3?.ok && r3.text && setDraft(r3.text);
              },
              onModel: async (prov, id) => setSnapshot(await rpc2.setModel(activeSessionId, prov, id)),
              onThinking: async (l3) => setSnapshot(await rpc2.setThinking(activeSessionId, l3)),
              onMode: async (m3) => setSnapshot(await rpc2.setMode(activeSessionId, m3)),
              onCompact: () => void (activeSessionId && rpc2.compactSession(activeSessionId).then(() => flash("\u5DF2\u538B\u7F29\u4E0A\u4E0B\u6587"))),
              onInspect: async () => {
                try {
                  let r3 = await rpc2.inspectPro();
                  "cancelled" in r3 || (setInspectResult(r3), setRightTab("inspect"), isFullTab || setDrawerTab("inspect"));
                } catch (e3) {
                  flash(e3 instanceof Error ? e3.message : String(e3));
                }
              },
              onCapture: async () => {
                try {
                  let r3 = await rpc2.captureRegion();
                  !r3.cancelled && r3.dataUrl && (setAttachments((p3) => [...p3, { id: `c_${Date.now()}`, dataUrl: r3.dataUrl, mimeType: "image/png", caption: r3.note }]), r3.note && setDraft((d3) => d3 ? `${d3}
${r3.note}` : r3.note));
                } catch (e3) {
                  flash(e3 instanceof Error ? e3.message : String(e3));
                }
              },
              onCollectMd: async () => {
                try {
                  let c3 = await rpc2.collectMarkdown();
                  setDraft((d3) => `${d3 ? d3 + `

` : ""}\u3010\u6574\u9875 \xB7 ${c3.title}\u3011
${c3.url}

${c3.content.slice(0, 8e3)}`), flash("\u5DF2\u63D0\u7EAF Markdown");
                } catch (e3) {
                  flash(e3 instanceof Error ? e3.message : String(e3));
                }
              },
              onToggleDbg: async () => {
                try {
                  let r3 = await rpc2.toggleErrorCapture();
                  setDebuggerOn(r3.attached), flash(r3.attached ? "\u5DF2\u5F00\u542F\u9875\u9762\u62A5\u9519\u6355\u83B7" : "\u5DF2\u505C\u6B62\u62A5\u9519\u6355\u83B7");
                } catch (e3) {
                  flash(e3 instanceof Error ? e3.message : String(e3));
                }
              },
              onSendDbg: async () => {
                let d3 = await rpc2.getDiagnostics(), txt = [
                  ...d3.consoleErrors.length ? ["## \u63A7\u5236\u53F0\u62A5\u9519", ...d3.consoleErrors.map((e3) => `- [${e3.level}] ${e3.text}${e3.url ? ` (${e3.url}${e3.line ? `:${e3.line}` : ""})` : ""}`)] : [],
                  ...d3.networkFailures.length ? ["## \u5F02\u5E38\u8BF7\u6C42", ...d3.networkFailures.map((f4) => `- [${f4.status}${f4.statusText ? ` ${f4.statusText}` : ""}] ${f4.method} \`${f4.url}\`${f4.responseBodySnippet ? `
  \`\`\`
  ${f4.responseBodySnippet.slice(0, 500)}
  \`\`\`` : ""}`)] : []
                ].join(`
`);
                if (!txt) return flash("\u6682\u672A\u6355\u83B7\u5230\u65B0\u7684\u9875\u9762\u62A5\u9519");
                setDraft((p3) => `${p3 ? p3 + `

` : ""}${txt}`);
              },
              onOpenTeach: () => setTeachOpen(!0),
              onRunShortcut: (sc) => setDraft(sc.prompt)
            }
          )
        ] })
      ] }),
      isFullTab && /* @__PURE__ */ u3("div", { className: "col-right", children: [
        /* @__PURE__ */ u3("div", { className: "topbar", style: { gap: 4 }, children: [
          /* @__PURE__ */ u3("button", { className: `btn-ghost ${rightTab === "diff" ? "active" : ""}`, onClick: () => setRightTab("diff"), children: "Git Diff" }),
          /* @__PURE__ */ u3("button", { className: `btn-ghost ${rightTab === "inspect" ? "active" : ""}`, onClick: () => setRightTab("inspect"), children: "Inspect Pro" })
        ] }),
        rightTab === "diff" ? /* @__PURE__ */ u3(GitDiffPane, { projectPath: activeProjectPath }) : /* @__PURE__ */ u3(InspectPane, { inspect: inspectResult, onInject: injectInspectToDraft, onCopy: (s3) => {
          navigator.clipboard.writeText(s3), flash("\u5DF2\u590D\u5236");
        } })
      ] })
    ] }),
    /* @__PURE__ */ u3(TeachModal, { open: teachOpen, recording: teachState.recording, steps: teachState.steps, activeUrl: activeTabInfo?.url || "", onSave: async (sc) => {
      setShortcuts(await rpc2.saveShortcut(sc)), flash(`\u5DF2\u4FDD\u5B58 /${sc.slash}`);
    }, onClose: () => setTeachOpen(!1) }),
    /* @__PURE__ */ u3(SettingsModal, { open: settingsOpen, hosts, nativeConnected, nativeError, sensitiveDomains, onReload: boot, onClose: () => setSettingsOpen(!1) })
  ] });
}

// src/panel/main.tsx
var rpc3 = createRpcProxy();
function StandaloneOptions() {
  let [state, setState] = d2({ hosts: [], ok: !1, err: null, dom: [] }), load = () => rpc3.initPanel().then((r3) => setState({ hosts: r3.hosts, ok: r3.nativeConnected, err: r3.nativeError, dom: r3.customSensitiveDomains }));
  return h2(() => {
    load();
  }, []), /* @__PURE__ */ u3(SettingsModal, { open: !0, hosts: state.hosts, nativeConnected: state.ok, nativeError: state.err, sensitiveDomains: state.dom, onReload: load, onClose: () => window.close() });
}
var mode = document.body.dataset.mode;
R(mode === "devtools" ? /* @__PURE__ */ u3(DevToolsView, {}) : mode === "options" ? /* @__PURE__ */ u3(StandaloneOptions, {}) : /* @__PURE__ */ u3(App, {}), document.getElementById("root"));
