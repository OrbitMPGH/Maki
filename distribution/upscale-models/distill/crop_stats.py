import sys
import numpy as np
import torch
import torch.nn.functional as F
from sets import DATA, open_set

FILL = 0.5

def _pool(x: torch.Tensor, size: int, kind: str) -> torch.Tensor:
    r = size // 2
    p = F.pad(x[None, None], (r, r, r, r), mode="reflect")
    if kind == "max":
        return F.max_pool2d(p, size, 1)[0, 0]
    if kind == "min":
        return -F.max_pool2d(-p, size, 1)[0, 0]
    return F.avg_pool2d(p, size, 1)[0, 0]

def _sobel(t: torch.Tensor) -> torch.Tensor:
    kx = torch.tensor([[-1, 0, 1], [-2, 0, 2], [-1, 0, 1]], dtype=t.dtype, device=t.device)
    x = F.pad(t[None, None], (1, 1, 1, 1), mode="reflect")
    return (F.conv2d(x, kx[None, None])[0, 0].square() + F.conv2d(x, kx.T[None, None])[0, 0].square()).sqrt()

def flat_mask(t: torch.Tensor, s: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor]:
    mean = _pool(t, 15, "avg")
    flat = (_pool(t, 15, "max") - _pool(t, 15, "min") <= 10) & (mean > 10) & (mean < 245)
    flat = _pool(flat.float(), 9, "min") > 0.5
    return flat, flat & (_pool((s - t).abs(), 15, "avg") >= 0.75)

def fill_mask(t: torch.Tensor) -> torch.Tensor:
    mean = _pool(t, 15, "avg")
    return (mean > 10) & (mean < 245) & ~(_pool((_sobel(t) > 64).float(), 11, "max") > 0.5)
def compute(name: str) -> np.ndarray:
    device = torch.device("cuda")
    weights = torch.tensor([0.299, 0.587, 0.114], device=device)
    lr, hr = open_set(name)
    rows = []
    for i in range(0, len(lr), 128):
        x = torch.from_numpy(np.ascontiguousarray(lr[i:i + 128])).to(device).float() @ weights
        y = torch.from_numpy(np.ascontiguousarray(hr[i:i + 128])).to(device).float() @ weights
        for a, b in zip(x, y): rows.append((a.std().item(), a.mean().item(), flat_mask(b, b)[0].float().mean().item(), fill_mask(b).float().mean().item()))
    stats = np.array(rows, np.float32)
    np.save(DATA / f"{name}_stats.npy", stats)
    return stats
def source_of(name: str) -> str: return "train" if name == "served_train" else "val" if name == "served_val" else name.replace("_served_", "_")
def stats(name: str, rows: int) -> np.ndarray:
    path = DATA / f"{name}_stats.npy"
    if not path.exists(): path = DATA / f"{source_of(name)}_stats.npy"
    table = np.load(path)
    return table[np.arange(rows) % len(table)]
def is_fill(table: np.ndarray) -> np.ndarray: return table[:, 3] >= FILL
def grey_flags(name: str, rows: int) -> np.ndarray:
    source = source_of(name) if not (DATA / f"{name}_lr.npy").exists() or "_served" in name or name.startswith("served") else name
    path = DATA / f"{source}_grey.npy"
    if not path.exists():
        lr, _ = open_set(source)
        flags = []
        for i in range(0, len(lr), 512):
            x = np.ascontiguousarray(lr[i:i + 512]).astype(np.int16)
            spread = x.max(axis=3) - x.min(axis=3)
            flags.append(((spread > 16).mean(axis=(1, 2)) <= 1 / 2000) & (spread.mean(axis=(1, 2)) <= 6))
        np.save(path, np.concatenate(flags))
    table = np.load(path)
    return table[np.arange(rows) % len(table)]
def view_rows(name: str, rows: int, view: str) -> np.ndarray:
    if view in ("grey", "colour"):
        grey = grey_flags(name, rows)
        return grey if view == "grey" else ~grey
    fill = is_fill(stats(name, rows))
    return fill if view == "fill" else ~fill
if __name__ == "__main__":
    for set_name in sys.argv[1:]:
        s = compute(set_name)
        print(f"{set_name}: {len(s)} crops, {is_fill(s).sum()} mostly fill", flush=True)
