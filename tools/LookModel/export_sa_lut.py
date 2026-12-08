"""
Builds look-sa-lut.onnx, the model behind the editor's learned film look, from SA-LUT's published weights
(https://github.com/Ry3nG/SA-LUT, ICCV 2025; S-Lab License 1.0, non-commercial use only). See README.md here.

    python -I export_sa_lut.py --repo SA-LUT/SA-LUT --weights epoch=100-step=4127466.ckpt.state.pt --out look-sa-lut.onnx

The graph takes the film sample and the photo, both 512 x 512 sRGB in 0..1, and gives one global look: a 17^3 table
over the photo's display colours. Inside, it follows SA-LUT's own inference with three changes:
  * The photo goes in as Panasonic V-Log / V-Gamut. SA-LUT learnt to grade flat log footage; given a finished photo
    it grades it a second time (crushed blacks, too much saturation, the same orange whatever the sample).
  * Its 4D table (17^3 colours x 2 "context" bins, picked per pixel by a 512 px scene map) becomes one 3D table,
    with the bins mixed by the map's average. A per-pixel map upscaled to the photo leaves halos at edges.
  * The scene map's attention (65536 positions to 65536, a 16 GiB matrix at once) runs a block of rows at a time,
    and the adaptive pooling is written out, so the graph exports and runs on a CPU.
The table is then resampled over sRGB display values, so the editor needs no V-Log.
"""
import argparse, os, sys, types

import torch
import torch.nn as nn
import torch.nn.functional as F

SIZE = 512   # what the network sees
LUT = 17     # SA-LUT's table size; also the size of the table we hand out
CHUNK = 1024 # attention rows per block: 1024 x 65536 floats = 256 MiB

# Rec.709 -> V-Gamut (from the primaries; D65 both), then Panasonic's V-Log curve.
VGAMUT = [[0.585196, 0.322642, 0.092162], [0.078589, 0.819627, 0.101784], [0.022794, 0.114217, 0.862989]]


def to_vlog(srgb):
    lin = torch.where(srgb <= 0.04045, srgb / 12.92, ((srgb + 0.055) / 1.055) ** 2.4)
    m = torch.tensor(VGAMUT, dtype=srgb.dtype)
    lin = torch.einsum("ij,...jhw->...ihw", m, lin).clamp(min=0)
    return torch.where(lin < 0.01, 5.6 * lin + 0.125, 0.241514 * torch.log10(lin + 0.00873) + 0.598206)


def load_sa_lut(repo, weights, vgg):
    """SA-LUT's model, without its CUDA extensions (only its training-time branches use them)."""
    for name in ("quadrilinear4d", "trilinear", "pillow_lut"):
        m = types.ModuleType(name)
        m.load_cube_file = lambda *a, **k: None
        sys.modules[name] = m
    sys.path.insert(0, repo)
    import core.module.model as M

    M.read_3dlut_from_file = lambda *_: torch.zeros(3, 2, 2, 2)  # feeds a branch whose result is unused
    load = torch.load

    def safe(path, *a, **k):
        if isinstance(path, str) and path.endswith("vgg_normalised.pth"):
            path = vgg
        k["weights_only"] = True  # never unpickle code from a download
        return load(path, *a, **k)

    torch.load = safe
    try:
        model = M.VLog2StyleNet4D(dim=LUT, num_basis=64)
        state = torch.load(weights, map_location="cpu")
    finally:
        torch.load = load
    ours = {k[len("vlog2stylenet."):]: v for k, v in state.items() if k.startswith("vlog2stylenet.")}
    if not ours:
        # Most likely the VGG encoder given as --weights: its keys are a plain layer list ("0.weight", "2.bias", ...).
        vgg_like = state and all(k.split(".")[0].isdigit() for k in state)
        hint = (" It looks like the VGG encoder (vgg_normalised.pth): that one goes with --vgg, or stays in the repo's"
                " ckpts/ folder." if vgg_like else "")
        raise SystemExit(f"{weights} is not SA-LUT's trained checkpoint: none of its weights belong to the model.{hint}"
                         " For --weights, download epoch=100-step=4127466.ckpt.state.pt (208 MB) from"
                         " huggingface.co/zrgong/SA-LUT.")
    missing, unexpected = model.load_state_dict(ours, strict=False)
    if [k for k in missing if not k.startswith("tvmn.")] or unexpected:
        raise SystemExit(f"weights don't fit the model: missing {missing}, unexpected {unexpected}")
    return M, model.eval()


def pool3(x):
    """AdaptiveAvgPool2d(3), written out: bin i covers [floor(i*n/3), ceil((i+1)*n/3))."""
    h, w = x.shape[-2:]
    rows = []
    for i in range(3):
        y0, y1 = (i * h) // 3, -(-(i + 1) * h // 3)
        rows.append(torch.cat([x[..., y0:y1, (j * w) // 3:-(-(j + 1) * w // 3)].mean(dim=(-2, -1), keepdim=True) for j in range(3)], -1))
    return torch.cat(rows, -2)


def resample_indices():
    """For each node of the sRGB table (b, g, r order), the 8 corners in the V-Log table and their weights."""
    s = torch.linspace(0, 1, LUT)
    b, g, r = torch.meshgrid(s, s, s, indexing="ij")
    v = to_vlog(torch.stack([r, g, b]).reshape(3, -1, 1))[:, :, 0]  # [3, N]: V-Log of each node, r g b
    f = v.clamp(0, 1) * (LUT - 1)
    i0 = f.floor().clamp(max=LUT - 2).long()
    d = f - i0
    idx, wts = [], []
    for dr in (0, 1):
        for dg in (0, 1):
            for db in (0, 1):
                idx.append((i0[2] + db) * LUT * LUT + (i0[1] + dg) * LUT + (i0[0] + dr))
                wts.append((d[0] if dr else 1 - d[0]) * (d[1] if dg else 1 - d[1]) * (d[2] if db else 1 - d[2]))
    return torch.stack(idx), torch.stack(wts)  # [8, N]


class GlobalLook(nn.Module):
    def __init__(self, M, model):
        super().__init__()
        self.adain = M.adaptive_instance_normalization
        self.m = model
        idx, wts = resample_indices()
        self.register_buffer("idx", idx)
        self.register_buffer("wts", wts)

    def context(self, content, style):
        """CrossAttentionContextGenerator.forward at 512 px, attention in blocks of rows."""
        c = self.m.context_extractor
        fc, fs = c.content_encoder(content), c.style_encoder(style)
        q, k, v = c.proj_query(fc), c.proj_key(fs), c.proj_value(fs)
        _, ch, h, w = q.shape
        q = q.reshape(ch, h * w).t()
        k = k.reshape(ch, h * w)
        v = v.reshape(ch, h * w).t()
        scale = c.attn_temperature / (ch ** 0.5)
        out = torch.cat([torch.softmax(q[i:i + CHUNK] @ k * scale, -1) @ v for i in range(0, h * w, CHUNK)], 0)
        agg = c.channel_attention(out.t().reshape(1, ch, h, w))
        agg_full, fc_full = c.upsample(agg), c.upsample(fc)
        mod = c.modulation_conv(torch.cat([fc_full, agg_full], 1))
        return c.out_conv(c.fixed_conv(fc_full) * mod + fc_full).clamp(0, 1)

    def forward(self, style, photo):
        """style, photo: [1, 3, 512, 512] sRGB 0..1. Returns the table [3, 17, 17, 17] (output r g b; index b, g, r
        of the input) over sRGB display values, and the scene map's average (which mixes SA-LUT's two bins)."""
        content = to_vlog(photo)
        sf = self.m.encoder.encode_with_intermediate(style)
        cf = self.m.encoder.encode_with_intermediate(content)
        blocks = [self.m.SB2, self.m.SB3, self.m.SB4, self.m.SB5]
        feats = [pool3(sb(self.adain(c, s))) for c, s, sb in zip(cf, sf, blocks)]
        weight = torch.softmax(self.m.classifier(torch.cat(feats, 1))[:, :, 0, 0], 1)  # [1, 64]
        lut4 = (weight @ self.m.CLUTs.LUTs.reshape(64, -1)).reshape(3, 2, LUT, LUT, LUT) + self.m.id_lut
        lut4 = lut4.clamp(0, 1)
        mix = self.context(content, style).mean()
        lut3 = (lut4[:, 0] * (1 - mix) + lut4[:, 1] * mix).reshape(3, -1)  # [3, 17^3] over V-Log
        out = (lut3[:, self.idx] * self.wts).sum(1)  # [3, 17^3] over sRGB
        return out.reshape(3, LUT, LUT, LUT).clamp(0, 1), mix


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--repo", required=True, help="SA-LUT's code: the SA-LUT folder inside the clone")
    ap.add_argument("--weights", required=True, help="epoch=100-step=4127466.ckpt.state.pt from huggingface.co/zrgong/SA-LUT")
    ap.add_argument("--vgg", help="vgg_normalised.pth (default: ckpts/ in the repo; it is a Git LFS file)")
    ap.add_argument("--out", default="look-sa-lut.onnx")
    a = ap.parse_args()
    vgg = a.vgg or os.path.join(a.repo, "ckpts", "vgg_normalised.pth")
    if os.path.getsize(vgg) < 1_000_000:
        raise SystemExit(f"{vgg} is a Git LFS pointer, not the file: fetch it with git lfs pull, or pass --vgg")
    M, model = load_sa_lut(os.path.abspath(a.repo), a.weights, vgg)
    look = GlobalLook(M, model).eval()
    style, photo = torch.rand(1, 3, SIZE, SIZE), torch.rand(1, 3, SIZE, SIZE)
    with torch.no_grad():
        torch.onnx.export(look, (style, photo), a.out, input_names=["style", "photo"], output_names=["lut", "mix"],
                          opset_version=17, dynamo=False)
    print(f"wrote {a.out} ({os.path.getsize(a.out) / 1e6:.1f} MB)")


if __name__ == "__main__":
    main()
