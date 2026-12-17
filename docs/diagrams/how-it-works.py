#!/usr/bin/env python3
"""Generates docs/diagrams/how-it-works.svg — the "How it works" picture in the README.

Run: python3 docs/diagrams/how-it-works.py
"""
import random
from pathlib import Path

W, H = 960, 462
FONT = "-apple-system, BlinkMacSystemFont, 'Segoe UI', Helvetica, Arial, sans-serif"
MONO = "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace"

TEXT = {
    "en": {
        "title": "How KenseiUnityMCP works",
        "subtitle": "Claude drives a live Unity Editor — and keeps the connection through every domain reload",
        "claude": ("Claude Code", "MCP client"),
        "bridge": ("Bridge", "kensei-unity-mcp", "Node · outside Unity"),
        "unity": ("Unity Editor", "com.kensei.unitymcp", "tools run on the main thread"),
        "edge1": ("stdio", "MCP"),
        "edge2": ("TCP 127.0.0.1", "NDJSON + token"),
        "file": ("~/.kensei-unity-mcp/instances/<id>.json", "project path · pid · port · token"),
        "reads": "finds the Editor",
        "writes": "announces itself",
        "reload": "domain reload → reconnect, the call carries over",
        "badges": [
            ("🔁", "One call, one result", "recompile & play mode answer after the reload"),
            ("🎯", "Right Editor, always", "picked by session directory, worktrees too"),
            ("🛠", "40 tools", "logs · tests · screenshots · C# · scenes"),
        ],
    },
}


def esc(s):
    return s.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def text(x, y, s, size, fill, weight=None, anchor="middle", family=None, opacity=None):
    attrs = [f'x="{x}"', f'y="{y}"', f'text-anchor="{anchor}"', f'font-size="{size}"', f'fill="{fill}"']
    if weight:
        attrs.append(f'font-weight="{weight}"')
    if family:
        attrs.append(f'font-family="{family}"')
    if opacity is not None:
        attrs.append(f'opacity="{opacity}"')
    return f'<text {" ".join(attrs)}>{esc(s)}</text>'


def card(x, y, w, h, grad, stroke, icon, lines, accent):
    cx = x + w / 2
    out = [
        f'<rect x="{x + 3}" y="{y + 5}" width="{w}" height="{h}" rx="16" fill="#000" opacity="0.4"/>',
        f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="16" fill="url(#{grad})" stroke="{stroke}" stroke-width="1.6"/>',
        text(cx, y + 40, icon, 28, "#fff"),
        text(cx, y + 72, lines[0], 18, "#ffffff", 700),
    ]
    if len(lines) > 1:
        out.append(text(cx, y + 93, lines[1], 12.5, accent, family=MONO))
    if len(lines) > 2:
        out.append(text(cx, y + 112, lines[2], 12, "#e2e8f0", opacity=0.85))
    return out


def double_arrow(x1, x2, y, top, bottom):
    mid = (x1 + x2) / 2
    return [
        f'<line x1="{x1}" y1="{y - 7}" x2="{x2}" y2="{y - 7}" stroke="#e2e8f0" stroke-width="2.2" marker-end="url(#arrow)"/>',
        f'<line x1="{x2}" y1="{y + 7}" x2="{x1}" y2="{y + 7}" stroke="#94a3b8" stroke-width="2.2" marker-end="url(#arrow-dim)"/>',
        text(mid, y - 18, top, 12.5, "#f8fafc", 600, family=MONO),
        text(mid, y + 30, bottom, 11.5, "#94a3b8", family=MONO),
    ]


def build(lang):
    t = TEXT[lang]
    rnd = random.Random(7)
    out = [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}" font-family="{FONT}">',
        "<defs>",
        '<linearGradient id="bg" x1="0" y1="0" x2="1" y2="1">'
        '<stop offset="0" stop-color="#0b1020"/><stop offset="0.5" stop-color="#111a33"/>'
        '<stop offset="1" stop-color="#0f2a2e"/></linearGradient>',
        '<linearGradient id="g-claude" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#ea580c"/><stop offset="1" stop-color="#9a3412"/></linearGradient>',
        '<linearGradient id="g-bridge" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#6d28d9"/><stop offset="1" stop-color="#3b0764"/></linearGradient>',
        '<linearGradient id="g-unity" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#0d9488"/><stop offset="1" stop-color="#134e4a"/></linearGradient>',
        '<linearGradient id="g-file" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="#1e293b"/><stop offset="1" stop-color="#0f172a"/></linearGradient>',
        '<filter id="glow" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation="18"/></filter>',
        '<marker id="arrow" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0,0 L10,5 L0,10 z" fill="#e2e8f0"/></marker>',
        '<marker id="arrow-dim" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0,0 L10,5 L0,10 z" fill="#94a3b8"/></marker>',
        '<marker id="arrow-teal" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0,0 L10,5 L0,10 z" fill="#5eead4"/></marker>',
        '<marker id="arrow-violet" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0,0 L10,5 L0,10 z" fill="#c4b5fd"/></marker>',
        '<marker id="arrow-amber" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0,0 L10,5 L0,10 z" fill="#fcd34d"/></marker>',
        '<pattern id="grid" width="24" height="24" patternUnits="userSpaceOnUse"><path d="M24 0 L0 0 0 24" fill="none" stroke="#ffffff" stroke-opacity="0.035" stroke-width="1"/></pattern>',
        "</defs>",
        f'<rect width="{W}" height="{H}" rx="18" fill="url(#bg)"/>',
        f'<rect width="{W}" height="{H}" rx="18" fill="url(#grid)"/>',
        # soft colour glows behind the three main cards
        '<circle cx="125" cy="215" r="70" fill="#ea580c" opacity="0.18" filter="url(#glow)"/>',
        '<circle cx="480" cy="215" r="80" fill="#7c3aed" opacity="0.2" filter="url(#glow)"/>',
        '<circle cx="835" cy="215" r="80" fill="#14b8a6" opacity="0.2" filter="url(#glow)"/>',
    ]
    for _ in range(26):  # faint "data" sparks, kept clear of the title
        x = rnd.choice([rnd.uniform(20, 170), rnd.uniform(790, W - 20)])
        y = rnd.uniform(20, 110)
        out.append(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="{rnd.choice([0.8, 1.0, 1.3])}" fill="#ffffff" opacity="{rnd.uniform(0.2, 0.6):.2f}"/>')

    out += [
        text(W / 2, 44, t["title"], 23, "#f8fafc", 700),
        text(W / 2, 69, t["subtitle"], 13.5, "#cbd5e1"),
    ]

    # main row
    y, h = 150, 130
    out += card(45, y, 160, h, "g-claude", "#fdba74", "🤖", t["claude"], "#fed7aa")
    out += card(380, y, 200, h, "g-bridge", "#c4b5fd", "🌉", t["bridge"], "#ddd6fe")
    out += card(735, y, 190, h, "g-unity", "#5eead4", "🎮", t["unity"], "#99f6e4")
    out += double_arrow(212, 372, y + h / 2, *t["edge1"])
    out += double_arrow(587, 727, y + h / 2, *t["edge2"])

    # reload arc between bridge and Unity
    out += [
        f'<path d="M 560 {y - 4} C 610 {y - 40}, 690 {y - 40}, 760 {y - 4}" fill="none" stroke="#fcd34d" stroke-width="1.8" stroke-dasharray="5 5" marker-end="url(#arrow-amber)"/>',
        text(660, y - 38, t["reload"], 11.5, "#fde68a", 600),
    ]

    # instance file
    fy = 322
    out += [
        f'<rect x="303" y="{fy + 4}" width="360" height="54" rx="12" fill="#000" opacity="0.4"/>',
        f'<rect x="300" y="{fy}" width="360" height="54" rx="12" fill="url(#g-file)" stroke="#64748b" stroke-width="1.3"/>',
        text(322, fy + 33, "📄", 18, "#fff", anchor="start"),
        text(350, fy + 23, t["file"][0], 12.5, "#e2e8f0", 600, anchor="start", family=MONO),
        text(350, fy + 42, t["file"][1], 11.5, "#94a3b8", anchor="start"),
        # Unity writes it, bridge reads it
        f'<path d="M 830 {y + h + 6} C 830 {fy + 10}, 760 {fy + 27}, 666 {fy + 27}" fill="none" stroke="#5eead4" stroke-width="1.8" marker-end="url(#arrow-teal)"/>',
        text(846, y + h + 36, t["writes"], 11.5, "#99f6e4", anchor="start"),
        f'<path d="M 480 {fy - 2} L 480 {y + h + 10}" fill="none" stroke="#c4b5fd" stroke-width="1.8" marker-end="url(#arrow-violet)"/>',
        text(490, fy - 14, t["reads"], 11.5, "#ddd6fe", anchor="start"),
    ]

    # badges
    by, bw, gap = 404, 300, 12
    bx0 = (W - (3 * bw + 2 * gap)) / 2
    for i, (icon, head, sub) in enumerate(t["badges"]):
        bx = bx0 + i * (bw + gap)
        out += [
            f'<rect x="{bx}" y="{by}" width="{bw}" height="44" rx="22" fill="#ffffff" fill-opacity="0.06" stroke="#ffffff" stroke-opacity="0.14"/>',
            text(bx + 24, by + 29, icon, 17, "#fff"),
            text(bx + 44, by + 19, head, 13, "#f8fafc", 700, anchor="start"),
            text(bx + 44, by + 35, sub, 11, "#94a3b8", anchor="start"),
        ]

    out.append("</svg>")
    return "\n".join(out) + "\n"


if __name__ == "__main__":
    here = Path(__file__).resolve().parent
    for lang, name in (("en", "how-it-works.svg"),):
        (here / name).write_text(build(lang), encoding="utf-8")
        print("wrote", here / name)
