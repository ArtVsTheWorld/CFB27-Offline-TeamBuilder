"""Apply the existing TeamBuilder recipes to FMM's resolved menu archives."""
from pathlib import Path
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from auto_launch import CAREER, HUB, SETUP, NORMAL, ROOT
from auto_launch import augment_career, augment_hub, load, digest


def main():
    for asset in (HUB, CAREER, SETUP):
        source = ROOT / "Inputs/Winner" / asset
        if not source.exists():
            continue
        original = source.read_bytes()
        if not original.startswith(b"BGFA"):
            raise ValueError(f"Unsupported archive for {asset}")
        movie = load(source)
        patched, message = (augment_hub(original, movie) if asset == HUB
                            else augment_career(asset, original, movie))
        target = ROOT / "Output" / asset
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(patched)
        print(f"{asset} | {message} | {digest(original)} -> {digest(patched)}", flush=True)


if __name__ == "__main__":
    main()
