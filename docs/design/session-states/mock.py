"""Renders the session-state UI mockups from the app's real Arc dark tokens.

Colours are not eyeballed: they are converted from the OKLCH definitions in
Arc.Avalonia (ArcPalette.BuildCore, dark scheme, Violet accent) through the same
OKLab -> linear-sRGB -> sRGB pipeline ArcColor uses.

Outputs (docs/design/session-states/):
  before-after.png  same list, current app vs. proposed
  states.png        the five states, one row each
  anatomy.png       one row, the four information channels, measurements
"""
import math
import os

from PIL import Image, ImageDraw, ImageFont

S = 2  # render scale: logical dp -> device px
FONT_REG = "C:/Windows/Fonts/msyh.ttc"
FONT_BOLD = "C:/Windows/Fonts/msyhbd.ttc"
OUT = os.path.dirname(os.path.abspath(__file__))  # outputs land next to this script


# ---------------------------------------------------------------- colour maths
def _srgb_gamma(linear: float) -> float:
    v = min(max(linear, 0.0), 1.0)
    return 12.92 * v if v <= 0.0031308 else 1.055 * (v ** (1 / 2.4)) - 0.055


def oklch(lightness: float, chroma: float, hue_deg: float, alpha: float = 1.0):
    h = math.radians(hue_deg)
    a, b = chroma * math.cos(h), chroma * math.sin(h)
    l_ = lightness + 0.3963377774 * a + 0.2158037573 * b
    m_ = lightness - 0.1055613458 * a - 0.0638541728 * b
    s_ = lightness - 0.0894841775 * a - 1.2914855480 * b
    l, m, s = l_ ** 3, m_ ** 3, s_ ** 3
    r = 4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s
    g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s
    bb = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s
    return (
        round(_srgb_gamma(r) * 255),
        round(_srgb_gamma(g) * 255),
        round(_srgb_gamma(bb) * 255),
        round(alpha * 255),
    )


BG = oklch(0.19, 0, 0)
SURFACE = oklch(0.215, 0, 0)
SURFACE_MUTED = oklch(0.26, 0, 0)
FG = oklch(0.96, 0, 0)
TEXT2 = oklch(0.77, 0, 0)
MUTED = oklch(0.64, 0, 0)
BORDER_SUBTLE = oklch(0.25, 0, 0)
BORDER = oklch(0.29, 0, 0)
ACCENT = oklch(0.66, 0.19, 292)
ACCENT_STRONG = oklch(0.80, 0.12, 292)
ACCENT_SUBTLE = oklch(0.66, 0.19, 292, 0.16)
ACCENT_LINE = oklch(0.66, 0.19, 292, 0.55)
SUCCESS = oklch(0.78, 0.18, 150)
WARNING = oklch(0.83, 0.17, 80)
DANGER = oklch(0.76, 0.20, 25)
SUCCESS_SUBTLE = oklch(0.78, 0.18, 150, 0.18)
WARNING_SUBTLE = oklch(0.83, 0.17, 80, 0.18)
DANGER_SUBTLE = oklch(0.76, 0.20, 25, 0.18)
PAGE = (14, 17, 19, 255)
NOTE = oklch(0.62, 0, 0)

# ---------------------------------------------------------------- primitives
_fonts = {}


def font(size_dp, bold=False):
    key = (round(size_dp * S), bold)
    if key not in _fonts:
        _fonts[key] = ImageFont.truetype(FONT_BOLD if bold else FONT_REG, key[0])
    return _fonts[key]


def P(v):
    return int(round(v * S))


def rrect(d, box, r, fill=None, outline=None, width=1):
    d.rounded_rectangle(
        [P(box[0]), P(box[1]), P(box[2]), P(box[3])],
        radius=P(r), fill=fill, outline=outline,
        width=P(width) if outline else 0,
    )


def ellipsize(d, s, f, max_w_dp):
    if max_w_dp is None:
        return s
    limit = P(max_w_dp)
    if d.textlength(s, font=f) <= limit:
        return s
    cut = s
    while cut and d.textlength(cut + "…", font=f) > limit:
        cut = cut[:-1]
    return (cut + "…") if cut else ""


def text(d, x, y, s, size_dp, color, bold=False, anchor="lm", max_w=None):
    f = font(size_dp, bold)
    d.text((P(x), P(y)), ellipsize(d, s, f, max_w), font=f, fill=color, anchor=anchor)


def circle(d, cx, cy, r, fill, outline=None, width=0.8):
    box = [P(cx - r), P(cy - r), P(cx + r), P(cy + r)]
    d.ellipse(box, fill=fill, outline=outline, width=P(width) if outline else 0)


def marker(d, x, y, n, r=7.5):
    circle(d, x, y, r, ACCENT, outline=PAGE, width=1.4)
    text(d, x, y - 0.3, str(n), 10.5, (14, 17, 19, 255), bold=True, anchor="mm")


# ---------------------------------------------------------------- ssh session row
ROW_H = 71
GAP = 8
STATE_STYLE = {
    # state: (rail, badge label, badge tone, badge subtle, title bold, time colour, time dot)
    "running": (SUCCESS, "运行中", SUCCESS, SUCCESS_SUBTLE, False, MUTED, False),
    "pending": (WARNING, "待审批", WARNING, WARNING_SUBTLE, False, MUTED, False),
    "unread": (ACCENT, None, None, None, True, ACCENT_STRONG, True),
    "failed": (DANGER, "失败", DANGER, DANGER_SUBTLE, True, DANGER, True),
    "read": (None, None, None, None, False, MUTED, False),
}


def session_row(d, x0, x1, y, title, cwd, model, ts, state, new_design,
                markers=None, h=ROW_H):
    rail, label, tone, subtle, bold_title, ts_color, ts_dot = STATE_STYLE[state]
    if not new_design:
        # current app: only the running badge exists, everything else is plain
        rail = None
        if state != "running":
            label, bold_title, ts_dot, ts_color = None, False, False, MUTED

    rrect(d, (x0, y, x1, y + h), 18, fill=SURFACE, outline=BORDER_SUBTLE, width=1)

    if rail:
        cy = y + h / 2
        rrect(d, (x0 + 6, cy - 13, x0 + 9, cy + 13), 1.5, fill=rail)

    cx0, cx1 = x0 + 14, x1 - 14
    row0 = y + 14 + 11
    row1 = row0 + 23.5

    badge_w = 0
    if label:
        f = font(11, True)
        w = (d.textlength(label, font=f) / S) + 22
        badge_w = w + 8
        bx = cx1 - w
        rrect(d, (bx, row0 - 10, cx1, row0 + 10), 10, fill=subtle)
        circle(d, bx + 9, row0, 2.8, tone)
        text(d, bx + 15, row0, label, 11, tone, bold=True)

    text(d, cx0, row0, title, 16, FG, bold=bold_title, max_w=cx1 - cx0 - badge_w - 4)
    text(d, cx0, row1, cwd, 12, MUTED, max_w=cx1 - cx0 - 110)

    ts_w = d.textlength(ts, font=font(12, bold_title)) / S
    text(d, cx1, row1, ts, 12, ts_color, bold=bold_title, anchor="rm")
    if ts_dot:
        circle(d, cx1 - ts_w - 7, row1, 2.6, ts_color)
        ts_w += 14
    if model:
        text(d, cx1 - ts_w - 8, row1, model, 12, MUTED, anchor="rm")

    if markers:
        cx_mid = y + h / 2
        if 1 in markers and new_design:
            d.line([P(x0 - 12), P(cx_mid), P(x0 + 4), P(cx_mid)], fill=ACCENT_LINE, width=P(1))
            marker(d, x0 - 19, cx_mid, 1)
        if 2 in markers and label:
            d.line([P(x1 - badge_w / 2), P(row0 - 12), P(x1 - badge_w / 2), P(row0 - 20)],
                   fill=ACCENT_LINE, width=P(1))
            marker(d, x1 - badge_w / 2, row0 - 28, 2)
        elif 2 in markers:
            # the badge slot this row does not use: outline only, so its width is visibly free
            slot_x1, slot_x0 = x1 - 14, x1 - 14 - 52
            rrect(d, (slot_x0, row0 - 10, slot_x1, row0 + 10), 10, outline=ACCENT_LINE, width=1)
            text(d, (slot_x0 + slot_x1) / 2, row0, "未占用", 9.5, NOTE, anchor="mm")
            d.line([P((slot_x0 + slot_x1) / 2), P(row0 - 12), P((slot_x0 + slot_x1) / 2), P(row0 - 20)],
                   fill=ACCENT_LINE, width=P(1))
            marker(d, (slot_x0 + slot_x1) / 2, row0 - 28, 2)
        if 3 in markers and ts_dot:
            d.line([P(x1 - ts_w + 7), P(row1 + 10), P(x1 - ts_w + 7), P(row1 + 20)],
                   fill=ACCENT_LINE, width=P(1))
            marker(d, x1 - ts_w + 7, row1 + 28, 3)
        if 4 in markers and bold_title:
            d.line([P(cx0 + 3), P(row0 - 12), P(cx0 + 12), P(row0 - 20)],
                   fill=ACCENT_LINE, width=P(1))
            marker(d, cx0 + 16, row0 - 28, 4)


# ---------------------------------------------------------------- phone chrome
def status_bar(d):
    text(d, 22, 20, "9:41", 12.5, TEXT2, bold=True)
    for i in range(4):
        hh = 2.4 + i * 1.3
        d.rectangle([P(352 + i * 3.6), P(24 - hh / 2), P(354.2 + i * 3.6), P(24 + hh / 2)], fill=TEXT2)
    circle(d, 372, 24, 1.5, TEXT2)
    rrect(d, (383, 19.2, 396, 28.8), 2.4, outline=TEXT2, width=1)
    rrect(d, (384.6, 20.8, 392.5, 27.2), 1.2, fill=TEXT2)


def status_strip(d, y):
    circle(d, 22, y, 3.6, SUCCESS)
    text(d, 32, y, "已连接", 12, MUTED)
    text(d, 395, y, "DESKTOP-EXAMPLE", 12, MUTED, anchor="rm", max_w=150)


def header_bar(d, y0, unread_count):
    h = 46
    rrect(d, (0, y0, 411, y0 + h), 0, fill=SURFACE)
    d.rectangle([0, P(y0 + h - 0.5), P(411), P(y0 + h)], fill=BORDER_SUBTLE)
    text(d, 16, y0 + 15, "DSHRemote", 14, FG, bold=True)
    text(d, 16, y0 + 32, "W:\\Code\\VibeCoding\\DSHRemote", 11, MUTED)

    right = 395
    if unread_count:
        pill_w = 13 + 8 * len(str(unread_count))
        rrect(d, (right - pill_w, y0 + 7, right, y0 + 23), 8, fill=ACCENT_SUBTLE,
              outline=ACCENT_LINE, width=0.8)
        circle(d, right - pill_w + 8, y0 + 15, 2.6, ACCENT)
        text(d, right - pill_w + 14.5, y0 + 15, str(unread_count), 11, ACCENT_STRONG, bold=True)
        right -= pill_w + 10
    circle(d, right - 4, y0 + 15, 3.6, SUCCESS)
    text(d, right - 12, y0 + 15, "12", 12, MUTED, anchor="rm")
    return y0 + h


def summary_row(d, y, new_design, unread=2, running=1):
    if not new_design:
        text(d, 16, y, "12 个会话 · 1 个运行中", 12, MUTED)
        return
    x = 16
    for s, c, b in [("12 个会话", MUTED, False), (" · ", MUTED, False),
                    (f"{running} 个运行中", SUCCESS, False), (" · ", MUTED, False),
                    (f"{unread} 个待查看", ACCENT_STRONG, True)]:
        text(d, x, y, s, 12, c, bold=b)
        x += d.textlength(s, font=font(12, b)) / S
    text(d, x + 2, y - 0.4, "›", 13, ACCENT_STRONG, bold=True)


# ---------------------------------------------------------------- sheet helpers
def canvas_dp(w, h, bg=PAGE):
    img = Image.new("RGBA", (P(w), P(h)), bg)
    return img, ImageDraw.Draw(img)


def flatten(img):
    """Alpha-composite onto the page colour: RGBA->RGB keeps raw RGB otherwise, which turns every
    translucent fill into a full-strength blob."""
    out = Image.new("RGB", img.size, PAGE[:3])
    out.paste(img, mask=img.split()[3])
    return out


def title_block(d, x, y, title, subtitle=None):
    text(d, x, y, title, 19, FG, bold=True)
    if subtitle:
        text(d, x, y + 26, subtitle, 11.5, NOTE)


ROWS = [
    dict(title="修复会话列表未读状态", cwd="VibeCoding\\DSHRemote", model="v4.1-flash", ts="刚刚", state="unread"),
    dict(title="VPS 网关 tunnel 断流排查", cwd="DSHRemote\\relay", model="v4.1-flash", ts="3 分钟前", state="failed"),
    dict(title="重构 Arc 主题 token", cwd="Arc.Avalonia\\Theme", model="v4.1-flash", ts="8 分钟前", state="pending"),
    dict(title="长截图探针 · PuraMarkdown", cwd="PuraMarkdown\\render", model="v4.1-flash", ts="现在", state="running"),
    dict(title="手机端流量优化实测", cwd="DSHRemote\\docs", model="v3.2", ts="14:02", state="read"),
    dict(title="智能账单 OCR 对账", cwd="我的账单APP\\ocr", model="v4.1-flash", ts="昨天", state="read"),
]


def phone(new_design):
    img, d = canvas_dp(411, 700, BG)
    status_bar(d)
    y = 56
    status_strip(d, y)
    y = header_bar(d, y + 14, 2 if new_design else 0)
    summary_row(d, y + 16, new_design)
    y += 40
    for r in ROWS:
        session_row(d, 16, 395, y, **r, new_design=new_design)
        y += ROW_H + GAP
    return img


def sheet(items, path, pad=34, gap=44, caption_size=12.5):
    """items: [(rgba image, caption)] laid out in a row."""
    w = sum(i.width for i, _ in items) + P(gap) * (len(items) - 1) + P(pad) * 2
    h = max(i.height for i, _ in items) + P(pad) * 2 + P(26)
    canvas, d = canvas_dp(w / S, h / S)
    x = pad
    for im, cap in items:
        canvas.alpha_composite(im, (P(x), P(pad)))
        if cap:
            d.text((P(x + im.width / S / 2), P(pad) + im.height + P(15)), cap,
                   font=font(caption_size), fill=TEXT2, anchor="mm")
        x += im.width / S + gap
    flatten(canvas).save(path)
    print("wrote", path)

def main():
    os.makedirs(OUT, exist_ok=True)
    sheet([(phone(False), "现状 · 只有「运行中」，跑完就混进历史"),
           (phone(True), "方案 · 左轨 + 徽标 + 时间着色")],
          os.path.join(OUT, "before-after.png"))

    # ---- states.png -------------------------------------------------------
    global S
    img, d = canvas_dp(700, 566, BG)
    title_block(d, 28, 26, "五种状态", "同一套布局：行高不变，主列宽度最多让出一个徽标")

    items = [
        ("running", "运行中", "绿轨 + 现有徽标；未读与否靠时间区分"),
        ("pending", "待审批 / 待回答", "琥珀轨 + 琥珀徽标；优先级最高"),
        ("unread", "完成未读", "紫轨 + 标题加粗 + 时间着色前置圆点"),
        ("failed", "失败未读", "红轨 + 红徽标 + 红时间；三重冗余"),
        ("read", "已读空闲", "什么都不画：轨道位置留白，行宽与未读完全一致"),
    ]
    y = 92
    for state, name, desc in items:
        session_row(d, 28, 407, y, title="修复会话列表未读状态", cwd="VibeCoding\\DSHRemote",
                    model="v4.1-flash", ts="3 分钟前", state=state, new_design=True)
        text(d, 432, y + 22, name, 13, FG, bold=True)
        text(d, 432, y + 42, desc, 10.5, NOTE, max_w=250)
        y += ROW_H + 16
    flatten(img).save(os.path.join(OUT, "states.png"))
    print("wrote states.png")

    # ---- anatomy.png ------------------------------------------------------
    S = 3
    _fonts.clear()
    img, d = canvas_dp(720, 336, BG)
    title_block(d, 24, 20, "一行里的四个通道",
                "① 左轨 3×26dp ② 徽标槽（复用现有位置）③ 时间着色 + 圆点 ④ 标题字重")
    row_y = 92
    session_row(d, 52, 520, row_y, title="修复会话列表未读状态", cwd="VibeCoding\\DSHRemote",
                model="v4.1-flash", ts="3 分钟前", state="unread", new_design=True,
                markers={1, 2, 3, 4})

    # callouts for the two channels that need words, below the row
    y = row_y + ROW_H + 26
    notes = [
        ("①", "左轨", "3dp × 26dp，落在 14dp 内边距里：不占行高、不挤标题宽度"),
        ("②", "徽标", "沿用「运行中」槽位：仅待审批 / 失败占用，完成未读不占"),
        ("③", "时间", "未读：前置 6dp 圆点 + 状态色 + 加粗；已读：灰色常规"),
        ("④", "标题", "未读 Medium → SemiBold；已读行维持现状"),
    ]
    col_w = 340
    for i, (n, head, body) in enumerate(notes):
        cx = 24 + (i % 2) * col_w
        cy = y + (i // 2) * 78
        marker(d, cx + 8, cy + 8, n, r=7)
        text(d, cx + 22, cy + 8, head, 12, FG, bold=True)
        text(d, cx + 22, cy + 28, body, 9.6, NOTE, max_w=col_w - 40)
    flatten(img).save(os.path.join(OUT, "anatomy.png"))
    print("wrote anatomy.png")


if __name__ == "__main__":
    main()
