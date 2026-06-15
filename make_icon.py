"""Generates the app icons (multi-resolution .ico, crisp 16px–256px):
  app.ico       — white mouse on a blurple rounded tile
  app_warn.ico  — same, + orange rounded exclamation (bottom-right) for low battery (7-15%)
  app_crit.ico  — same, + red rounded exclamation for critical battery (<7%)"""
import os
from PIL import Image, ImageDraw

D = os.path.dirname(os.path.abspath(__file__))
S = 256
tile_color = (88, 86, 214, 255)
white = (255, 255, 255, 255)
ICO_SIZES = [(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)]


def build_base():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    margin = int(S * 0.05)
    d.rounded_rectangle([margin, margin, S - margin, S - margin], radius=int(S * 0.22), fill=tile_color)
    bodyW, bodyH = S * 0.40, S * 0.56
    left, top = (S - bodyW) / 2, (S - bodyH) / 2
    d.rounded_rectangle([left, top, left + bodyW, top + bodyH], radius=bodyW / 2, fill=white)
    cx = S / 2
    seam_w = max(2, int(S * 0.013))
    d.line([(cx, top + bodyH * 0.12), (cx, top + bodyH * 0.45)], fill=tile_color, width=seam_w)
    wheelW, wheelH = bodyW * 0.18, bodyH * 0.17
    wl, wt = cx - wheelW / 2, top + bodyH * 0.10
    d.rounded_rectangle([wl, wt, wl + wheelW, wt + wheelH], radius=wheelW / 2, fill=tile_color)
    return img


def add_exclamation(img, color):
    d = ImageDraw.Draw(img)
    ex = S * 0.71                 # bottom-right placement
    stem_w = S * 0.12
    stem_top, stem_bot = S * 0.42, S * 0.70
    dot_d = S * 0.13
    dot_top = S * 0.755
    d.rounded_rectangle([ex - stem_w / 2, stem_top, ex + stem_w / 2, stem_bot], radius=stem_w / 2, fill=color)
    d.rounded_rectangle([ex - dot_d / 2, dot_top, ex + dot_d / 2, dot_top + dot_d], radius=dot_d / 2, fill=color)
    return img


def save(img, name):
    out = os.path.join(D, name)
    img.save(out, format="ICO", sizes=ICO_SIZES)
    print("wrote", out)


save(build_base(), "app.ico")
save(add_exclamation(build_base(), (245, 130, 32, 255)), "app_warn.ico")
save(add_exclamation(build_base(), (220, 38, 38, 255)), "app_crit.ico")
