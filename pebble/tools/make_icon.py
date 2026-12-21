# Draws the launcher icon: a stopwatch whose ring is three-quarters full, like the in-app timer icon.
import math, sys
from PIL import Image
N, SS = 25, 8  # pixels, supersamples per axis
CX, CY = 12.5, 14.5
R_OUT, THIN, THICK = 10.2, 2.25, 4.4
FILL_DEG = 270  # clockwise from 12 o'clock

def inside(x, y):
    dx, dy = x - CX, y - CY
    r = math.hypot(dx, dy)
    ang = math.degrees(math.atan2(dx, -dy)) % 360  # 0 at 12 o'clock, clockwise
    if R_OUT - THIN <= r <= R_OUT: return True                    # thin outline all round
    if ang <= FILL_DEG and R_OUT - THICK <= r <= R_OUT: return True  # the time left
    if 10.0 <= x <= 15.0 and 0.6 <= y <= 3.0: return True          # crown
    if 11.4 <= x <= 13.6 and 3.0 <= y <= R_OUT and y <= CY - R_OUT + 1: return True  # stem
    if r <= 1.6: return True                                       # centre pin
    return False

def render(n, ss):
    img = Image.new("LA", (n, n), (0, 0))
    for py in range(n):
        for px in range(n):
            hits = sum(inside((px + (i + .5) / ss) * N / n, (py + (j + .5) / ss) * N / n)
                       for i in range(ss) for j in range(ss))
            if hits * 2 >= ss * ss: img.putpixel((px, py), (0, 255))
    return img

out = sys.argv[1]  # e.g. resources/images; previews land there too, so delete them after
icon = render(N, SS)
icon.save(out + "/menu_icon.png", optimize=True)
# Previews: the icon blown up 8x, on white and on the dark highlight.
big = icon.resize((N * 8, N * 8), Image.NEAREST)
for name, bg, fg in (("preview_light.png", (255, 255, 255), (0, 0, 0)), ("preview_dark.png", (0, 85, 170), (255, 255, 255))):
    p = Image.new("RGB", big.size, bg)
    p.paste(Image.new("RGB", big.size, fg), mask=big.getchannel("A"))
    p.save(out + "/" + name)
