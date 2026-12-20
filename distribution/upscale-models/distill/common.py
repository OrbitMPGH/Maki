import math
import os
from pathlib import Path
import numpy as np
import torch
import torch.nn as nn
from PIL import Image

REPO = Path(__file__).resolve().parents[3]


def _main_checkout(repo: Path) -> Path:
    git = repo / ".git"
    if git.is_file():
        return Path(git.read_text().split(":", 1)[1].strip()).resolve().parents[2]
    return repo


MAIN = _main_checkout(REPO)
WORK = Path(os.environ.get("MAKI_DISTILL_WORK", "X:/MakiModel"))
TEACHER_PTH = WORK / "teacher" / "realesr-animevideov3.pth"
MARGIN = 20


class Compact(nn.Module):
    def __init__(self, channels: int | list[int], convs: int, scale: int, act: str = "prelu"):
        super().__init__()
        self.scale = scale
        widths = [channels] * (convs + 1) if isinstance(channels, int) else list(channels)
        assert len(widths) == convs + 1, (widths, convs)
        self.widths = widths
        mk_act = (lambda c: nn.PReLU(c)) if act == "prelu" else (lambda _: nn.LeakyReLU(0.1, inplace=True))
        layers: list[nn.Module] = [nn.Conv2d(3, widths[0], 3, 1, 1), mk_act(widths[0])]
        for i in range(convs):
            layers += [nn.Conv2d(widths[i], widths[i + 1], 3, 1, 1), mk_act(widths[i + 1])]
        layers += [nn.Conv2d(widths[convs], 3 * scale * scale, 3, 1, 1), nn.PixelShuffle(scale)]
        self.body = nn.ModuleList(layers)

    def forward_features(self, x):
        out = x
        for i, layer in enumerate(self.body):
            if i == len(self.body) - 2:
                feats = out
            out = layer(out)
        return out + nn.functional.interpolate(x, scale_factor=self.scale, mode="nearest"), feats

    def forward(self, x):
        return self.forward_features(x)[0]


def collapse(model: Compact) -> Compact:
    return model


def load_student(model: Compact, state: dict) -> None:
    model.load_state_dict(state)


def load_teacher(device) -> Compact:
    state = torch.load(TEACHER_PTH, map_location="cpu", weights_only=True)
    state = state.get("params", state)
    convs = sum(1 for k in state if k.endswith(".weight") and state[k].dim() == 4)
    model = Compact(64, convs - 2, 4, "prelu")
    model.load_state_dict(state)
    return model.eval().to(device)


def _widths(channels: str, convs: int) -> int | list[int]:
    if "_" not in channels:
        return int(channels)
    wide, count, rest = (int(v) for v in channels.split("_"))
    return [wide] * count + [rest] * (convs + 1 - count)


def _parse(spec: str) -> tuple[int | list[int], int]:
    channels, rest = spec[1:].split("n")
    convs = int(rest.rstrip("ed"))
    return _widths(channels, convs), convs


def plain_spec(spec: str) -> str:
    return spec[:-1] if spec.endswith("e") else spec


def student(spec: str) -> Compact:
    channels, convs = _parse(spec)
    return Compact(channels, convs, 2, "leaky")


def reach(spec: str) -> int:
    return _parse(spec)[1] + 2


def margin(spec: str) -> int:
    return max(MARGIN, reach(spec) + 3)


def split_name(name: str) -> tuple[str, str]:
    parts = name.split("-")
    return parts[0], "-".join(parts[1:])


def to_byte(x: torch.Tensor) -> torch.Tensor:
    return (x.clamp(0, 1) * 255 + 0.5).floor().to(torch.uint8)


def halve(rgb4x: np.ndarray) -> np.ndarray:
    h, w = rgb4x.shape[:2]
    return np.asarray(Image.fromarray(rgb4x).resize((w // 2, h // 2), Image.LANCZOS))


def luma(x: torch.Tensor) -> torch.Tensor:
    return 0.299 * x[:, 0] + 0.587 * x[:, 1] + 0.114 * x[:, 2]


def gpu(array: np.ndarray, device) -> torch.Tensor:
    return torch.from_numpy(np.ascontiguousarray(array)).to(device).permute(0, 3, 1, 2).contiguous()


def psnr_y(pred: torch.Tensor, target: torch.Tensor) -> float:
    a, b = (luma(pred.clamp(0, 1)) * 255).round(), luma(target) * 255
    return 10 * math.log10(255 ** 2 / max(((a - b) ** 2).mean().item(), 1e-10))


def teacher_2x(teacher: Compact, lr: torch.Tensor) -> np.ndarray:
    with torch.no_grad():
        x = lr.permute(2, 0, 1)[None].float() / 255
        y = to_byte(teacher(x))[0].permute(1, 2, 0).cpu().numpy()
    return halve(y)


def _reflect(page: np.ndarray, y0: int, y1: int, x0: int, x1: int) -> np.ndarray:
    h, w = page.shape[:2]
    def idx(a, b, n):
        i = np.mod(np.arange(a, b), 2 * (n - 1))
        return np.where(i < n, i, 2 * (n - 1) - i)
    return page[idx(y0, y1, h)][:, idx(x0, x1, w)]


def tiled(run, page: np.ndarray, scale: int, tile: int, pad: int) -> np.ndarray:
    h, w = page.shape[:2]
    out = np.zeros((h * scale, w * scale, 3), np.uint8)
    for y in range(0, h, tile):
        for x in range(0, w, tile):
            th, tw = min(tile, h - y), min(tile, w - x)
            res = run(_reflect(page, y - pad, y + tile + pad, x - pad, x + tile + pad))
            out[y * scale:(y + th) * scale, x * scale:(x + tw) * scale] = res[pad * scale:(pad + th) * scale, pad * scale:(pad + tw) * scale]
    return out


def torch_runner(model, device, dtype):
    def run(context):
        with torch.no_grad(), torch.autocast("cuda", dtype=dtype, enabled=dtype != torch.float32):
            x = torch.from_numpy(np.ascontiguousarray(context)).to(device).permute(2, 0, 1)[None].float() / 255
            return to_byte(model(x).float())[0].permute(1, 2, 0).cpu().numpy()
    return run
