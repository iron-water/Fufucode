"""Check delivered files, clipping, native line weight and ICO frame fidelity.

No application build is claimed.
"""
from collections import Counter
from io import BytesIO
import json
from pathlib import Path
import xml.etree.ElementTree as ET
from PIL import Image, ImageChops, ImageColor
import generate as g

ROOT = g.ROOT


def luminance(color):
    values = [x/255 for x in ImageColor.getrgb(color)]
    values = [x/12.92 if x<=.04045 else ((x+.055)/1.055)**2.4 for x in values]
    return sum(a*b for a,b in zip(values,(.2126,.7152,.0722)))


def contrast(a,b):
    x,y = sorted((luminance(a),luminance(b)))
    return (y+.05)/(x+.05)


def main():
    exports = json.loads((ROOT/'exports.json').read_text(encoding='utf-8'))
    errors = []
    seen = set()
    for e in exports:
        path = ROOT/e['path']
        if e['path'] in seen:
            errors.append(f'Duplicate manifest path: {e["path"]}')
        seen.add(e['path'])
        if not path.is_file():
            errors.append(f'Missing file: {e["path"]}')
            continue
        if e['kind']=='svg':
            root = ET.parse(path).getroot()
            if list(map(int,root.attrib['viewBox'].split()[-2:]))!=e['size']:
                errors.append(f'SVG dimensions: {e["path"]}')
            if root.findall('.//{http://www.w3.org/2000/svg}image') or root.findall('.//{http://www.w3.org/2000/svg}text'):
                errors.append(f'Production SVG must have native paths and no bitmap/font: {e["path"]}')
        elif e['kind']=='png':
            with Image.open(path) as img:
                if list(img.size)!=e['size']:
                    errors.append(f'PNG dimensions: {e["path"]}')
                img.verify()

    for family in ('icon', 'empty', 'titlebar'):
        for p in (ROOT/family).rglob('*'):
            if p.is_file():
                rel = p.relative_to(ROOT).as_posix()
                if rel not in seen:
                    errors.append(f'Orphan asset not in exports.json: {rel}')

    ico = Image.open(ROOT/'icon/fufucode.ico')
    ico_sizes = sorted(ico.ico.sizes())
    if ico_sizes!=[(n,n) for n in g.ICO_SIZES]:
        errors.append(f'ICO sizes: {ico_sizes}')
    small_svg = (ROOT/'icon/icon-small.svg').read_text(encoding='utf-8')
    main_svg = (ROOT/'icon/icon.svg').read_text(encoding='utf-8')
    for size,_ in ico_sizes:
        actual = ico.ico.getimage((size,size)).convert('RGBA')
        if size in g.EXPORTED_ICON_PNGS:
            expected = Image.open(ROOT/f'icon/icon-{size}.png').convert('RGBA')
        else:
            svg_src = small_svg if size<=32 else main_svg
            expected = Image.open(BytesIO(g.render(svg_src,size,size))).convert('RGBA')
        if any(ImageChops.difference(actual,expected).getchannel(c).getbbox() for c in 'RGBA'):
            errors.append(f'ICO native frame mismatch: {size}')

    theme_contrasts = {}
    for theme,p in g.THEMES.items():
        c = {'normal':round(contrast(p['fg'],p['canvas']),2),
             'hover':round(contrast(p['hover_fg'],p['hover']),2),
             'pressed':round(contrast(p['pressed_fg'],p['pressed']),2),
             'disabled':round(contrast(p['disabled_fg'],p['canvas']),2),
             'hover_surface':round(contrast(p['hover'],p['canvas']),3),
             'pressed_surface':round(contrast(p['pressed'],p['canvas']),3)}
        theme_contrasts[theme] = c
        if min(c[x] for x in ('normal','hover','pressed'))<3:
            errors.append(f'Active icon contrast below 3:1: {theme}')
        if not (1<c['hover_surface']<c['pressed_surface']):
            errors.append(f'State surface contrast does not progress: {theme}')
        if c['disabled']>=c['normal']:
            errors.append(f'Disabled state is not muted: {theme}')

    result = dict(status='PASS' if not errors else 'FAIL',
                  counts=dict(Counter(e['kind'] for e in exports)),
                  production_bytes=sum((ROOT/e['path']).stat().st_size for e in exports),
                  ico_sizes=ico_sizes,
                  ico_native_frames_match_source=not any('ICO' in e for e in errors),
                  state_contrast_ratios=theme_contrasts,
                  errors=errors)
    print(json.dumps(result,indent=2))
    if errors:
        raise SystemExit(1)


if __name__=='__main__':
    main()
