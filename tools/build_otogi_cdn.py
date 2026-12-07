#!/usr/bin/env python3
"""
build_otogi_cdn.py

Standalone stdlib-only deterministic CDN builder for Otogi Frontier R (`otogi-ko`),
modeled after `gctrans` and `lilyange-ko`.

Strict Zero-Game-Asset Policy:
- Refuses to build if any game binary/asset (.apk, .bundle, .assets, .unityweb, .so, .dll, .key, .raw)
  is present inside the repository.
- Never writes raw Japanese plaintext (`source_jp`) into runtime `translations/ko/scenarios/**/*.json`
  (scenarios are keyed by `source_sha256` + `order`).
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Tuple

REPO_ROOT = Path(__file__).resolve().parent.parent
FORBIDDEN_EXTENSIONS = {".unityweb", ".bundle", ".assetbundle", ".assets", ".apk", ".aab", ".so", ".dll", ".key", ".raw"}


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> Tuple[str, int]:
    h = hashlib.sha256()
    size = 0
    with path.open("rb") as f:
        while True:
            chunk = f.read(65536)
            if not chunk:
                break
            h.update(chunk)
            size += len(chunk)
    return h.hexdigest(), size


def write_json(path: Path, obj: Any, *, compact: bool = False) -> Tuple[str, int]:
    path.parent.mkdir(parents=True, exist_ok=True)
    if compact:
        text = json.dumps(obj, ensure_ascii=False, separators=(",", ":"))
    else:
        text = json.dumps(obj, ensure_ascii=False, indent=2) + "\n"
    raw = text.encode("utf-8")
    path.write_bytes(raw)
    return sha256_bytes(raw), len(raw)


def check_zero_game_assets(repo: Path) -> None:
    violations: List[str] = []
    skip_dirs = {".git", "bin", "obj", "__pycache__"}
    for p in repo.rglob("*"):
        if any(part in skip_dirs for part in p.parts):
            continue
        if p.is_file() and p.suffix.lower() in FORBIDDEN_EXTENSIONS:
            violations.append(str(p.relative_to(repo)))
    if violations:
        raise RuntimeError(
            "Zero-Game-Asset Policy violation! Remove forbidden files before building CDN:\n  - "
            + "\n  - ".join(violations[:20])
        )


def iter_authoring_entries(folder: Path) -> List[Tuple[Path, Dict[str, Any]]]:
    rows: List[Tuple[Path, Dict[str, Any]]] = []
    if not folder.exists():
        return rows
    for p in sorted(folder.rglob("*.json")):
        try:
            obj = json.loads(p.read_text(encoding="utf-8"))
        except Exception:
            continue
        if isinstance(obj, dict) and isinstance(obj.get("entries"), list):
            for e in obj["entries"]:
                if isinstance(e, dict):
                    rows.append((p, e))
    return rows


def build_cdn(repo: Path) -> Dict[str, Any]:
    check_zero_game_assets(repo)

    authoring_ko = repo / "authoring" / "ko"
    trans_ko = repo / "translations" / "ko"
    trans_ko.mkdir(parents=True, exist_ok=True)

    # 1) Compile UI + Code literals -> translations/ko/ui.json
    ui_dict: Dict[str, str] = {}
    ui_scoped: Dict[str, Dict[str, str]] = {}
    ui_total_extracted = 0
    ui_published = 0

    for _path, entry in iter_authoring_entries(authoring_ko / "ui"):
        ui_total_extracted += 1
        src = entry.get("source_jp") or ""
        ko = (entry.get("translation_ko") or "").strip()
        pub = entry.get("publication") or "untranslated"
        if pub == "publish" and src and ko:
            scope = entry.get("scope")
            if scope:
                ui_scoped.setdefault(scope, {})[src] = ko
            else:
                ui_dict[src] = ko
            ui_published += 1

    ui_dict_sorted = dict(sorted(ui_dict.items()))
    ui_scoped_sorted = {k: dict(sorted(v.items())) for k, v in sorted(ui_scoped.items())}

    # UI templates (patterns + compositions)
    patterns_path = authoring_ko / "ui" / "patterns.json"
    comp_path = authoring_ko / "ui" / "compositions.json"
    patterns = json.loads(patterns_path.read_text(encoding="utf-8")) if patterns_path.is_file() else []
    compositions = json.loads(comp_path.read_text(encoding="utf-8")) if comp_path.is_file() else []
    ui_templates = {
        "schema": 1,
        "patterns": patterns,
        "compositions": compositions,
    }

    # 2) Compile MasterData + Names -> translations/ko/master.json & names.json
    master_dict: Dict[str, str] = {}
    names_dict: Dict[str, str] = {}
    master_total_extracted = 0
    master_translatable = 0
    master_published = 0
    master_by_table: Dict[str, Dict[str, int]] = {}

    for path, entry in iter_authoring_entries(authoring_ko / "master"):
        master_total_extracted += 1
        rel_parts = path.relative_to(authoring_ko / "master").parts
        table = rel_parts[0].replace(".json", "")
        tstat = master_by_table.setdefault(table, {"extracted": 0, "translatable": 0, "published": 0})
        tstat["extracted"] += 1
        role = entry.get("field_role") or ""
        if role != "ruby":
            master_translatable += 1
            tstat["translatable"] += 1

        src = entry.get("source_jp") or ""
        ko = (entry.get("translation_ko") or "").strip()
        pub = entry.get("publication") or "untranslated"
        if pub == "publish" and src and ko:
            master_dict[src] = ko
            if role in ("monster_name", "spirit_name"):
                names_dict[src] = ko
            master_published += 1
            tstat["published"] += 1

    master_dict_sorted = dict(sorted(master_dict.items()))
    names_dict_sorted = dict(sorted(names_dict.items()))

    # 3) Compile Scenarios -> translations/ko/scenarios/<kind>/<id>.json (hash-keyed, zero JP plaintext)
    sc_out_root = trans_ko / "scenarios"
    sc_out_root.mkdir(parents=True, exist_ok=True)
    scenario_index: Dict[str, Dict[str, Any]] = {}
    scenario_scripts = 0
    scenario_lines_published = 0

    for kind in ("still", "adv", "kiss"):
        kind_dir = authoring_ko / "scenarios" / kind
        if not kind_dir.is_dir():
            continue
        for p in sorted(kind_dir.glob("*.json")):
            obj = json.loads(p.read_text(encoding="utf-8"))
            compiled_lines: Dict[str, Dict[str, Any]] = {}
            for st in obj.get("steps") or []:
                ko = (st.get("ko") or "").strip()
                if not ko:
                    continue
                sh = st.get("srcHash") or sha256_bytes((st.get("text") or "").encode("utf-8"))[:16]
                compiled_lines[str(st.get("order", len(compiled_lines) + 1))] = {
                    "src_hash": sh,
                    "ko": ko,
                    "name_ko": (st.get("nameKo") or "").strip(),
                }
            if not compiled_lines:
                continue
            rel_out = f"translations/ko/scenarios/{kind}/{p.stem}.json"
            h_sc, b_sc = write_json(
                repo / rel_out,
                {"schema": 1, "kind": kind, "id": p.stem, "lines": compiled_lines},
                compact=True,
            )
            scenario_index[f"{kind}/{p.stem}"] = {
                "path": rel_out,
                "sha256": h_sc,
                "bytes": b_sc,
                "lines": len(compiled_lines),
            }
            scenario_scripts += 1
            scenario_lines_published += len(compiled_lines)

    # 4) Images catalog -> translations/ko/images.json
    img_cat_path = authoring_ko / "images" / "catalog.json"
    img_cat = json.loads(img_cat_path.read_text(encoding="utf-8")) if img_cat_path.is_file() else {"schema": 1, "images": []}

    # Write runtime CDN JSONs
    ui_sha, ui_bytes = write_json(trans_ko / "ui.json", ui_dict_sorted)
    ui_sc_sha, ui_sc_bytes = write_json(trans_ko / "ui_scoped.json", ui_scoped_sorted)
    ui_tpl_sha, ui_tpl_bytes = write_json(trans_ko / "ui_templates.json", ui_templates)
    names_sha, names_bytes = write_json(trans_ko / "names.json", names_dict_sorted)
    master_sha, master_bytes = write_json(trans_ko / "master.json", master_dict_sorted)
    sc_idx_sha, sc_idx_bytes = write_json(trans_ko / "scenario_index.json", scenario_index)
    img_sha, img_bytes = write_json(trans_ko / "images.json", img_cat)

    # 5) Write authoring/manifest.json
    authoring_files = sorted(
        str(p.relative_to(repo)).replace("\\", "/")
        for p in authoring_ko.rglob("*.json")
    )
    authoring_manifest = {
        "schema": "otogi-authoring-v1",
        "game": "otogi-frontier-r",
        "generated_at": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "file_count": len(authoring_files),
        "totals": {
            "ui_and_code_extracted": ui_total_extracted,
            "ui_and_code_published": ui_published,
            "master_extracted": master_total_extracted,
            "master_translatable": master_translatable,
            "master_published": master_published,
            "scenario_scripts_published": scenario_scripts,
            "scenario_lines_published": scenario_lines_published,
        },
        "master_tables": dict(sorted(master_by_table.items())),
        "files": authoring_files,
    }
    auth_man_sha, _ = write_json(repo / "authoring" / "manifest.json", authoring_manifest)

    # 6) Font metadata
    font_rel = "fonts/NotoSansKR-Regular.ttf"
    font_path = repo / font_rel
    font_entry = None
    if font_path.is_file():
        f_sha, f_bytes = sha256_file(font_path)
        font_entry = {
            "path": font_rel,
            "sha256": f_sha,
            "bytes": f_bytes,
            "license": "OFL-1.1",
        }

    # 7) Root CDN manifest.json (compatible with gctrans / lilyange-ko CDN pattern)
    manifest: Dict[str, Any] = {
        "schema": 1,
        "game": "otogi-frontier-r",
        "package": "jp.co.dmm.dmmgames.kms",
        "generated_at": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "authoring_manifest_sha256": auth_man_sha,
        "stats": {
            "ui_extracted": ui_total_extracted,
            "ui_entries": len(ui_dict_sorted),
            "ui_scoped_entries": sum(len(v) for v in ui_scoped_sorted.values()),
            "ui_templates_patterns": len(patterns),
            "names_entries": len(names_dict_sorted),
            "master_extracted": master_total_extracted,
            "master_translatable": master_translatable,
            "master_entries": len(master_dict_sorted),
            "scenario_scripts": scenario_scripts,
            "scenario_lines": scenario_lines_published,
            "image_bindings": len(img_cat.get("images") or []),
        },
        "core": {
            "ui": {"path": "translations/ko/ui.json", "sha256": ui_sha, "bytes": ui_bytes},
            "ui_scoped": {"path": "translations/ko/ui_scoped.json", "sha256": ui_sc_sha, "bytes": ui_sc_bytes},
            "ui_templates": {"path": "translations/ko/ui_templates.json", "sha256": ui_tpl_sha, "bytes": ui_tpl_bytes},
            "names": {"path": "translations/ko/names.json", "sha256": names_sha, "bytes": names_bytes},
            "master": {"path": "translations/ko/master.json", "sha256": master_sha, "bytes": master_bytes},
            "scenario_index": {"path": "translations/ko/scenario_index.json", "sha256": sc_idx_sha, "bytes": sc_idx_bytes},
        },
        "images": {"path": "translations/ko/images.json", "sha256": img_sha, "bytes": img_bytes},
    }
    if font_entry:
        manifest["font"] = font_entry

    write_json(repo / "manifest.json", manifest)
    verify_manifest(repo, manifest)
    return manifest


def verify_manifest(repo: Path, manifest: Dict[str, Any]) -> None:
    targets: List[Dict[str, Any]] = list(manifest["core"].values())
    if manifest.get("images"):
        targets.append(manifest["images"])
    if manifest.get("font"):
        targets.append(manifest["font"])
    for item in targets:
        p = repo / item["path"]
        if not p.is_file():
            raise RuntimeError(f"Missing manifest file: {item['path']}")
        actual_sha, actual_bytes = sha256_file(p)
        if actual_sha != item["sha256"] or actual_bytes != item["bytes"]:
            raise RuntimeError(f"Checksum mismatch for {item['path']}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Build Otogi Frontier R CDN artifacts and manifest.json")
    parser.add_argument("--repo", type=Path, default=REPO_ROOT)
    args = parser.parse_args()
    manifest = build_cdn(args.repo)
    print("[OK] Built & verified otogi-ko CDN manifest.json:")
    print(json.dumps(manifest["stats"], ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
