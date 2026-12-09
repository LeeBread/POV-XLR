"""POV-XLR app icon: the eye with XLR underneath, so small sizes read as the XLR version."""
import os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
os.chdir(os.path.dirname(os.path.abspath(__file__)))
from PIL import Image
import make_logo as L


def trim(img):
    return img.crop(img.getchannel("A").getbbox())


EYE = trim(L.EYE)
XLR = trim(L.recolour(L.XLR, L.GREEN))


def mark(side, xlr_frac=0.42, gap_frac=0.06):
    """Square mark: eye on top, XLR below, both as wide as the square allows."""
    big = 1024
    out = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    usable = int(big * 0.96)
    xlr_h = int(usable * xlr_frac)
    xlr = XLR.resize((int(XLR.width * xlr_h / XLR.height), xlr_h), Image.LANCZOS)
    if xlr.width > usable:
        xlr = XLR.resize((usable, int(XLR.height * usable / XLR.width)), Image.LANCZOS)
    eye_h = usable - xlr.height - int(usable * gap_frac)
    eye = EYE.resize((int(EYE.width * eye_h / EYE.height), eye_h), Image.LANCZOS)
    if eye.width > usable:
        eye = EYE.resize((usable, int(EYE.height * usable / EYE.width)), Image.LANCZOS)
    total = eye.height + int(usable * gap_frac) + xlr.height
    y = (big - total) // 2
    out.alpha_composite(eye, ((big - eye.width) // 2, y))
    out.alpha_composite(xlr, ((big - xlr.width) // 2, y + eye.height + int(usable * gap_frac)))
    return out.resize((side, side), Image.LANCZOS)


if __name__ == "__main__":
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    frames = [mark(s) for s in sizes]
    frames[-1].save("pov-xlr.ico", format="ICO", sizes=[(s, s) for s in sizes], append_images=frames[:-1])
    mark(1024).save("pov-xlr-icon.png")
    # preview on dark and light taskbar colours
    sheet = Image.new("RGBA", (40 + sum(s + 24 for s in (16, 24, 32, 48, 256)), 2 * (256 + 30) + 10), (0, 0, 0, 0))
    for row, bg in enumerate(((32, 32, 32, 255), (243, 243, 243, 255))):
        y = 10 + row * (256 + 30)
        band = Image.new("RGBA", (sheet.width, 256 + 20), bg)
        sheet.alpha_composite(band, (0, y - 10))
        x = 20
        for s, f in zip((16, 24, 32, 48, 256), [mark(s) for s in (16, 24, 32, 48, 256)]):
            sheet.alpha_composite(f, (x, y))
            x += s + 24
    sheet.save("icon_preview.png")
    print("ok")
