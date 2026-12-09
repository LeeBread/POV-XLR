"""Builds POV-XLR logo variants from the user's POV logo (pov_src.png, transparent)."""
from PIL import Image, ImageDraw, ImageFilter

SRC = Image.open("pov_src.png").convert("RGBA")
GREEN = (3, 248, 179, 255)
WHITE = (253, 251, 250, 255)
TOP, BOT = 733, 932            # letter band in the source
H = BOT - TOP


def crop(box):
    return SRC.crop(box)


def recolour(img, colour):
    """Keep the alpha of img, paint it one colour."""
    out = Image.new("RGBA", img.size, colour)
    out.putalpha(img.getchannel("A"))
    return out


def smooth(mask, radius=6):
    """Round sharp polygon corners a little, like the source letters."""
    return mask.filter(ImageFilter.GaussianBlur(radius)).point(lambda v: 255 if v > 127 else 0).filter(ImageFilter.GaussianBlur(1))


# Source letters (x ranges measured from the image).
P = crop((218, TOP, 471, BOT + 1))
O = crop((486, TOP, 759, BOT + 1))
V = crop((790, TOP, 1038, BOT + 1))
EYE = crop((205, 282, 1048, 688))
STROKE_X = 68                   # horizontal width of the V's diagonal strokes


def letter_L():
    # Stem and foot at the source stroke weight, small end rounding like the P's stem,
    # and the O's large rounding on the outer bottom-left corner only.
    s = 4
    w, h, t = 205, H + 1, 62
    small, big = 12 * s, 52 * s
    stems = Image.new("L", (w * s, h * s), 0)
    d = ImageDraw.Draw(stems)
    d.rounded_rectangle((0, 0, t * s, h * s - 1), radius=small, fill=255)
    d.rounded_rectangle((0, (h - t) * s, w * s - 1, h * s - 1), radius=small, fill=255)
    d.rectangle((0, (h - t) * s, t * s, h * s - 1 - small), fill=255)   # square inner joint
    outer = Image.new("L", stems.size, 0)
    ImageDraw.Draw(outer).rounded_rectangle((0, 0, w * s - 1, h * s - 1), radius=big, fill=255)
    top = Image.new("L", stems.size, 0)                                   # keep the stem top small-rounded
    ImageDraw.Draw(top).rectangle((0, 0, t * s, (h // 2) * s), fill=255)
    outer = Image.composite(Image.new("L", stems.size, 255), outer, top)
    m = Image.composite(stems, Image.new("L", stems.size, 0), outer).resize((w, h), Image.LANCZOS)
    out = Image.new("RGBA", (w, h), WHITE)
    out.putalpha(m)
    return out


def letter_X():
    w = 250
    s = 4                                            # supersample
    m = Image.new("L", (w * s, H * s), 0)
    d = ImageDraw.Draw(m)
    sw = STROKE_X * s
    d.polygon([(0, 0), (sw, 0), (w * s, H * s), (w * s - sw, H * s)], fill=255)
    d.polygon([(w * s - sw, 0), (w * s, 0), (sw, H * s), (0, H * s)], fill=255)
    m = smooth(m, 5 * s).resize((w, H), Image.LANCZOS)
    out = Image.new("RGBA", (w, H), WHITE)
    out.putalpha(m)
    return out


def letter_R():
    p = P.copy()
    w, h = p.size
    s = 4
    extra = 30
    m = Image.new("L", ((w + extra) * s, h * s), 0)
    m.paste(p.getchannel("A").resize((w * s, h * s), Image.LANCZOS), (0, 0))
    d = ImageDraw.Draw(m)
    sw = STROKE_X * s
    # leg from the bowl's lower middle to the bottom right, at the V's thickness
    x0 = int(w * 0.42) * s
    y0 = int(h * 0.62) * s
    x1 = (w + extra) * s
    d.polygon([(x0, y0), (x0 + sw, y0), (x1, h * s), (x1 - sw, h * s)], fill=255)
    m = smooth(m, 3 * s).resize((w + extra, h), Image.LANCZOS)
    out = Image.new("RGBA", (w + extra, h), WHITE)
    out.putalpha(m)
    return out


def word(letters, gap):
    width = sum(l.size[0] for l in letters) + gap * (len(letters) - 1)
    out = Image.new("RGBA", (width, H + 1), (0, 0, 0, 0))
    x = 0
    for l in letters:
        out.alpha_composite(l, (x, 0))
        x += l.size[0] + gap
    return out


POV = crop((218, TOP, 1038, BOT + 1))
XLR = word([letter_X(), letter_L(), letter_R()], 28)


def scaled(img, f):
    return img.resize((max(1, int(img.size[0] * f)), max(1, int(img.size[1] * f))), Image.LANCZOS)


def stacked(xlr_colour, xlr_scale):
    """Eye, POV, then XLR underneath (square logo)."""
    x = recolour(scaled(XLR, xlr_scale), xlr_colour)
    w = max(EYE.size[0], POV.size[0], x.size[0]) + 160
    h = EYE.size[1] + 50 + POV.size[1] + 40 + x.size[1] + 160
    side = max(w, h)
    out = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    y = (side - h) // 2 + 80
    for part, gap in ((EYE, 50), (POV, 40), (x, 0)):
        out.alpha_composite(part, ((side - part.size[0]) // 2, y))
        y += part.size[1] + gap
    return out


def inline():
    """Eye on top, 'POV' white + 'XLR' green on one line."""
    x = recolour(XLR, GREEN)
    line = word([POV, x], 70)
    w = max(EYE.size[0], line.size[0]) + 160
    h = EYE.size[1] + 50 + line.size[1] + 160
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    out.alpha_composite(EYE, ((w - EYE.size[0]) // 2, 80))
    out.alpha_composite(line, ((w - line.size[0]) // 2, 80 + EYE.size[1] + 50))
    return out


def on_dark(img, colour=(16, 17, 20, 255)):
    bg = Image.new("RGBA", img.size, colour)
    bg.alpha_composite(img)
    return bg


if __name__ == "__main__":
    a = stacked(GREEN, 0.62)
    b = stacked(GREEN, 1.0)
    c = inline()
    for name, img in (("A_stacked_small_xlr", a), ("B_stacked_full_xlr", b), ("C_inline", c)):
        img.save(f"pov_xlr_{name}.png")
    # comparison sheet on a dark background
    th = [scaled(on_dark(i), 420 / i.size[1]) for i in (a, b, c)]
    sheet = Image.new("RGBA", (sum(t.size[0] for t in th) + 40 * 4, 500), (40, 42, 48, 255))
    x = 40
    for t in th:
        sheet.alpha_composite(t, (x, 40))
        x += t.size[0] + 40
    sheet.save("compare.png")
    print("ok", [i.size for i in (a, b, c)])
