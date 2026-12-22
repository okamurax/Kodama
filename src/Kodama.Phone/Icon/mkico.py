# kodama.svg から kodama.ico（16〜256 px の 9 枚）を作る。Mac で動かす（SVG を描くのに qlmanage を使う）。
#   python3 mkico.py kodama.svg kodama.ico
# qlmanage は背景を白で塗るので、白地と黒地で 1 回ずつ描き、その差から透明度を求める。
# 小さい絵は大きく描いたものを平均して縮める（960 px から 16〜64、1024 px から 128・256。どれも割り切れる）。
# どの大きさも 32 ビットの BMP で入れる（PNG の段は入れない）。Windows 本体は PNG の段も読めるが、Parallels が Mac の Dock に出すときなど、
# 外のソフトは BMP の段しか読めないことがある（Tsuzuri の App.ico と同じ。2026-12-21）。
import os, struct, subprocess, sys, tempfile, zlib

def readpng(path):
    d = open(path, "rb").read(); pos = 8; idat = b""
    while pos < len(d):
        n, t = struct.unpack(">I4s", d[pos:pos + 8]); c = d[pos + 8:pos + 8 + n]
        if t == b"IHDR":
            w, h, bd, ct = struct.unpack(">IIBB", c[:10]); assert bd == 8 and ct == 6, "RGBA 8 ビットのみ"
        if t == b"IDAT": idat += c
        pos += 12 + n
    raw = zlib.decompress(idat); st = w * 4; out = bytearray(h * st); prev = bytearray(st); i = 0
    for y in range(h):
        f = raw[i]; i += 1; line = bytearray(raw[i:i + st]); i += st
        if f == 1:
            for x in range(4, st): line[x] = (line[x] + line[x - 4]) & 255
        elif f == 2:
            for x in range(st): line[x] = (line[x] + prev[x]) & 255
        elif f == 3:
            for x in range(st): line[x] = (line[x] + ((line[x - 4] if x >= 4 else 0) + prev[x]) // 2) & 255
        elif f == 4:
            for x in range(st):
                a = line[x - 4] if x >= 4 else 0; b = prev[x]; c = prev[x - 4] if x >= 4 else 0
                p = a + b - c; pa = abs(p - a); pb = abs(p - b); pc = abs(p - c)
                line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        out[y * st:(y + 1) * st] = line; prev = line
    return w, out

def render(svg, size, bg, tmp):
    # 外側の <svg> の直後に背景の四角を足し、大きさを size にして描く。
    head, rest = svg.split(">", 1)
    src = head.replace("<svg ", f'<svg width="{size}" height="{size}" ', 1) + f'><rect width="64" height="64" fill="{bg}"/>' + rest
    name = os.path.join(tmp, f"i{size}{bg}.svg"); open(name, "w").write(src)
    subprocess.run(["qlmanage", "-t", "-s", str(size), "-o", tmp, name], check=True, capture_output=True)
    return readpng(name + ".png")

def matte(svg, size, tmp):
    w, W = render(svg, size, "white", tmp); _, B = render(svg, size, "black", tmp); o = bytearray(len(W))
    for i in range(0, len(W), 4):
        a = 255 - max(W[i] - B[i], W[i + 1] - B[i + 1], W[i + 2] - B[i + 2]); o[i + 3] = a
        if a:
            for k in range(3): o[i + k] = min(255, round(B[i + k] * 255 / a))
    assert o[3] == 0, "角が透明になっていない"
    return w, o

def down(w, src, s):
    k = w // s; n = k * k; res = bytearray(s * s * 4)
    for y in range(s):
        for x in range(s):
            r = g = b = a = 0
            for yy in range(y * k, y * k + k):
                o = (yy * w + x * k) * 4
                for xx in range(k):
                    A = src[o + 3]; r += src[o] * A; g += src[o + 1] * A; b += src[o + 2] * A; a += A; o += 4
            q = (y * s + x) * 4
            if a: res[q] = round(r / a); res[q + 1] = round(g / a); res[q + 2] = round(b / a)
            res[q + 3] = round(a / n)
    return res

def dib(s, px):
    hdr = struct.pack("<IiiHHIIiiII", 40, s, s * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    body = bytearray()
    for y in range(s - 1, -1, -1):
        for x in range(s):
            q = (y * s + x) * 4; body += bytes((px[q + 2], px[q + 1], px[q], px[q + 3]))
    return hdr + bytes(body) + bytes(((s + 31) // 32) * 4 * s)  # 最後は AND マスク（透明度は 32 ビットの側で持つので全部 0）

def main(svg_path, ico_path):
    svg = open(svg_path).read().strip()
    with tempfile.TemporaryDirectory() as tmp:
        w960, s960 = matte(svg, 960, tmp); w1024, s1024 = matte(svg, 1024, tmp)
    imgs = []
    for s in (16, 20, 24, 32, 40, 48, 64): imgs.append((s, dib(s, down(w960, s960, s))))
    for s in (128, 256):
        imgs.append((s, dib(s, down(w1024, s1024, s))))
    head = struct.pack("<HHH", 0, 1, len(imgs)); off = 6 + 16 * len(imgs); body = b""
    for s, d in imgs:
        head += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(d), off); off += len(d); body += d
    open(ico_path, "wb").write(head + body)

if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
