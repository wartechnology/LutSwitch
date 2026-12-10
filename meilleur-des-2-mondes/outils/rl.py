#!/usr/bin/env python3
"""
residual_lut.py — option A « hybride » pour le LG 27GX790A.

Base (appliquée PARTOUT par la sortie GPU, via novideo_srgb) :
    B(z) = regamma_j( sum_k M[j,k] * g(z_k) )
      g        = courbe cible (puissance 2.4, réglage « Custom gamma » 2.4 / 100 % de novideo_srgb)
      M        = profil.matrix^-1 * RGBToPCSXYZ(Rec709 D65)   (identique à novideo_srgb)
      regamma_j= vcgt_j( TRC_j^-1(.) )                        (identique à novideo_srgb)

Résiduel (appliqué seulement sur le bureau, par colordwm) :
    R = B^-1 o L      de sorte que   B(R(x)) = L(x)   (ta LUT DwmLut actuelle, exactement)

En jeu (independent flip / MPO), seule B s'applique : correction matrice + courbes par canal.
Sur le bureau : B(R(x)) = L(x) : ta LUT 3D exacte, sans double correction.

Le parseur ICC est un portage fidèle de novideo_srgb/ICCMatrixProfile.cs (A2B1 lut16 prioritaire,
sinon rXYZ/gXYZ/bXYZ + rTRC/gTRC/bTRC), pour que B corresponde à ce que la carte applique vraiment.

Usage :
    python residual_lut.py profil.icm ta_lut.cube sortie_residuelle.cube [--gamma 2.4] [--size 65]
"""
import argparse
import struct
import sys

import numpy as np

D50 = np.array([0.9642, 1.0, 0.8249])
BRADFORD = np.array([[0.8951, 0.2664, -0.1614],
                     [-0.7502, 1.7135, 0.0367],
                     [0.0389, -0.0685, 1.0296]])
REC709 = dict(r=(0.64, 0.33), g=(0.30, 0.60), b=(0.15, 0.06), w=(0.3127, 0.3290))
DISPLAYP3 = dict(r=(0.68, 0.32), g=(0.265, 0.69), b=(0.15, 0.06), w=(0.3127, 0.3290))
TARGETS = {"srgb": REC709, "p3": DISPLAYP3}


# ----------------------------------------------------------------------------- courbes 1D
class Curve:
    """Courbe 1D tabulée (LutToneCurve / DoubleToneCurve de novideo), interpolation linéaire."""

    def __init__(self, values):
        self.v = np.asarray(values, dtype=np.float64)
        self.x = np.linspace(0.0, 1.0, len(self.v))

    def sample(self, x):
        return np.interp(np.clip(x, 0.0, 1.0), self.x, self.v)

    def inverse(self, y):
        # même logique que SampleInverseAt : courbe supposée monotone croissante
        v = np.maximum.accumulate(self.v)
        return np.interp(y, v, self.x, left=0.0, right=1.0)


class GammaCurve:
    def __init__(self, gamma):
        self.g = gamma

    def sample(self, x):
        return np.power(np.clip(x, 0.0, 1.0), self.g)

    def inverse(self, y):
        return np.power(np.clip(y, 0.0, 1.0), 1.0 / self.g)


# ----------------------------------------------------------------------------- ICC
def s15f16(b, o):
    return struct.unpack(">i", b[o:o + 4])[0] / 65536.0


def read_curv(b, o):
    if b[o:o + 4] != b"curv":
        raise ValueError("TRC n'est pas de type curv")
    n = struct.unpack(">I", b[o + 8:o + 12])[0]
    if n == 1:
        return GammaCurve(struct.unpack(">H", b[o + 12:o + 14])[0] / 256.0)
    vals = struct.unpack(">%dH" % n, b[o + 12:o + 12 + 2 * n])
    return Curve(np.array(vals) / 65535.0)


def tetra(lut, rgb):
    """Interpolation tétraédrique d'un CLUT lut[r,g,b,c] (portage de Lut16.SampleCLUTTetrahedral)."""
    n = lut.shape[0]
    idx = np.clip(rgb, 0, 1) * (n - 1)
    i0 = np.floor(idx).astype(int)
    f = idx - i0
    i0 = np.minimum(i0, n - 1)

    def S(dx, dy, dz):
        return lut[np.minimum(i0[..., 0] + dx, n - 1), np.minimum(i0[..., 1] + dy, n - 1),
                   np.minimum(i0[..., 2] + dz, n - 1)]

    fr, fg, fb = f[..., 0:1], f[..., 1:2], f[..., 2:3]
    out = np.zeros(rgb.shape)
    c = [
        (fr > fg) & (fg > fb),
        (fr > fg) & ~(fg > fb) & (fr > fb),
        (fr > fg) & ~(fg > fb) & ~(fr > fb),
        ~(fr > fg) & (fb > fg),
        ~(fr > fg) & ~(fb > fg) & (fb > fr),
        ~(fr > fg) & ~(fb > fg) & ~(fb > fr),
    ]
    v = [
        (1 - fr) * S(0, 0, 0) + (fr - fg) * S(1, 0, 0) + (fg - fb) * S(1, 1, 0) + fb * S(1, 1, 1),
        (1 - fr) * S(0, 0, 0) + (fr - fb) * S(1, 0, 0) + (fb - fg) * S(1, 0, 1) + fg * S(1, 1, 1),
        (1 - fb) * S(0, 0, 0) + (fb - fr) * S(0, 0, 1) + (fr - fg) * S(1, 0, 1) + fg * S(1, 1, 1),
        (1 - fb) * S(0, 0, 0) + (fb - fg) * S(0, 0, 1) + (fg - fr) * S(0, 1, 1) + fr * S(1, 1, 1),
        (1 - fg) * S(0, 0, 0) + (fg - fb) * S(0, 1, 0) + (fb - fr) * S(0, 1, 1) + fr * S(1, 1, 1),
        (1 - fg) * S(0, 0, 0) + (fg - fr) * S(0, 1, 0) + (fr - fb) * S(1, 1, 0) + fb * S(1, 1, 1),
    ]
    for cond, val in zip(c, v):
        out = np.where(cond, val, out)
    return out


def load_icc(path):
    b = open(path, "rb").read()
    if b[0x24:0x28] != b"acsp" or b[0xC:0x10] != b"mntr" or b[0x10:0x18] != b"RGB XYZ ":
        raise ValueError("profil ICC écran RGB/XYZ attendu")
    count = struct.unpack(">I", b[0x80:0x84])[0]
    matrix = np.zeros((3, 3))
    trcs = [None, None, None]
    vcgt = None
    use_clut = False
    for i in range(count):
        sig, off, size = struct.unpack(">4sII", b[0x84 + 12 * i:0x84 + 12 * i + 12])
        sig = sig.decode("latin-1")
        ch = "rgb".find(sig[0])
        if sig == "A2B1":
            if b[off:off + 4] != b"mft2":
                raise ValueError("A2B1 n'est pas un lut16")
            nin, nout, pts = b[off + 8], b[off + 9], b[off + 10]
            o = off + 12 + 36
            nie, noe = struct.unpack(">HH", b[o:o + 4]); o += 4
            inp = []
            for _ in range(3):
                inp.append(Curve(np.array(struct.unpack(">%dH" % nie, b[o:o + 2 * nie])) / 65535.0)); o += 2 * nie
            clut = np.array(struct.unpack(">%dH" % (pts ** 3 * 3), b[o:o + 2 * pts ** 3 * 3]),
                            dtype=np.float64).reshape(pts, pts, pts, 3) / 65535.0
            o += 2 * pts ** 3 * 3
            outc = []
            for _ in range(3):
                # LutToneCurve(table, 32768) : valeurs XYZ encodées /32768
                outc.append(Curve(np.array(struct.unpack(">%dH" % noe, b[o:o + 2 * noe])) / 32768.0)); o += 2 * noe

            def lut16(rgb):
                x = np.stack([inp[k].sample(rgb[..., k]) for k in range(3)], -1)
                y = tetra(clut, x)
                return np.stack([outc[k].sample(y[..., k]) for k in range(3)], -1)

            black = lut16(np.zeros((1, 3)))[0]
            prim = [lut16(np.array([[1.0, 0, 0]]))[0], lut16(np.array([[0, 1.0, 0]]))[0],
                    lut16(np.array([[0, 0, 1.0]]))[0]]
            Mp = np.zeros((3, 3))
            for j in range(3):
                p = prim[j] - black
                Mp[:, j] = p / p[1]
            M = Mp @ np.diag(np.linalg.inv(Mp) @ D50)
            matrix = M
            Minv = np.linalg.inv(M)
            n = 4096
            gray = np.linspace(0, 1, n)[:, None].repeat(3, 1)
            tr = np.clip((Minv @ lut16(gray).T).T, 0, 1)
            tr[-1, :] = 1
            trcs = [Curve(tr[:, k]) for k in range(3)]
            use_clut = True
        elif sig.endswith("TRC") and not use_clut and ch >= 0:
            trcs[ch] = read_curv(b, off)
        elif sig.endswith("XYZ") and not use_clut and ch >= 0 and sig != "wtpt":
            for j in range(3):
                matrix[j, ch] = s15f16(b, off + 8 + 4 * j)
        elif sig == "vcgt":
            typ = struct.unpack(">I", b[off + 8:off + 12])[0]
            if typ != 0:
                raise ValueError("vcgt de type table attendu")
            nch, ne, es = struct.unpack(">HHH", b[off + 12:off + 18])
            o = off + 18
            vc = []
            for _ in range(nch):
                if es == 2:
                    vals = np.array(struct.unpack(">%dH" % ne, b[o:o + 2 * ne])) / 65535.0; o += 2 * ne
                else:
                    vals = np.frombuffer(b[o:o + ne], dtype=np.uint8) / 255.0; o += ne
                vc.append(Curve(vals))
            vcgt = vc
    if any(t is None for t in trcs):
        raise ValueError("courbes TRC manquantes dans le profil")
    global FWD
    FWD=lut16
    return matrix, trcs, vcgt, use_clut


def rgb_to_pcs(cs):
    def xyz(xy):
        x, y = xy
        return np.array([x / y, 1.0, (1 - x - y) / y])

    Mp = np.stack([xyz(cs["r"]), xyz(cs["g"]), xyz(cs["b"])], 1)
    wt = xyz(cs["w"])
    M = Mp @ np.diag(np.linalg.inv(Mp) @ wt)
    aws, awd = BRADFORD @ wt, BRADFORD @ D50
    chad = np.linalg.inv(BRADFORD) @ np.diag(awd / aws) @ BRADFORD
    return chad @ M


# ----------------------------------------------------------------------------- .cube
def read_cube(path):
    size, data = None, []
    for line in open(path, encoding="utf-8", errors="replace"):
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        if s.upper().startswith("LUT_3D_SIZE"):
            size = int(s.split()[1]); continue
        if s[0].isdigit() or s[0] in "-.":
            data.append([float(v) for v in s.split()[:3]])
    a = np.array(data)
    assert size and len(a) == size ** 3, "cube invalide"
    return a.reshape(size, size, size, 3), size  # index [b][g][r] (rouge le plus rapide)


def write_cube(path, lut, title):
    n = lut.shape[0]
    with open(path, "w", newline="\n") as f:
        f.write('TITLE "%s"\n# Residuel option A (novideo_srgb + colordwm) - genere par residual_lut.py\n' % title)
        f.write("LUT_3D_SIZE %d\n" % n)
        for v in lut.reshape(-1, 3):
            f.write("%.6f %.6f %.6f\n" % tuple(v))


# ----------------------------------------------------------------------------- calcul
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("icc")
    ap.add_argument("cube")
    ap.add_argument("out")
    ap.add_argument("--gamma", type=float, default=2.4)
    ap.add_argument("--target", choices=sorted(TARGETS), default="srgb",
                    help="cible réglée dans novideo_srgb : srgb (= sRGB/BT.709) ou p3 (= Display P3)")
    args = ap.parse_args()

    Mprof, trcs, vcgt, use_clut = load_icc(args.icc)
    M = np.linalg.inv(Mprof) @ rgb_to_pcs(TARGETS[args.target])
    Minv = np.linalg.inv(M)
    g = GammaCurve(args.gamma)
    print("profil :", "A2B1 (CLUT)" if use_clut else "matrice + TRC", "| vcgt :", "oui" if vcgt else "non")
    print("matrice cible->ecran (novideo) :\n", np.round(M, 4))

    def B(z):  # base GPU (novideo_srgb)
        lin = (M @ g.sample(z).reshape(-1, 3).T).T
        out = np.empty_like(lin)
        for j in range(3):
            v = trcs[j].inverse(np.clip(lin[:, j], 0, 1))
            out[:, j] = vcgt[j].sample(v) if vcgt else v
        return out.reshape(z.shape)

    def Binv(y):
        y = y.reshape(-1, 3)
        u = np.empty_like(y)
        for j in range(3):
            v = vcgt[j].inverse(y[:, j]) if vcgt else y[:, j]
            u[:, j] = trcs[j].sample(v)
        lin = (Minv @ u.T).T
        clipped = (lin < -1e-4) | (lin > 1 + 1e-4)
        return g.inverse(np.clip(lin, 0, 1)), clipped.any(1)

    L, n = read_cube(args.cube)
    r = np.linspace(0, 1, n)
    grid = np.stack(np.meshgrid(r, r, r, indexing="ij"), -1)[..., ::-1]  # [b][g][r] -> (r,g,b)
    R, clip = Binv(L)
    R = R.reshape(L.shape)
    back = B(R)
    err = np.abs(back - L).max()
    dev = np.abs(R - grid)
    print("taille LUT %d^3 | erreur B(R(x)) vs ta LUT : max %.5f" % (n, err))
    print("ecart du residuel a l'identite : moyen %.4f, 95%% %.4f, max %.4f"
          % (dev.mean(), np.percentile(dev, 95), dev.max()))
    print("noeuds hors gamut de la base (ecretes) : %.2f %%" % (100 * clip.mean()))
    gray = dev[np.arange(n), np.arange(n), np.arange(n)]
    print("ecart sur les gris : max %.4f" % gray.max())
    write_cube(args.out, R, "residuel " + args.cube)
    print("ecrit :", args.out)


if __name__ == "__main__":
    main()
