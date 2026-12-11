"""Original Fluent-style SVG/PNG artwork. Run: python assets/generate.py.

resvg renders without Cairo. Small icons use native geometry, not resized PNGs.
"""
from pathlib import Path
import json
import struct
import resvg_py

ROOT = Path(__file__).resolve().parent
STATES = ('normal', 'hover', 'pressed', 'disabled')
EXPORTED_ICON_PNGS = {16, 32, 48, 128, 256}
ICO_SIZES = (16, 20, 24, 32, 48, 64, 128, 256)
EXPORTS = []


def document(body, w, h):
    return f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" viewBox="0 0 {w} {h}">\n{body}\n</svg>'


def svg(path, body, w, h):
    source = document(body, w, h)
    p = ROOT / path
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_text(source, encoding='utf-8')
    EXPORTS.append(dict(path=path, size=[w, h], kind='svg', origin='original'))
    return source


def render(source, w, h):
    return resvg_py.svg_to_bytes(svg_string=source, width=w, height=h, skip_system_fonts=True)


def png(path, source, w, h):
    p = ROOT / path
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_bytes(render(source, w, h))
    EXPORTS.append(dict(path=path, size=[w, h], kind='png', origin='original'))


THEMES = {
    'light': dict(canvas='#F3F3F3', fg='#242424', hover_fg='#1B1B1B', pressed_fg='#404040', disabled_fg='#999999', hover='#E7E7E7', pressed='#D9D9D9', edge='#D0D0D0', top='#FFFFFF', face='#EEF1F4', side='#CDD4DC', bottom='#BEC8D2', outline='#ABB6C1', detail='#8593A1', accent='#387FA9', accent_light='#A6CADC', shadow='#172A3B', shadow_alpha='.075'),
    'dark': dict(canvas='#202020', fg='#EEEEEE', hover_fg='#FFFFFF', pressed_fg='#D1D1D1', disabled_fg='#737373', hover='#373737', pressed='#464646', edge='#555555', top='#505A66', face='#39434F', side='#29313B', bottom='#242D37', outline='#697785', detail='#9CAAB7', accent='#7DADC6', accent_light='#456C82', shadow='#000000', shadow_alpha='.23'),
}


CAPTION = {
    'minimize': '<path d="M18.5 16.5H27.5"/>',
    'maximize': '<path d="M18.5 11.5H27.5V20.5H18.5Z"/>',
    'restore': '<path d="M20.5 12V10.5H28.5V18.5H27 M17.5 13.5H25.5V21.5H17.5Z"/>',
    'close': '<path d="M18.5 11.5L27.5 20.5 M27.5 11.5L18.5 20.5"/>',
}


def caption_body(name,theme,state):
    p = THEMES[theme]
    color = p['fg'] if state == 'normal' else p[f'{state}_fg']
    background = ''
    if state in ('hover','pressed'):
        fill = p[state]
        if name == 'close':
            fill = '#C42B1C' if state == 'hover' else '#A9251A'
            color = '#FFFFFF' if state == 'hover' else '#F5DEDB'
        background = f'<rect width="46" height="32" fill="{fill}"/>'
        if state == 'pressed':
            background += '<path d="M0 .5H46" stroke="#000000" stroke-opacity=".10"/>'
    return background + f'<g fill="none" stroke="{color}" stroke-width="1" stroke-linecap="round" stroke-linejoin="miter">{CAPTION[name]}</g>'


def generate_captions():
    for name in CAPTION:
        for theme in THEMES:
            for state in STATES:
                source = document(caption_body(name, theme, state), 46, 32)
                png(f'titlebar/{theme}/{name}-{state}@2x.png', source, 46 * 2, 32 * 2)


def brand_body(theme='light', small=False):
    if small:
        return '''<path d="M7 3H18L27 12V26Q27 29 24 29H7Q5 29 5 26V6Q5 3 7 3Z" fill="#347DA5"/>
<path d="M18 3V10Q18 12 20 12H27" fill="#8DC8DD"/>
<path d="M10 15L14.5 19L10 23 M18 23H22" fill="none" stroke="#FFFFFF" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/>'''
    top, bottom, fold = ('#67BDD0', '#2E749C', '#B2DFEA') if theme == 'light' else ('#76BCCF', '#4583A6', '#B8DCE5')
    return f'''<defs>
<linearGradient id="sheet" x1="0" y1="0" x2=".75" y2="1"><stop stop-color="{top}"/><stop offset="1" stop-color="{bottom}"/></linearGradient>
<linearGradient id="fold" x1="0" y1="0" x2="1" y2="1"><stop stop-color="{fold}"/><stop offset="1" stop-color="#80B9D0"/></linearGradient>
</defs>
<g transform="translate(-6.45 -8.1) scale(1.1)">
<path d="M28 22H58L79 43V78Q79 85 72 85H28Q22 85 22 78V29Q22 22 28 22Z" fill="#215C7C" opacity=".82"/>
<path d="M27 17H54L75 38V75Q75 82 68 82H27Q20 82 20 75V24Q20 17 27 17Z" fill="url(#sheet)"/>
<path d="M54 17V31Q54 38 61 38H75" fill="url(#fold)"/>
<path d="M21 26V73" stroke="#FFFFFF" stroke-opacity=".18" stroke-width="1"/>
<path d="M34 48L44 57L34 66 M51 66H62" fill="none" stroke="#FFFFFF" stroke-width="4.5" stroke-linecap="round" stroke-linejoin="round"/></g>'''


def write_ico(frames):
    header = struct.pack('<HHH', 0, 1, len(frames))
    entries, payload, offset = [], b'', 6 + 16 * len(frames)
    for size, data in frames:
        entries.append(struct.pack('<BBBBHHII', 0 if size == 256 else size, 0 if size == 256 else size, 0, 0, 1, 32, len(data), offset))
        payload += data
        offset += len(data)
    (ROOT / 'icon/fufucode.ico').write_bytes(header + b''.join(entries) + payload)
    EXPORTS.append(dict(path='icon/fufucode.ico', sizes=[s for s, _ in frames], kind='ico', origin='original'))


def generate_brand():
    source = svg('icon/icon.svg', brand_body(), 96, 96)
    small = svg('icon/icon-small.svg', brand_body(small=True), 32, 32)
    frames = []
    for size in ICO_SIZES:
        chosen = small if size <= 32 else source
        if size in EXPORTED_ICON_PNGS:
            png(f'icon/icon-{size}.png', chosen, size, size)
        frames.append((size, render(chosen, size, size)))
    png('icon/icon-small-32.png', small, 32, 32)
    write_ico(frames)
    for theme in THEMES:
        svg(f'icon/icon-{theme}.svg', brand_body(theme), 96, 96)


def illustration_body(theme):
    p = THEMES[theme]
    return f'''<defs>
<linearGradient id="paper" x1="0" y1="0" x2=".4" y2="1"><stop stop-color="{p['top']}"/><stop offset="1" stop-color="{p['face']}"/></linearGradient>
<radialGradient id="ground"><stop stop-color="{p['shadow']}" stop-opacity="{p['shadow_alpha']}"/><stop offset="1" stop-color="{p['shadow']}" stop-opacity="0"/></radialGradient>
</defs><ellipse cx="161" cy="157" rx="88" ry="14" fill="url(#ground)"/><g transform="rotate(-7 159 101)">
<rect x="106" y="44" width="103" height="111" rx="8" fill="{p['side']}"/>
<rect x="103" y="40" width="103" height="111" rx="8" fill="url(#paper)" stroke="{p['outline']}" stroke-width=".8"/>
<path d="M104 62H205" stroke="{p['outline']}" stroke-opacity=".55" stroke-width=".8"/>
<circle cx="116" cy="51" r="2" fill="{p['accent']}"/>
<path d="M118 80H170 M118 91H189 M118 102H174" stroke="{p['detail']}" stroke-opacity=".5" stroke-width="2.5" stroke-linecap="round"/>
<path d="M118 119H137 M147 119H175" stroke="{p['detail']}" stroke-opacity=".35" stroke-width="2.5" stroke-linecap="round"/>
</g>
<circle cx="211" cy="135" r="25" fill="{p['side']}"/>
<circle cx="208" cy="131" r="25" fill="url(#paper)" stroke="{p['outline']}" stroke-width=".8"/>
<path d="M202 121V141 M214 121V141" stroke="{p['accent']}" stroke-width="3" stroke-linecap="round"/>'''


def generate_empty():
    for theme in THEMES:
        source = document(illustration_body(theme), 320, 200)
        png(f'empty/interrupted-{theme}@2x.png', source, 320 * 2, 200 * 2)


def main():
    generate_brand()
    generate_empty()
    generate_captions()
    (ROOT / 'exports.json').write_text(json.dumps(EXPORTS, indent=2), encoding='utf-8')
    print(f'Generated {len(EXPORTS)} production files with resvg.')


if __name__ == '__main__':
    main()
