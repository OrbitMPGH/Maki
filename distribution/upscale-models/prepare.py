#!/usr/bin/env python3
"""
Builds the upscale model release folder for Maki's server-side Page Enhance.

Requirements (Python 3, nothing else): torch, onnx, onnxruntime, numpy.
    python -c "import torch, onnx, onnxruntime, numpy"

What it does:
  1. Downloads the two upstream files into --work and checks their sha256 against the pinned
     values below. A mismatch stops the run before anything is built.
  2. Extracts SPAN-S from the MangaJaNai zip and names it span-s-2x.onnx.
  3. Rebuilds SRVGGNetCompact, loads realesr-animevideov3.pth with weights_only=True, exports
     realesrgan-av3-4x.onnx (opset 17, fp32, dynamic H and W) and compares ONNX Runtime with
     PyTorch on a 128x128 random tile (max abs difference must stay under 1e-3).
  4. With --maki, copies Maki's own model in as maki-2x.onnx and checks it runs as a 2x float32
     model with an input named "input". The release holds the first Maki 2x (distill/export_onnx.py),
     uncropped, for older versions that download it. The bundled file is a different model, built by
     crop_maki_2x.py from the distill branch's fr4-w5-c export, not from this release file.
  5. Extracts waifu2x ArtScan N2 (Swin-UNet, art_scan noise2 2x) from nunif's ONNX zip (about 700 MB,
     kept in --work), records its own 8 px crop as maki.context_crop, names it waifu2x-artscan-n2-2x.onnx
     and checks a 280x280 tile comes back 528x528 with a flat grey kept exact. Maki runs it on the GPU only.
  6. Writes manifest.json (sha256 and size of each file) and LICENSES.txt into --out.

Upload the result with distribution/publish-upscale-models.ps1.

Usage:
    python distribution/upscale-models/prepare.py --work <download folder> --out <output folder>         --maki <path to student-maki-hyb-2x.onnx>
"""

import argparse
import hashlib
import json
import shutil
import sys
import urllib.request
import zipfile
from pathlib import Path

import numpy as np
import onnxruntime as ort
import torch
import torch.nn as nn

HERE = Path(__file__).resolve().parent

SPAN_ZIP = {
    "name": "IllustrationJaNai_V3denoise_onnx.zip",
    "url": "https://github.com/the-database/MangaJaNai/releases/download/3.0.0/IllustrationJaNai_V3denoise_onnx.zip",
    "sha256": "86d393d5c55a7ac0df986cd42e79a0351ecf89b370752f79d4fd0a9cf3f2aa58",
}
SPAN_MEMBER = {
    "name": "2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16_1x3xHxW_dyn-HW_strong_fp16_op23.onnx",
    "sha256": "cd0344ebae36281206827954b730e0f944ce961dbbe059a41a083014f3e7c03a",
}
WAIFU2X_ZIP = {
    "name": "waifu2x_onnx_models_20250502.zip",
    "url": "https://github.com/nagadomi/nunif/releases/download/0.0.0/waifu2x_onnx_models_20250502.zip",
    "sha256": "4d531e299884f8895df82947939f85c5ff6fca15236b9b72f1aa8ea476132e08",
}
WAIFU2X_MEMBER = {
    "name": "onnx_models/swin_unet/art_scan/noise2_scale2x.onnx",
    "sha256": "16bc23b871c459a506e1335a4595a841f7a4bd562a26fbab85d3371491035fa2",
}
# The Swin-UNet's output is cut by 8 px a side of its input; Maki reads that from the file.
WAIFU2X_CROP = 8
REALESRGAN = {
    "name": "realesr-animevideov3.pth",
    "url": "https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesr-animevideov3.pth",
    "sha256": "b8a8376811077954d82ca3fcf476f1ac3da3e8a68a4f4d71363008000a18b75d",
}

MODELS = [
    {
        "id": "span-s",
        "file": "span-s-2x.onnx",
        "license": "CC BY-NC 4.0",
        "author": "the-database (IllustrationJaNai V3)",
        "source": "https://github.com/the-database/MangaJaNai/releases/tag/3.0.0",
    },
    {
        "id": "realesrgan-av3",
        "file": "realesrgan-av3-4x.onnx",
        "license": "BSD-3-Clause",
        "author": "Xintao Wang et al. (Real-ESRGAN animevideov3)",
        "source": "https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0",
    },
    {
        "id": "waifu2x-artscan-n2",
        "file": "waifu2x-artscan-n2-2x.onnx",
        "license": "MIT",
        "author": "nagadomi (waifu2x, nunif)",
        "source": "https://github.com/nagadomi/nunif",
    },
    {
        "id": "maki-2x",
        "file": "maki-2x.onnx",
        "license": "GPL-3.0",
        "author": "Maki",
        "source": "https://github.com/OrbitMPGH/Maki/tree/main/distribution/upscale-models/distill",
    },
]


def sha256_of(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def fail(message: str) -> None:
    print(f"error: {message}", file=sys.stderr)
    sys.exit(1)


def fetch(entry: dict, work: Path) -> Path:
    path = work / entry["name"]
    if not path.exists():
        print(f"downloading {entry['url']}")
        request = urllib.request.Request(entry["url"], headers={"User-Agent": "Maki-prepare-upscale-models"})
        with urllib.request.urlopen(request) as response, path.with_suffix(path.suffix + ".part").open("wb") as out:
            shutil.copyfileobj(response, out)
        path.with_suffix(path.suffix + ".part").replace(path)
    actual = sha256_of(path)
    if actual != entry["sha256"]:
        fail(f"{path.name}: sha256 {actual} does not match the pinned {entry['sha256']}")
    print(f"verified {path.name}")
    return path


class Compact(nn.Module):
    """SRVGGNetCompact: conv/PReLU stack, pixel shuffle, plus a nearest-upsampled copy of the input."""

    def __init__(self, num_conv: int, scale: int):
        super().__init__()
        self.scale = scale
        layers = [nn.Conv2d(3, 64, 3, 1, 1), nn.PReLU(64)]
        for _ in range(num_conv):
            layers += [nn.Conv2d(64, 64, 3, 1, 1), nn.PReLU(64)]
        layers += [nn.Conv2d(64, 3 * scale * scale, 3, 1, 1), nn.PixelShuffle(scale)]
        self.body = nn.ModuleList(layers)

    def forward(self, x):
        out = x
        for layer in self.body:
            out = layer(out)
        return out + nn.functional.interpolate(x, scale_factor=self.scale, mode="nearest")


def export_realesrgan(pth: Path, target: Path) -> float:
    state = torch.load(pth, map_location="cpu", weights_only=True)
    print("state dict top-level keys:", list(state.keys())[:4])
    state = state.get("params", state)
    convs = sum(1 for k in state if k.endswith(".weight") and state[k].dim() == 4)
    model = Compact(convs - 2, 4)
    model.load_state_dict(state)
    model.eval()
    print(f"rebuilt SRVGGNetCompact: {convs - 2} body convs, scale 4")

    sample = torch.rand(1, 3, 64, 64)
    torch.onnx.export(
        model,
        (sample,),
        str(target),
        input_names=["input"],
        output_names=["output"],
        dynamic_axes={"input": {2: "height", 3: "width"}, "output": {2: "out_height", 3: "out_width"}},
        opset_version=17,
        dynamo=False,
    )

    options = ort.SessionOptions()
    session = ort.InferenceSession(str(target), options, providers=["CPUExecutionProvider"])
    name = session.get_inputs()[0].name
    if name != "input":
        fail(f"exported input is named {name}, expected input")
    if session.get_inputs()[0].type != "tensor(float)":
        fail(f"exported input type is {session.get_inputs()[0].type}, expected tensor(float)")

    rng = np.random.default_rng(1234)
    tile = rng.random((1, 3, 128, 128), dtype=np.float32)
    with torch.no_grad():
        expected = model(torch.from_numpy(tile)).numpy()
    actual = session.run(None, {"input": tile})[0]
    if actual.shape != expected.shape:
        fail(f"ONNX output shape {actual.shape} differs from PyTorch {expected.shape}")
    diff = float(np.abs(actual - expected).max())
    print(f"ORT vs PyTorch on a 128x128 tile: max abs diff {diff:.3e}")
    if diff >= 1e-3:
        fail(f"max abs difference {diff} is not under 1e-3")
    return diff


def copy_maki(source: Path, target: Path) -> None:
    shutil.copyfile(source, target)
    session = ort.InferenceSession(str(target), ort.SessionOptions(), providers=["CPUExecutionProvider"])
    if "maki.context_crop" in session.get_modelmeta().custom_metadata_map:
        fail(f"{source.name} is the cropped bundled model; the release serves versions that need the uncropped one")
    first = session.get_inputs()[0]
    if first.name != "input" or first.type != "tensor(float)":
        fail(f"{source.name}: input is {first.name} {first.type}, expected input tensor(float)")
    tile = np.random.default_rng(1234).random((1, 3, 120, 120), dtype=np.float32)
    out = session.run(None, {"input": tile})[0]
    if out.shape != (1, 3, 240, 240):
        fail(f"{source.name}: a 120x120 tile came back {out.shape}, expected a 2x model")
    print("copied maki-2x.onnx")


def copy_waifu2x(zip_path: Path, target: Path) -> None:
    import onnx

    with zipfile.ZipFile(zip_path) as archive, archive.open(WAIFU2X_MEMBER["name"]) as src, target.open("wb") as dst:
        shutil.copyfileobj(src, dst)
    if sha256_of(target) != WAIFU2X_MEMBER["sha256"]:
        fail(f"extracted ArtScan N2 sha256 {sha256_of(target)} does not match the pinned {WAIFU2X_MEMBER['sha256']}")
    model = onnx.load(str(target))
    if any(p.key == "maki.context_crop" for p in model.metadata_props):
        fail("the upstream ArtScan N2 already carries maki.context_crop")
    onnx.helper.set_model_props(model, {"maki.context_crop": str(WAIFU2X_CROP)})
    onnx.save(model, str(target))

    session = ort.InferenceSession(str(target), ort.SessionOptions(), providers=["CPUExecutionProvider"])
    if session.get_modelmeta().custom_metadata_map.get("maki.context_crop") != str(WAIFU2X_CROP):
        fail("maki.context_crop did not survive the save")
    first = session.get_inputs()[0]
    if first.name != "x" or first.type != "tensor(float)":
        fail(f"ArtScan N2: input is {first.name} {first.type}, expected x tensor(float)")
    side = 280
    out = session.run(None, {"x": np.full((1, 3, side, side), 128 / 255, dtype=np.float32)})[0]
    if out.shape != (1, 3, 2 * (side - 2 * WAIFU2X_CROP), 2 * (side - 2 * WAIFU2X_CROP)):
        fail(f"ArtScan N2: a {side}x{side} tile came back {out.shape}")
    levels = np.rint(np.clip(out, 0, 1) * 255)
    if levels.min() != 128 or levels.max() != 128:
        fail(f"ArtScan N2: a flat 128 tile came back {levels.min()} to {levels.max()}")
    print("extracted waifu2x-artscan-n2-2x.onnx")


def licenses_text() -> str:
    def read(name: str) -> str:
        return (HERE / "licenses" / name).read_text(encoding="utf-8").strip()

    sections = [
        "Maki upscale models: licences and attribution",
        "=" * 70,
        "These model files are separate from Maki's code (GPL-3.0). Each keeps the licence of its\n"
        "own author, listed below. The SPAN-S file is licensed for non-commercial use only, and\n"
        "that term binds anyone who receives the file.",
        "",
        "1. span-s-2x.onnx",
        "   IllustrationJaNai V3 denoise, SPAN-S 2x, by the-database (MangaJaNai).",
        "   Source: https://github.com/the-database/MangaJaNai/releases/tag/3.0.0",
        "   Licence: Creative Commons Attribution-NonCommercial 4.0 International (full text below).",
        "",
        "2. realesrgan-av3-4x.onnx",
        "   Real-ESRGAN realesr-animevideov3 (SRVGGNetCompact, 4x), by Xintao Wang et al.",
        "   Converted to ONNX (opset 17, fp32, dynamic height and width) without changing the weights.",
        "   Source: https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0",
        "   Licence: BSD 3-Clause (full text below).",
        "",
        "3. maki-2x.onnx",
        "   Maki's own 2x model, trained to reproduce Real-ESRGAN animevideov3's output on manga pages.",
        "   It contains none of Real-ESRGAN's weights. Training code: distribution/upscale-models/distill.",
        "   Licence: GPL-3.0, the same as Maki's code.",
        "",
        "4. waifu2x-artscan-n2-2x.onnx",
        "   waifu2x Swin-UNet art_scan noise2 2x, by nagadomi (nunif), from waifu2x_onnx_models_20250502.zip.",
        "   The weights are unchanged; Maki adds one metadata entry (maki.context_crop = 8).",
        "   Source: https://github.com/nagadomi/nunif",
        "   Licence: MIT (full text below). The maintainer confirmed that MIT covers the released weights and",
        "   ONNX files: https://github.com/nagadomi/waifu2x/issues/478",
        "",
        "-" * 70,
        "waifu2x / nunif: MIT",
        "-" * 70,
        read("MIT-nunif.txt"),
        "",
        "-" * 70,
        "Real-ESRGAN: BSD 3-Clause",
        "-" * 70,
        read("BSD-3-Clause-Real-ESRGAN.txt"),
        "",
        "-" * 70,
        "SPAN-S (IllustrationJaNai V3): Creative Commons Attribution-NonCommercial 4.0 International",
        "-" * 70,
        read("CC-BY-NC-4.0.txt"),
        "",
    ]
    return "\n".join(sections)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--work", required=True, type=Path, help="folder for the upstream downloads")
    parser.add_argument("--out", required=True, type=Path, help="folder that receives the release files")
    parser.add_argument("--maki", type=Path, help="Maki's own exported model; left out of the release when absent")
    args = parser.parse_args()

    work: Path = args.work
    out: Path = args.out
    work.mkdir(parents=True, exist_ok=True)
    out.mkdir(parents=True, exist_ok=True)

    zip_path = fetch(SPAN_ZIP, work)
    pth_path = fetch(REALESRGAN, work)
    waifu2x_zip = fetch(WAIFU2X_ZIP, work)

    span_out = out / "span-s-2x.onnx"
    with zipfile.ZipFile(zip_path) as archive:
        members = [n for n in archive.namelist() if n.endswith(SPAN_MEMBER["name"])]
        if len(members) != 1:
            fail(f"expected one {SPAN_MEMBER['name']} in the zip, found {len(members)}")
        with archive.open(members[0]) as src, span_out.open("wb") as dst:
            shutil.copyfileobj(src, dst)
    if sha256_of(span_out) != SPAN_MEMBER["sha256"]:
        fail(f"extracted SPAN-S sha256 {sha256_of(span_out)} does not match the pinned {SPAN_MEMBER['sha256']}")
    print("extracted span-s-2x.onnx")

    export_realesrgan(pth_path, out / "realesrgan-av3-4x.onnx")
    copy_waifu2x(waifu2x_zip, out / "waifu2x-artscan-n2-2x.onnx")

    models = MODELS
    if args.maki:
        copy_maki(args.maki, out / "maki-2x.onnx")
    else:
        print("no --maki given: maki-2x is left out of the manifest")
        models = [m for m in MODELS if m["id"] != "maki-2x"]

    manifest = {"version": 1, "models": []}
    for model in models:
        file = out / model["file"]
        manifest["models"].append(
            {
                "id": model["id"],
                "file": model["file"],
                "sha256": sha256_of(file),
                "bytes": file.stat().st_size,
                "license": model["license"],
                "author": model["author"],
                "source": model["source"],
            }
        )
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    (out / "LICENSES.txt").write_text(licenses_text(), encoding="utf-8")

    for entry in manifest["models"]:
        print(f"{entry['file']}: {entry['bytes']} bytes, sha256 {entry['sha256']}")
    print(f"wrote manifest.json and LICENSES.txt to {out}")


if __name__ == "__main__":
    main()
