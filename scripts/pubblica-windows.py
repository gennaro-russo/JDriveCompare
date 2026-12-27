#!/usr/bin/env python3
"""Uso: scripts/pubblica-windows.py <cartella pubblicata, con rclone.exe> "note di rilascio"
Scrive docs/update/latest-windows.json e docs/update/win/<sha256>.gz (solo i file della versione)."""
import gzip, hashlib, json, pathlib, re, sys
root = pathlib.Path(__file__).resolve().parent.parent
src = pathlib.Path(sys.argv[1]); notes = sys.argv[2] if len(sys.argv) > 2 else ""
proj = (root / "src/JDriveCompare.Windows/JDriveCompare.Windows.csproj").read_text()
ver, build = re.search(r"<AssemblyVersion>(\d+\.\d+\.\d+)\.(\d+)<", proj).groups()
for need in ("JDriveCompare.exe", "rclone.exe", "Microsoft.Windows.SDK.NET.dll", "MediaDevices.dll"):
    if not (src / need).exists(): sys.exit(f"Manca {need} in {src}")
out = root / "docs/update"; blobs = out / "win"; blobs.mkdir(parents=True, exist_ok=True)
mf = out / "latest-windows.json"
if mf.exists() and json.loads(mf.read_text())["build"] >= int(build): sys.exit("Aumenta il numero di build prima di pubblicare")
files, keep = [], set()
for p in sorted(x for x in src.rglob("*") if x.is_file() and x.suffix != ".pdb"):
    d = p.read_bytes(); h = hashlib.sha256(d).hexdigest(); b = blobs / f"{h}.gz"; keep.add(b.name)
    if not b.exists(): b.write_bytes(gzip.compress(d, 9, mtime=0))
    if b.stat().st_size > 95 * 2**20: sys.exit(f"{p.name}: troppo grande per GitHub")
    files.append({"path": p.relative_to(src).as_posix(), "sha256": h, "size": len(d)})
for b in blobs.glob("*.gz"):
    if b.name not in keep: b.unlink()
mf.write_text(json.dumps({"version": ver, "build": int(build), "notes": notes, "files": files}, ensure_ascii=False, indent=1))
print(f"Windows {ver} (build {build}): {len(files)} file, {sum(b.stat().st_size for b in blobs.glob('*.gz'))/2**20:.0f} MB")
