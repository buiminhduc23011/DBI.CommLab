"""Regenerate the checked-in multi-size DBI icon from the verified project artwork (Python + Pillow)."""
import hashlib
from pathlib import Path
from PIL import Image

root = Path(__file__).resolve().parents[1]
source = root / 'app-shell/assets/icon.png'
expected = 'ffa8513b87792b36c6aeccf7f2211e0e2f4dc6ab1a8da154ce7f667e558c7e36'
if hashlib.sha256(source.read_bytes()).hexdigest() != expected:
    raise ValueError('Review the new DBI artwork before recreating the icon.')
target = root / 'desktop/DBI.CommLab/Assets/DBI.ico'
target.parent.mkdir(exist_ok=True)
with Image.open(source) as artwork:
    edges = artwork.getbbox()
    if edges != (49, 49, 451, 451):
        raise ValueError('Unexpected artwork bounds')
    artwork.crop(edges).save(target, format='ICO', sizes=[
        (n, n) for n in (16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
    ])
print(hashlib.sha256(target.read_bytes()).hexdigest(), target.name)
