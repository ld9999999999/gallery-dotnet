# Film look model (SA-LUT)

`export_sa_lut.py` builds `look-sa-lut.onnx`, the model behind the photo editor's **Learned look (SA-LUT)**. Gallery
doesn't download it. Without it, the editor offers the statistical film look only (see
[docs/raw-editor.md](../../docs/raw-editor.md#film-look)).

SA-LUT is by Zerui Gong, Zhonghua Wu, Qingyi Tao, Qinyue Li and Chen Change Loy
([github.com/Ry3nG/SA-LUT](https://github.com/Ry3nG/SA-LUT), ICCV 2025). Its code and weights are under the **S-Lab
License 1.0: non-commercial use only**. The ONNX file made here is derived from those weights and comes under the same
licence.

## Build it

Needs Python 3 with PyTorch (CPU is enough; SA-LUT's CUDA extensions are not needed), `onnx` and `onnxscript`, and
about 1 GB of disk space.

1. Get SA-LUT's code:

   ```bash
   git clone https://github.com/Ry3nG/SA-LUT.git
   ```

   Its VGG encoder weights, `SA-LUT/ckpts/vgg_normalised.pth` (80 MB), are a Git LFS file: run `git lfs pull` in the
   clone, or download the file from
   `https://media.githubusercontent.com/media/Ry3nG/SA-LUT/main/SA-LUT/ckpts/vgg_normalised.pth` and pass it with
   `--vgg`. The script stops with a message if it finds only the LFS pointer.

2. Download the trained weights, `epoch=100-step=4127466.ckpt.state.pt` (208 MB), from
   [huggingface.co/zrgong/SA-LUT](https://huggingface.co/zrgong/SA-LUT).

3. Export. `--repo` is the folder that holds `core/` (in the clone, `SA-LUT/SA-LUT`):

   ```bash
   python -I export_sa_lut.py --repo SA-LUT/SA-LUT --weights "epoch=100-step=4127466.ckpt.state.pt" --out look-sa-lut.onnx
   ```

   `--weights` is the checkpoint from step 2, not `vgg_normalised.pth`: that one goes with `--vgg` when it isn't in
   the clone's `ckpts/` folder. The weights are loaded with `weights_only=True`, so no code in them is run. The result
   is about 68 MB.

4. Put it where Gallery looks, `{DataDir}/models/looks/` (by default `~/.gallery/models/looks/`):

   ```bash
   mkdir -p ~/.gallery/models/looks && cp look-sa-lut.onnx ~/.gallery/models/looks/
   ```

   The web server and the desktop app see it the next time a sample is chosen; no restart is needed.

To test it, run the test suite with `GALLERY_LOOK_MODEL` set to the file:

```bash
GALLERY_LOOK_MODEL=$HOME/.gallery/models/looks/look-sa-lut.onnx dotnet test tests/Gallery.Tests --filter FilmLook
```

## What the export changes

The graph takes the sample and the photo, both squeezed to 512 × 512 sRGB in 0..1, and gives one 17³ table over the
photo's display colours (`lut`, [3, 17, 17, 17]: output red, green, blue; indexed blue, green, red), plus the scene
map's average (`mix`). Inside, it is SA-LUT's own inference with three changes:

- **The photo goes in as Panasonic V-Log / V-Gamut.** SA-LUT learnt to grade flat log footage. Given a finished photo,
  it grades it a second time: crushed blacks, too much colour, and much the same orange whatever the sample. Converted
  to V-Log first (sRGB to linear, the Rec.709 to V-Gamut matrix, then the V-Log curve), the results follow the sample.
- **One global table instead of a per-pixel one.** SA-LUT's table has two "context" bins, and a 512 px scene map picks
  between them for each pixel. Scaled up to the photo, that map leaves halos along edges. The bins are mixed by the
  map's average instead. The table is then resampled over sRGB display values, so the editor needs no V-Log.
- **It runs on a CPU.** The scene map's attention relates 65536 positions to 65536, a 16 GiB matrix at once; it runs
  1024 rows at a time. The adaptive pooling is written out, since ONNX's pooling needs sizes that divide evenly. SA-LUT's
  CUDA extensions are only used by its training branches and are stubbed.

A run takes about 4 s on an M-series Mac's CPU, with about 1.7 GB of memory at its peak.

## Known weaknesses

- Some samples give a poor table. One of the test samples (a sky with an orange cast) turned a blue sky orange. Lower
  the editor's Level, or use the statistical match.
- The table is made for the photo being edited. A recipe applies the same table to other photos, where it may suit
  less well than on the photo it was made for.
