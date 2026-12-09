"use strict";
(() => {
  var __create = Object.create;
  var __defProp = Object.defineProperty;
  var __getOwnPropDesc = Object.getOwnPropertyDescriptor;
  var __getOwnPropNames = Object.getOwnPropertyNames;
  var __getProtoOf = Object.getPrototypeOf, __hasOwnProp = Object.prototype.hasOwnProperty;
  var __commonJS = (cb, mod) => function() {
    return mod || (0, cb[__getOwnPropNames(cb)[0]])((mod = { exports: {} }).exports, mod), mod.exports;
  };
  var __copyProps = (to, from, except, desc) => {
    if (from && typeof from == "object" || typeof from == "function")
      for (let key of __getOwnPropNames(from))
        !__hasOwnProp.call(to, key) && key !== except && __defProp(to, key, { get: () => from[key], enumerable: !(desc = __getOwnPropDesc(from, key)) || desc.enumerable });
    return to;
  };
  var __toESM = (mod, isNodeMode, target) => (target = mod != null ? __create(__getProtoOf(mod)) : {}, __copyProps(
    // If the importer is in node compatibility mode or this is not an ESM
    // file that has been converted to a CommonJS file using a Babel-
    // compatible transform (i.e. "__esModule" has not been set), then set
    // "default" to the CommonJS "module.exports" for node compatibility.
    isNodeMode || !mod || !mod.__esModule ? __defProp(target, "default", { value: mod, enumerable: !0 }) : target,
    mod
  ));

  // node_modules/gifenc/dist/gifenc.js
  var require_gifenc = __commonJS({
    "node_modules/gifenc/dist/gifenc.js"(exports) {
      var __defProp2 = Object.defineProperty, __markAsModule = (target) => __defProp2(target, "__esModule", { value: !0 }), __export = (target, all) => {
        for (var name in all)
          __defProp2(target, name, { get: all[name], enumerable: !0 });
      };
      __markAsModule(exports);
      __export(exports, {
        GIFEncoder: () => GIFEncoder2,
        applyPalette: () => applyPalette2,
        default: () => src_default,
        nearestColor: () => nearestColor,
        nearestColorIndex: () => nearestColorIndex,
        nearestColorIndexWithDistance: () => nearestColorIndexWithDistance,
        prequantize: () => prequantize,
        quantize: () => quantize2,
        snapColorsToPalette: () => snapColorsToPalette
      });
      var constants_default = {
        signature: "GIF",
        version: "89a",
        trailer: 59,
        extensionIntroducer: 33,
        applicationExtensionLabel: 255,
        graphicControlExtensionLabel: 249,
        imageSeparator: 44,
        signatureSize: 3,
        versionSize: 3,
        globalColorTableFlagMask: 128,
        colorResolutionMask: 112,
        sortFlagMask: 8,
        globalColorTableSizeMask: 7,
        applicationIdentifierSize: 8,
        applicationAuthCodeSize: 3,
        disposalMethodMask: 28,
        userInputFlagMask: 2,
        transparentColorFlagMask: 1,
        localColorTableFlagMask: 128,
        interlaceFlagMask: 64,
        idSortFlagMask: 32,
        localColorTableSizeMask: 7
      };
      function createStream(initialCapacity = 256) {
        let cursor = 0, contents = new Uint8Array(initialCapacity);
        return {
          get buffer() {
            return contents.buffer;
          },
          reset() {
            cursor = 0;
          },
          bytesView() {
            return contents.subarray(0, cursor);
          },
          bytes() {
            return contents.slice(0, cursor);
          },
          writeByte(byte) {
            expand(cursor + 1), contents[cursor] = byte, cursor++;
          },
          writeBytes(data, offset = 0, byteLength = data.length) {
            expand(cursor + byteLength);
            for (let i = 0; i < byteLength; i++)
              contents[cursor++] = data[i + offset];
          },
          writeBytesView(data, offset = 0, byteLength = data.byteLength) {
            expand(cursor + byteLength), contents.set(data.subarray(offset, offset + byteLength), cursor), cursor += byteLength;
          }
        };
        function expand(newCapacity) {
          var prevCapacity = contents.length;
          if (prevCapacity >= newCapacity)
            return;
          var CAPACITY_DOUBLING_MAX = 1024 * 1024;
          newCapacity = Math.max(newCapacity, prevCapacity * (prevCapacity < CAPACITY_DOUBLING_MAX ? 2 : 1.125) >>> 0), prevCapacity != 0 && (newCapacity = Math.max(newCapacity, 256));
          let oldContents = contents;
          contents = new Uint8Array(newCapacity), cursor > 0 && contents.set(oldContents.subarray(0, cursor), 0);
        }
      }
      var BITS = 12, DEFAULT_HSIZE = 5003, MASKS = [
        0,
        1,
        3,
        7,
        15,
        31,
        63,
        127,
        255,
        511,
        1023,
        2047,
        4095,
        8191,
        16383,
        32767,
        65535
      ];
      function lzwEncode(width, height, pixels, colorDepth, outStream = createStream(512), accum = new Uint8Array(256), htab = new Int32Array(DEFAULT_HSIZE), codetab = new Int32Array(DEFAULT_HSIZE)) {
        let hsize = htab.length, initCodeSize = Math.max(2, colorDepth);
        accum.fill(0), codetab.fill(0), htab.fill(-1);
        let cur_accum = 0, cur_bits = 0, init_bits = initCodeSize + 1, g_init_bits = init_bits, clear_flg = !1, n_bits = g_init_bits, maxcode = (1 << n_bits) - 1, ClearCode = 1 << init_bits - 1, EOFCode = ClearCode + 1, free_ent = ClearCode + 2, a_count = 0, ent = pixels[0], hshift = 0;
        for (let fcode = hsize; fcode < 65536; fcode *= 2)
          ++hshift;
        hshift = 8 - hshift, outStream.writeByte(initCodeSize), output(ClearCode);
        let length = pixels.length;
        for (let idx = 1; idx < length; idx++)
          next_block: {
            let c = pixels[idx], fcode = (c << BITS) + ent, i = c << hshift ^ ent;
            if (htab[i] === fcode) {
              ent = codetab[i];
              break next_block;
            }
            let disp = i === 0 ? 1 : hsize - i;
            for (; htab[i] >= 0; )
              if (i -= disp, i < 0 && (i += hsize), htab[i] === fcode) {
                ent = codetab[i];
                break next_block;
              }
            output(ent), ent = c, free_ent < 1 << BITS ? (codetab[i] = free_ent++, htab[i] = fcode) : (htab.fill(-1), free_ent = ClearCode + 2, clear_flg = !0, output(ClearCode));
          }
        return output(ent), output(EOFCode), outStream.writeByte(0), outStream.bytesView();
        function output(code) {
          for (cur_accum &= MASKS[cur_bits], cur_bits > 0 ? cur_accum |= code << cur_bits : cur_accum = code, cur_bits += n_bits; cur_bits >= 8; )
            accum[a_count++] = cur_accum & 255, a_count >= 254 && (outStream.writeByte(a_count), outStream.writeBytesView(accum, 0, a_count), a_count = 0), cur_accum >>= 8, cur_bits -= 8;
          if ((free_ent > maxcode || clear_flg) && (clear_flg ? (n_bits = g_init_bits, maxcode = (1 << n_bits) - 1, clear_flg = !1) : (++n_bits, maxcode = n_bits === BITS ? 1 << n_bits : (1 << n_bits) - 1)), code == EOFCode) {
            for (; cur_bits > 0; )
              accum[a_count++] = cur_accum & 255, a_count >= 254 && (outStream.writeByte(a_count), outStream.writeBytesView(accum, 0, a_count), a_count = 0), cur_accum >>= 8, cur_bits -= 8;
            a_count > 0 && (outStream.writeByte(a_count), outStream.writeBytesView(accum, 0, a_count), a_count = 0);
          }
        }
      }
      var lzwEncode_default = lzwEncode;
      function rgb888_to_rgb565(r, g, b) {
        return r << 8 & 63488 | g << 2 & 992 | b >> 3;
      }
      function rgba8888_to_rgba4444(r, g, b, a) {
        return r >> 4 | g & 240 | (b & 240) << 4 | (a & 240) << 8;
      }
      function rgb888_to_rgb444(r, g, b) {
        return r >> 4 << 8 | g & 240 | b >> 4;
      }
      function clamp(value, min, max) {
        return value < min ? min : value > max ? max : value;
      }
      function sqr(value) {
        return value * value;
      }
      function find_nn(bins, idx, hasAlpha) {
        var nn = 0, err = 1e100;
        let bin1 = bins[idx], n1 = bin1.cnt, wa = bin1.ac, wr = bin1.rc, wg = bin1.gc, wb = bin1.bc;
        for (var i = bin1.fw; i != 0; i = bins[i].fw) {
          let bin = bins[i], n2 = bin.cnt, nerr2 = n1 * n2 / (n1 + n2);
          if (!(nerr2 >= err)) {
            var nerr = 0;
            hasAlpha && (nerr += nerr2 * sqr(bin.ac - wa), nerr >= err) || (nerr += nerr2 * sqr(bin.rc - wr), !(nerr >= err) && (nerr += nerr2 * sqr(bin.gc - wg), !(nerr >= err) && (nerr += nerr2 * sqr(bin.bc - wb), !(nerr >= err) && (err = nerr, nn = i))));
          }
        }
        bin1.err = err, bin1.nn = nn;
      }
      function create_bin() {
        return {
          ac: 0,
          rc: 0,
          gc: 0,
          bc: 0,
          cnt: 0,
          nn: 0,
          fw: 0,
          bk: 0,
          tm: 0,
          mtm: 0,
          err: 0
        };
      }
      function create_bin_list(data, format) {
        let bincount = format === "rgb444" ? 4096 : 65536, bins = new Array(bincount), size = data.length;
        if (format === "rgba4444")
          for (let i = 0; i < size; ++i) {
            let color = data[i], a = color >> 24 & 255, b = color >> 16 & 255, g = color >> 8 & 255, r = color & 255, index = rgba8888_to_rgba4444(r, g, b, a), bin = index in bins ? bins[index] : bins[index] = create_bin();
            bin.rc += r, bin.gc += g, bin.bc += b, bin.ac += a, bin.cnt++;
          }
        else if (format === "rgb444")
          for (let i = 0; i < size; ++i) {
            let color = data[i], b = color >> 16 & 255, g = color >> 8 & 255, r = color & 255, index = rgb888_to_rgb444(r, g, b), bin = index in bins ? bins[index] : bins[index] = create_bin();
            bin.rc += r, bin.gc += g, bin.bc += b, bin.cnt++;
          }
        else
          for (let i = 0; i < size; ++i) {
            let color = data[i], b = color >> 16 & 255, g = color >> 8 & 255, r = color & 255, index = rgb888_to_rgb565(r, g, b), bin = index in bins ? bins[index] : bins[index] = create_bin();
            bin.rc += r, bin.gc += g, bin.bc += b, bin.cnt++;
          }
        return bins;
      }
      function quantize2(rgba, maxColors, opts = {}) {
        let {
          format = "rgb565",
          clearAlpha = !0,
          clearAlphaColor = 0,
          clearAlphaThreshold = 0,
          oneBitAlpha = !1
        } = opts;
        if (!rgba || !rgba.buffer)
          throw new Error("quantize() expected RGBA Uint8Array data");
        if (!(rgba instanceof Uint8Array) && !(rgba instanceof Uint8ClampedArray))
          throw new Error("quantize() expected RGBA Uint8Array data");
        let data = new Uint32Array(rgba.buffer), useSqrt = opts.useSqrt !== !1, hasAlpha = format === "rgba4444", bins = create_bin_list(data, format), bincount = bins.length, bincountMinusOne = bincount - 1, heap = new Uint32Array(bincount + 1);
        for (var maxbins = 0, i = 0; i < bincount; ++i) {
          let bin = bins[i];
          if (bin != null) {
            var d = 1 / bin.cnt;
            hasAlpha && (bin.ac *= d), bin.rc *= d, bin.gc *= d, bin.bc *= d, bins[maxbins++] = bin;
          }
        }
        sqr(maxColors) / maxbins < 0.022 && (useSqrt = !1);
        for (var i = 0; i < maxbins - 1; ++i)
          bins[i].fw = i + 1, bins[i + 1].bk = i, useSqrt && (bins[i].cnt = Math.sqrt(bins[i].cnt));
        useSqrt && (bins[i].cnt = Math.sqrt(bins[i].cnt));
        var h, l, l2;
        for (i = 0; i < maxbins; ++i) {
          find_nn(bins, i, !1);
          var err = bins[i].err;
          for (l = ++heap[0]; l > 1 && (l2 = l >> 1, !(bins[h = heap[l2]].err <= err)); l = l2)
            heap[l] = h;
          heap[l] = i;
        }
        var extbins = maxbins - maxColors;
        for (i = 0; i < extbins; ) {
          for (var tb; ; ) {
            var b1 = heap[1];
            if (tb = bins[b1], tb.tm >= tb.mtm && bins[tb.nn].mtm <= tb.tm)
              break;
            tb.mtm == bincountMinusOne ? b1 = heap[1] = heap[heap[0]--] : (find_nn(bins, b1, !1), tb.tm = i);
            var err = bins[b1].err;
            for (l = 1; (l2 = l + l) <= heap[0] && (l2 < heap[0] && bins[heap[l2]].err > bins[heap[l2 + 1]].err && l2++, !(err <= bins[h = heap[l2]].err)); l = l2)
              heap[l] = h;
            heap[l] = b1;
          }
          var nb = bins[tb.nn], n1 = tb.cnt, n2 = nb.cnt, d = 1 / (n1 + n2);
          hasAlpha && (tb.ac = d * (n1 * tb.ac + n2 * nb.ac)), tb.rc = d * (n1 * tb.rc + n2 * nb.rc), tb.gc = d * (n1 * tb.gc + n2 * nb.gc), tb.bc = d * (n1 * tb.bc + n2 * nb.bc), tb.cnt += nb.cnt, tb.mtm = ++i, bins[nb.bk].fw = nb.fw, bins[nb.fw].bk = nb.bk, nb.mtm = bincountMinusOne;
        }
        let palette = [];
        var k = 0;
        for (i = 0; ; ++k) {
          let r = clamp(Math.round(bins[i].rc), 0, 255), g = clamp(Math.round(bins[i].gc), 0, 255), b = clamp(Math.round(bins[i].bc), 0, 255), a = 255;
          hasAlpha && (a = clamp(Math.round(bins[i].ac), 0, 255), oneBitAlpha && (a = a <= (typeof oneBitAlpha == "number" ? oneBitAlpha : 127) ? 0 : 255), clearAlpha && a <= clearAlphaThreshold && (r = g = b = clearAlphaColor, a = 0));
          let color = hasAlpha ? [r, g, b, a] : [r, g, b];
          if (existsInPalette(palette, color) || palette.push(color), (i = bins[i].fw) == 0)
            break;
        }
        return palette;
      }
      function existsInPalette(palette, color) {
        for (let i = 0; i < palette.length; i++) {
          let p = palette[i], matchesRGB = p[0] === color[0] && p[1] === color[1] && p[2] === color[2], matchesAlpha = p.length >= 4 && color.length >= 4 ? p[3] === color[3] : !0;
          if (matchesRGB && matchesAlpha)
            return !0;
        }
        return !1;
      }
      function euclideanDistanceSquared(a, b) {
        var sum = 0, n;
        for (n = 0; n < a.length; n++) {
          let dx = a[n] - b[n];
          sum += dx * dx;
        }
        return sum;
      }
      function roundStep(byte, step) {
        return step > 1 ? Math.round(byte / step) * step : byte;
      }
      function prequantize(rgba, { roundRGB = 5, roundAlpha = 10, oneBitAlpha = null } = {}) {
        let data = new Uint32Array(rgba.buffer);
        for (let i = 0; i < data.length; i++) {
          let color = data[i], a = color >> 24 & 255, b = color >> 16 & 255, g = color >> 8 & 255, r = color & 255;
          a = roundStep(a, roundAlpha), oneBitAlpha && (a = a <= (typeof oneBitAlpha == "number" ? oneBitAlpha : 127) ? 0 : 255), r = roundStep(r, roundRGB), g = roundStep(g, roundRGB), b = roundStep(b, roundRGB), data[i] = a << 24 | b << 16 | g << 8 | r << 0;
        }
      }
      function applyPalette2(rgba, palette, format = "rgb565") {
        if (!rgba || !rgba.buffer)
          throw new Error("quantize() expected RGBA Uint8Array data");
        if (!(rgba instanceof Uint8Array) && !(rgba instanceof Uint8ClampedArray))
          throw new Error("quantize() expected RGBA Uint8Array data");
        if (palette.length > 256)
          throw new Error("applyPalette() only works with 256 colors or less");
        let data = new Uint32Array(rgba.buffer), length = data.length, bincount = format === "rgb444" ? 4096 : 65536, index = new Uint8Array(length), cache = new Array(bincount), hasAlpha = format === "rgba4444";
        if (format === "rgba4444")
          for (let i = 0; i < length; i++) {
            let color = data[i], a = color >> 24 & 255, b = color >> 16 & 255, g = color >> 8 & 255, r = color & 255, key = rgba8888_to_rgba4444(r, g, b, a), idx = key in cache ? cache[key] : cache[key] = nearestColorIndexRGBA(r, g, b, a, palette);
            index[i] = idx;
          }
        else {
          let rgb888_to_key = format === "rgb444" ? rgb888_to_rgb444 : rgb888_to_rgb565;
          for (let i = 0; i < length; i++) {
            let color = data[i], b = color >> 16 & 255, g = color >> 8 & 255, r = color & 255, key = rgb888_to_key(r, g, b), idx = key in cache ? cache[key] : cache[key] = nearestColorIndexRGB(r, g, b, palette);
            index[i] = idx;
          }
        }
        return index;
      }
      function nearestColorIndexRGBA(r, g, b, a, palette) {
        let k = 0, mindist = 1e100;
        for (let i = 0; i < palette.length; i++) {
          let px2 = palette[i], a2 = px2[3], curdist = sqr2(a2 - a);
          if (curdist > mindist)
            continue;
          let r2 = px2[0];
          if (curdist += sqr2(r2 - r), curdist > mindist)
            continue;
          let g2 = px2[1];
          if (curdist += sqr2(g2 - g), curdist > mindist)
            continue;
          let b2 = px2[2];
          curdist += sqr2(b2 - b), !(curdist > mindist) && (mindist = curdist, k = i);
        }
        return k;
      }
      function nearestColorIndexRGB(r, g, b, palette) {
        let k = 0, mindist = 1e100;
        for (let i = 0; i < palette.length; i++) {
          let px2 = palette[i], r2 = px2[0], curdist = sqr2(r2 - r);
          if (curdist > mindist)
            continue;
          let g2 = px2[1];
          if (curdist += sqr2(g2 - g), curdist > mindist)
            continue;
          let b2 = px2[2];
          curdist += sqr2(b2 - b), !(curdist > mindist) && (mindist = curdist, k = i);
        }
        return k;
      }
      function snapColorsToPalette(palette, knownColors, threshold = 5) {
        if (!palette.length || !knownColors.length)
          return;
        let paletteRGB = palette.map((p) => p.slice(0, 3)), thresholdSq = threshold * threshold, dim = palette[0].length;
        for (let i = 0; i < knownColors.length; i++) {
          let color = knownColors[i];
          color.length < dim ? color = [color[0], color[1], color[2], 255] : color.length > dim ? color = color.slice(0, 3) : color = color.slice();
          let r = nearestColorIndexWithDistance(paletteRGB, color.slice(0, 3), euclideanDistanceSquared), idx = r[0], distanceSq = r[1];
          distanceSq > 0 && distanceSq <= thresholdSq && (palette[idx] = color);
        }
      }
      function sqr2(a) {
        return a * a;
      }
      function nearestColorIndex(colors, pixel, distanceFn = euclideanDistanceSquared) {
        let minDist = 1 / 0, minDistIndex = -1;
        for (let j = 0; j < colors.length; j++) {
          let paletteColor = colors[j], dist = distanceFn(pixel, paletteColor);
          dist < minDist && (minDist = dist, minDistIndex = j);
        }
        return minDistIndex;
      }
      function nearestColorIndexWithDistance(colors, pixel, distanceFn = euclideanDistanceSquared) {
        let minDist = 1 / 0, minDistIndex = -1;
        for (let j = 0; j < colors.length; j++) {
          let paletteColor = colors[j], dist = distanceFn(pixel, paletteColor);
          dist < minDist && (minDist = dist, minDistIndex = j);
        }
        return [minDistIndex, minDist];
      }
      function nearestColor(colors, pixel, distanceFn = euclideanDistanceSquared) {
        return colors[nearestColorIndex(colors, pixel, distanceFn)];
      }
      function GIFEncoder2(opt = {}) {
        let { initialCapacity = 4096, auto = !0 } = opt, stream = createStream(initialCapacity), HSIZE = 5003, accum = new Uint8Array(256), htab = new Int32Array(HSIZE), codetab = new Int32Array(HSIZE), hasInit = !1;
        return {
          reset() {
            stream.reset(), hasInit = !1;
          },
          finish() {
            stream.writeByte(constants_default.trailer);
          },
          bytes() {
            return stream.bytes();
          },
          bytesView() {
            return stream.bytesView();
          },
          get buffer() {
            return stream.buffer;
          },
          get stream() {
            return stream;
          },
          writeHeader,
          writeFrame(index, width, height, opts = {}) {
            let {
              transparent = !1,
              transparentIndex = 0,
              delay = 0,
              palette = null,
              repeat = 0,
              colorDepth = 8,
              dispose = -1
            } = opts, first = !1;
            if (auto ? hasInit || (first = !0, writeHeader(), hasInit = !0) : first = !!opts.first, width = Math.max(0, Math.floor(width)), height = Math.max(0, Math.floor(height)), first) {
              if (!palette)
                throw new Error("First frame must include a { palette } option");
              encodeLogicalScreenDescriptor(stream, width, height, palette, colorDepth), encodeColorTable(stream, palette), repeat >= 0 && encodeNetscapeExt(stream, repeat);
            }
            let delayTime = Math.round(delay / 10);
            encodeGraphicControlExt(stream, dispose, delayTime, transparent, transparentIndex);
            let useLocalColorTable = !!palette && !first;
            encodeImageDescriptor(stream, width, height, useLocalColorTable ? palette : null), useLocalColorTable && encodeColorTable(stream, palette), encodePixels(stream, index, width, height, colorDepth, accum, htab, codetab);
          }
        };
        function writeHeader() {
          writeUTFBytes(stream, "GIF89a");
        }
      }
      function encodeGraphicControlExt(stream, dispose, delay, transparent, transparentIndex) {
        stream.writeByte(33), stream.writeByte(249), stream.writeByte(4), transparentIndex < 0 && (transparentIndex = 0, transparent = !1);
        var transp, disp;
        transparent ? (transp = 1, disp = 2) : (transp = 0, disp = 0), dispose >= 0 && (disp = dispose & 7), disp <<= 2, stream.writeByte(0 | disp | 0 | transp), writeUInt16(stream, delay), stream.writeByte(transparentIndex || 0), stream.writeByte(0);
      }
      function encodeLogicalScreenDescriptor(stream, width, height, palette, colorDepth = 8) {
        let globalColorTableSize = colorTableSize(palette.length) - 1, fields = 128 | colorDepth - 1 << 4 | 0 | globalColorTableSize, backgroundColorIndex = 0, pixelAspectRatio = 0;
        writeUInt16(stream, width), writeUInt16(stream, height), stream.writeBytes([fields, backgroundColorIndex, pixelAspectRatio]);
      }
      function encodeNetscapeExt(stream, repeat) {
        stream.writeByte(33), stream.writeByte(255), stream.writeByte(11), writeUTFBytes(stream, "NETSCAPE2.0"), stream.writeByte(3), stream.writeByte(1), writeUInt16(stream, repeat), stream.writeByte(0);
      }
      function encodeColorTable(stream, palette) {
        let colorTableLength = 1 << colorTableSize(palette.length);
        for (let i = 0; i < colorTableLength; i++) {
          let color = [0, 0, 0];
          i < palette.length && (color = palette[i]), stream.writeByte(color[0]), stream.writeByte(color[1]), stream.writeByte(color[2]);
        }
      }
      function encodeImageDescriptor(stream, width, height, localPalette) {
        if (stream.writeByte(44), writeUInt16(stream, 0), writeUInt16(stream, 0), writeUInt16(stream, width), writeUInt16(stream, height), localPalette) {
          let palSize = colorTableSize(localPalette.length) - 1;
          stream.writeByte(128 | palSize);
        } else
          stream.writeByte(0);
      }
      function encodePixels(stream, index, width, height, colorDepth = 8, accum, htab, codetab) {
        lzwEncode_default(width, height, index, colorDepth, stream, accum, htab, codetab);
      }
      function writeUInt16(stream, short) {
        stream.writeByte(short & 255), stream.writeByte(short >> 8 & 255);
      }
      function writeUTFBytes(stream, text) {
        for (var i = 0; i < text.length; i++)
          stream.writeByte(text.charCodeAt(i));
      }
      function colorTableSize(length) {
        return Math.max(Math.ceil(Math.log2(length)), 1);
      }
      var src_default = GIFEncoder2;
    }
  });

  // src/offscreen/offscreen.ts
  var import_gifenc = __toESM(require_gifenc(), 1);
  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => !msg || msg.target !== "offscreen" || msg.t !== "gif:encode" ? !1 : (encodeGif(msg.frames || [], msg.delayMs ?? 700, msg.maxWidth ?? 960).then((dataUrl) => sendResponse({ ok: !0, dataUrl })).catch((err) => sendResponse({ ok: !1, error: err instanceof Error ? err.message : String(err) })), !0));
  async function encodeGif(frameDataUrls, delayMs, maxWidth) {
    if (!frameDataUrls.length) throw new Error("\u6CA1\u6709\u53EF\u7528\u4E8E\u751F\u6210 GIF \u7684\u622A\u56FE\u5E27\u3002");
    let firstImg = await loadBitmap(frameDataUrls[0]), scale = firstImg.width > maxWidth ? maxWidth / firstImg.width : 1, width = Math.max(64, Math.round(firstImg.width * scale)), height = Math.max(64, Math.round(firstImg.height * scale)), canvas = document.createElement("canvas");
    canvas.width = width, canvas.height = height;
    let ctx = canvas.getContext("2d", { willReadFrequently: !0 });
    if (!ctx) throw new Error("\u65E0\u6CD5\u521B\u5EFA Canvas 2D \u4E0A\u4E0B\u6587\u3002");
    let gif = (0, import_gifenc.GIFEncoder)();
    for (let i = 0; i < frameDataUrls.length; i++) {
      let bmp = i === 0 ? firstImg : await loadBitmap(frameDataUrls[i]);
      ctx.clearRect(0, 0, width, height), ctx.fillStyle = "#0f1722", ctx.fillRect(0, 0, width, height);
      let fit = Math.min(width / Math.max(1, bmp.width), height / Math.max(1, bmp.height)), dw = Math.round(bmp.width * fit), dh = Math.round(bmp.height * fit);
      ctx.drawImage(bmp, Math.round((width - dw) / 2), Math.round((height - dh) / 2), dw, dh), bmp.close?.();
      let { data } = ctx.getImageData(0, 0, width, height), palette = (0, import_gifenc.quantize)(data, 128), index = (0, import_gifenc.applyPalette)(data, palette);
      gif.writeFrame(index, width, height, {
        palette,
        delay: Math.max(150, delayMs)
      });
    }
    gif.finish();
    let bytes = gif.bytes(), binary = "", chunk = 32768;
    for (let i = 0; i < bytes.length; i += chunk)
      binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
    return `data:image/gif;base64,${btoa(binary)}`;
  }
  async function loadBitmap(dataUrl) {
    let blob = await (await fetch(dataUrl)).blob();
    return await createImageBitmap(blob);
  }
})();
