#!/usr/bin/env python3
"""
extract_otogi_texts.py

Full static text extractor for Otogi Frontier R (jp.co.dmm.dmmgames.kms).
Extracts texts preserving the original game asset/table structure into
`authoring/ko/` using the `otogi-authoring-v1` schema (aligned with gctrans / lilyange-ko).

Sources:
  1. CDN MasterData/*.json (11 text-bearing tables: MMonsters, MSpirits, MSkills,
     MMutationSkills, MWeapons, MAccessory, MItems, MMaterials, MFoods, MTrophies, SkillFilters)
  2. APK Unity scene/prefab static UI.Text MonoBehaviours (`authoring/ko/ui/apk_ui_prefabs.json`)
  3. APK IL2CPP `global-metadata.dat` hardcoded JP string literals (`authoring/ko/ui/apk_code_literals.json`)

Incremental-safe: re-running preserves existing `translation_ko`, `publication`, and `review_status`.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import struct
import zipfile
from collections import OrderedDict
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

import UnityPy

DEFAULT_MASTERDATA_DIR = Path(r"d:\Otogi_workspace\data\MasterData")
DEFAULT_APK_PATH = Path(r"d:\Otogi_workspace\apk\base.apk")
DEFAULT_ASSETS_DIR = Path(r"d:\Otogi_workspace\Assets")
DEFAULT_REPO_DIR = Path(__file__).resolve().parent.parent

JP_RE = re.compile(r"[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF]")
VAR_RE = re.compile(r"\{[0-9a-zA-Z_:,.-]+\}|%[0-9$.]*[sdif]")
TAG_RE = re.compile(r"</?(?:color|size|b|i|material|quad)(?:=[^>]*)?>", re.IGNORECASE)
NUM_RE = re.compile(r"[0-9０-９]+(?:\.[0-9０-９]+)?")

SHARD_THRESHOLD = 5000
MAX_ENTITY_REFS = 40

# Original MasterData table -> (field_key -> field_role)
MASTER_TABLE_SPECS: Dict[str, Dict[str, str]] = {
    "MMonsters": {"n": "monster_name", "rb": "ruby", "d": "monster_description"},
    "MSpirits": {"n": "spirit_name", "rb": "ruby", "d": "spirit_description"},
    "MSkills": {"n": "skill_name", "il": "skill_icon_label", "d": "skill_description"},
    "MMutationSkills": {"n": "mutation_skill_name", "il": "mutation_skill_icon_label", "d": "mutation_skill_description"},
    "MWeapons": {"n": "weapon_name", "d": "weapon_description"},
    "MAccessory": {"n": "accessory_name", "d": "accessory_description"},
    "MItems": {"n": "item_name", "d": "item_description"},
    "MMaterials": {"n": "material_name", "d": "material_description"},
    "MFoods": {"n": "food_name", "d": "food_description"},
    "MTrophies": {"n": "trophy_name", "il": "trophy_icon_label", "d": "trophy_description"},
    "SkillFilters": {"n": "skill_filter_name"},
}

# Field roles that default to `hold` rather than `untranslated` (e.g., furigana reading strings)
HOLD_FIELD_ROLES = {"ruby"}


def sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def make_entry_id(scope: str, field_role: str, source_jp: str) -> str:
    return sha256_text(f"{scope}|{field_role}|{source_jp}")


def extract_protected_format(text: str) -> Dict[str, List[str]]:
    variables = list(dict.fromkeys(VAR_RE.findall(text)))
    tags = list(dict.fromkeys(TAG_RE.findall(text)))
    stripped = VAR_RE.sub("", TAG_RE.sub("", text))
    numbers = list(dict.fromkeys(NUM_RE.findall(stripped)))
    newlines = ["\n"] if "\n" in text else []
    return {
        "variables": variables,
        "tags": tags,
        "numbers": numbers,
        "newlines": newlines,
    }


def load_existing_translations(authoring_root: Path) -> Dict[str, Dict[str, Any]]:
    """Index existing entry_id -> {translation_ko, publication, review_status, notes} to preserve work."""
    preserved: Dict[str, Dict[str, Any]] = {}
    if not authoring_root.exists():
        return preserved
    for p in authoring_root.rglob("*.json"):
        try:
            obj = json.loads(p.read_text(encoding="utf-8"))
        except Exception:
            continue
        if isinstance(obj, dict) and isinstance(obj.get("entries"), list):
            for e in obj["entries"]:
                eid = e.get("entry_id")
                if eid and (e.get("translation_ko") or e.get("publication") not in (None, "untranslated", "hold")):
                    preserved[eid] = {
                        "translation_ko": e.get("translation_ko", ""),
                        "publication": e.get("publication", "untranslated"),
                        "review_status": e.get("review_status", "extracted"),
                        "decision_refs": e.get("decision_refs", []),
                    }
    return preserved


def build_entry(
    scope: str,
    source_asset: str,
    field_role: str,
    source_jp: str,
    refs: List[str],
    preserved: Dict[str, Dict[str, Any]],
) -> Dict[str, Any]:
    eid = make_entry_id(scope, field_role, source_jp)
    prev = preserved.get(eid)
    default_pub = "hold" if field_role in HOLD_FIELD_ROLES else "untranslated"
    entry: Dict[str, Any] = {
        "entry_id": eid,
        "source_jp": source_jp,
        "source_sha256": sha256_text(source_jp),
        "source_asset": source_asset,
        "field_role": field_role,
        "entity_refs": refs[:MAX_ENTITY_REFS],
        "entity_ref_count": len(refs),
        "translation_ko": prev["translation_ko"] if prev else "",
        "publication": prev["publication"] if prev else default_pub,
        "review_status": prev["review_status"] if prev else ("hold_furigana" if field_role in HOLD_FIELD_ROLES else "extracted"),
        "decision_refs": prev.get("decision_refs", []) if prev else [],
        "protected_format": extract_protected_format(source_jp),
    }
    return entry


def write_authoring_file(path: Path, source_asset: str, entries: List[Dict[str, Any]], meta: Optional[Dict[str, Any]] = None) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    payload: Dict[str, Any] = {
        "schema": 1,
        "source_asset": source_asset,
        "entry_count": len(entries),
    }
    if meta:
        payload["meta"] = meta
    payload["entries"] = entries
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


# =============================================================================
# 1. MasterData Extraction (Original CDN Table Structure)
# =============================================================================
def extract_masterdata(
    masterdata_dir: Path,
    out_master_dir: Path,
    preserved: Dict[str, Dict[str, Any]],
) -> Dict[str, Any]:
    report: Dict[str, Any] = {}
    for table_name, field_map in MASTER_TABLE_SPECS.items():
        src_path = masterdata_dir / f"{table_name}.json"
        if not src_path.is_file():
            report[table_name] = {"status": "missing"}
            continue
        rows = json.loads(src_path.read_text(encoding="utf-8"))
        # Deduplicate by (field_role, source_jp) in deterministic order
        grouped: "OrderedDict[Tuple[str, str], List[str]]" = OrderedDict()
        for idx, rec in enumerate(rows):
            if not isinstance(rec, dict):
                continue
            rid = rec.get("id", idx)
            for fk, role in field_map.items():
                val = rec.get(fk)
                if not isinstance(val, str) or not val.strip():
                    continue
                if not JP_RE.search(val):
                    continue
                key = (role, val)
                ref = f"{table_name}:{rid}/{fk}"
                if key not in grouped:
                    grouped[key] = [ref]
                else:
                    grouped[key].append(ref)

        source_asset = f"MasterData/{table_name}.json"
        entries = [
            build_entry(f"master/{table_name}", source_asset, role, txt, refs, preserved)
            for (role, txt), refs in grouped.items()
        ]

        # Clean old shard dir or single file if switching layout
        shard_dir = out_master_dir / table_name
        single_file = out_master_dir / f"{table_name}.json"
        written_files: List[str] = []

        if len(entries) > SHARD_THRESHOLD:
            if single_file.exists():
                single_file.unlink()
            if shard_dir.exists():
                for old in shard_dir.glob("part_*.json"):
                    old.unlink()
            total_parts = (len(entries) + SHARD_THRESHOLD - 1) // SHARD_THRESHOLD
            for p_idx in range(total_parts):
                chunk = entries[p_idx * SHARD_THRESHOLD : (p_idx + 1) * SHARD_THRESHOLD]
                out_file = shard_dir / f"part_{p_idx + 1:03d}.json"
                write_authoring_file(
                    out_file,
                    source_asset,
                    chunk,
                    meta={"table": table_name, "part": p_idx + 1, "total_parts": total_parts, "total_records": len(rows)},
                )
                written_files.append(f"authoring/ko/master/{table_name}/{out_file.name}")
        else:
            write_authoring_file(
                single_file,
                source_asset,
                entries,
                meta={"table": table_name, "total_records": len(rows)},
            )
            written_files.append(f"authoring/ko/master/{single_file.name}")

        translatable = sum(1 for e in entries if e["field_role"] not in HOLD_FIELD_ROLES)
        report[table_name] = {
            "records": len(rows),
            "unique_entries": len(entries),
            "translatable_entries": translatable,
            "hold_entries": len(entries) - translatable,
            "files": written_files,
        }
        print(f"  [MasterData] {table_name:18s}: {len(rows):6d} rows -> {len(entries):6d} entries ({len(written_files)} file(s))")
    return report


# =============================================================================
# 2. APK global-metadata.dat Hardcoded JP Code String Literals
# =============================================================================
def extract_apk_code_literals(
    apk_path: Path,
    out_ui_dir: Path,
    preserved: Dict[str, Dict[str, Any]],
) -> Dict[str, Any]:
    with zipfile.ZipFile(apk_path) as zf:
        meta = zf.read("assets/bin/Data/Managed/Metadata/global-metadata.dat")

    _magic, version = struct.unpack_from("<II", meta, 0)
    lit_off, lit_sz, lit_data_off, _lit_data_sz = struct.unpack_from("<IIII", meta, 8)
    total_lits = lit_sz // 8

    grouped: "OrderedDict[str, List[str]]" = OrderedDict()
    for idx in range(total_lits):
        length, data_idx = struct.unpack_from("<II", meta, lit_off + idx * 8)
        if not (0 < length < 4000) or lit_data_off + data_idx + length > len(meta):
            continue
        raw = meta[lit_data_off + data_idx : lit_data_off + data_idx + length]
        try:
            s = raw.decode("utf-8")
        except Exception:
            continue
        if not JP_RE.search(s):
            continue
        # Reject control-char binary artifacts
        if any(ord(c) < 32 and c not in "\r\n\t" for c in s):
            continue
        ref = f"global-metadata:lit_{idx}"
        if s not in grouped:
            grouped[s] = [ref]
        else:
            grouped[s].append(ref)

    entries = [
        build_entry("ui/apk_code_literals", "apk/global-metadata.dat", "code_literal", txt, refs, preserved)
        for txt, refs in grouped.items()
    ]
    out_file = out_ui_dir / "apk_code_literals.json"
    write_authoring_file(
        out_file,
        "apk/global-metadata.dat",
        entries,
        meta={"il2cpp_metadata_version": version, "total_literals_scanned": total_lits},
    )
    print(f"  [APK Code ] global-metadata.dat : {total_lits:6d} lits -> {len(entries):6d} unique JP code literals")
    return {
        "metadata_version": version,
        "total_literals_scanned": total_lits,
        "unique_entries": len(entries),
        "file": "authoring/ko/ui/apk_code_literals.json",
    }


# =============================================================================
# 3. APK Unity Scene / Prefab Static UI.Text Extraction (Exact Length-Prefixed)
# =============================================================================
def _scan_unity_length_prefixed_jp(raw: bytes) -> List[str]:
    """Scan 4-byte aligned Unity serialized strings (uint32 len + UTF-8 + 0-pad to 4 bytes)."""
    found: List[str] = []
    n = len(raw)
    pos = 28  # skip MonoBehaviour header (m_GameObject, m_Enabled, m_Script)
    while pos + 8 <= n:
        slen = struct.unpack_from("<I", raw, pos)[0]
        if 2 <= slen <= 3000 and pos + 4 + slen <= n:
            pad = (4 - (slen % 4)) % 4
            end = pos + 4 + slen
            if end + pad <= n and all(b == 0 for b in raw[end : end + pad]):
                chunk = raw[pos + 4 : end]
                try:
                    s = chunk.decode("utf-8")
                    if JP_RE.search(s) and all(ord(c) >= 32 or c in "\r\n\t" for c in s):
                        found.append(s)
                        pos = end + pad
                        continue
                except Exception:
                    pass
        pos += 4
    return found


def extract_apk_ui_prefabs(
    apk_path: Path,
    out_ui_dir: Path,
    preserved: Dict[str, Dict[str, Any]],
) -> Dict[str, Any]:
    grouped: "OrderedDict[str, List[str]]" = OrderedDict()
    scanned_files = 0
    scanned_mb = 0

    with zipfile.ZipFile(apk_path) as zf:
        entries_list = sorted(
            n for n in zf.namelist()
            if n.startswith("assets/bin/Data/") and not n.endswith((".resS", ".resource", ".dat", ".dll"))
        )
        for asset_name in entries_list:
            short_asset = asset_name.split("/")[-1]
            try:
                env = UnityPy.load(zf.read(asset_name))
            except Exception:
                continue
            scanned_files += 1

            go_names: Dict[int, str] = {}
            for obj in env.objects:
                if obj.type.name == "GameObject":
                    try:
                        go_names[obj.path_id] = obj.read().m_Name
                    except Exception:
                        pass

            for obj in env.objects:
                if obj.type.name != "MonoBehaviour":
                    continue
                scanned_mb += 1
                try:
                    raw = bytes(obj.get_raw_data())
                except Exception:
                    continue
                if len(raw) < 32:
                    continue
                # Fast pre-check for UTF-8 CJK/Kana leading bytes (0xE3..0xE9)
                if not any(0xE3 <= b <= 0xE9 for b in raw):
                    continue
                go_pid = struct.unpack_from("<q", raw, 4)[0]
                go_name = go_names.get(go_pid, f"go_{go_pid}")
                strings = _scan_unity_length_prefixed_jp(raw)
                for s in strings:
                    ref = f"{short_asset}/{go_name}"
                    if s not in grouped:
                        grouped[s] = [ref]
                    elif ref not in grouped[s]:
                        grouped[s].append(ref)

    entries = [
        build_entry("ui/apk_ui_prefabs", "apk/assets/bin/Data", "ui_text", txt, refs, preserved)
        for txt, refs in grouped.items()
    ]
    out_file = out_ui_dir / "apk_ui_prefabs.json"
    write_authoring_file(
        out_file,
        "apk/assets/bin/Data",
        entries,
        meta={"apk_data_files_scanned": scanned_files, "monobehaviours_scanned": scanned_mb},
    )
    print(f"  [APK UI   ] assets/bin/Data     : {scanned_files:6d} files -> {len(entries):6d} unique static UI.Text strings")
    return {
        "apk_data_files_scanned": scanned_files,
        "monobehaviours_scanned": scanned_mb,
        "unique_entries": len(entries),
        "file": "authoring/ko/ui/apk_ui_prefabs.json",
    }


# =============================================================================
# 4. Downloaded UI & Scene AssetBundles (TypeTree m_Text + Help Guide JSON)
# =============================================================================
DUMMY_STRINGS = {
    "あいうえおかきくけこさしす",
    "たいとる",
    "なまえ",
    "火属性キャ火属性キャ火属性キャ火属性キャ火属性キャ火属性キャ火属性キャ火属性キャ火属性キャ",
}


def extract_asset_ui_bundles(
    assets_dir: Path,
    out_ui_dir: Path,
    preserved: Dict[str, Dict[str, Any]],
) -> Dict[str, Any]:
    bundle_files: List[Path] = []
    for sub in ("scene", "ui", "etc"):
        d = assets_dir / sub
        if d.is_dir():
            bundle_files.extend(sorted(p for p in d.rglob("*") if p.is_file() and not p.name.endswith(".md5")))
    for top in ("common_ui", "organization", "mission_result", "ability_icon", "skill_icon", "none_icon"):
        p = assets_dir / top
        if p.is_file():
            bundle_files.append(p)

    grouped_ui: "OrderedDict[str, List[str]]" = OrderedDict()
    grouped_help: "OrderedDict[str, List[str]]" = OrderedDict()
    scanned = 0

    for bf in bundle_files:
        rel = str(bf.relative_to(assets_dir)).replace("\\", "/")
        try:
            env = UnityPy.load(str(bf))
        except Exception:
            continue
        scanned += 1

        go_names: Dict[int, str] = {}
        for o in env.objects:
            if o.type.name == "GameObject":
                try:
                    go_names[o.path_id] = o.read().m_Name
                except Exception:
                    pass
            elif o.type.name == "TextAsset" and rel in ("scene/helper", "scene/otinder"):
                try:
                    d = o.read()
                    scr = d.m_Script
                    if isinstance(scr, (bytes, bytearray, memoryview)):
                        scr = bytes(scr).decode("utf-8-sig", errors="ignore")
                    if d.m_Name in ("helper-list", "helper-list-r"):
                        arr = json.loads(scr)
                        for cat in arr:
                            cid = cat.get("Id", 0)
                            cname = (cat.get("Name") or "").replace("\r\n", "\n")
                            if JP_RE.search(cname):
                                grouped_help.setdefault(cname, []).append(f"{rel}:{d.m_Name}#cat_{cid}")
                            for tidx, tbl in enumerate(cat.get("Table") or []):
                                ttitle = (tbl.get("Title") or "").replace("\r\n", "\n")
                                if JP_RE.search(ttitle):
                                    grouped_help.setdefault(ttitle, []).append(f"{rel}:{d.m_Name}#cat_{cid}_t{tidx}_title")
                                for cidx, c in enumerate(tbl.get("Content") or []):
                                    if c.get("Type") == "String":
                                        ctext = (c.get("Text") or "").replace("\r\n", "\n")
                                        if JP_RE.search(ctext):
                                            grouped_help.setdefault(ctext, []).append(f"{rel}:{d.m_Name}#cat_{cid}_t{tidx}_c{cidx}")
                except Exception:
                    pass

        for o in env.objects:
            if o.type.name != "MonoBehaviour":
                continue
            try:
                tt = o.read_typetree()
            except Exception:
                continue
            txt = tt.get("m_Text")
            if not isinstance(txt, str):
                continue
            norm = txt.replace("\r\n", "\n")
            if not JP_RE.search(norm):
                continue
            if set(norm.strip()) <= {"あ", "え", "い", "テスト", "ダミー"} or norm.strip() in DUMMY_STRINGS:
                continue
            go_pid = (tt.get("m_GameObject") or {}).get("m_PathID", 0)
            go_name = go_names.get(go_pid, f"go_{go_pid}")
            ref = f"{rel}:{go_name}"
            if norm not in grouped_ui:
                grouped_ui[norm] = [ref]
            elif ref not in grouped_ui[norm]:
                grouped_ui[norm].append(ref)

    ui_entries = [
        build_entry("ui/asset_ui_bundles", "Assets/scene+ui", "bundle_ui_text", txt, refs, preserved)
        for txt, refs in grouped_ui.items()
    ]
    ui_file = out_ui_dir / "asset_ui_bundles.json"
    write_authoring_file(ui_file, "Assets/scene+ui", ui_entries, meta={"bundles_scanned": scanned})
    print(f"  [Asset UI ] Assets/scene+ui     : {scanned:6d} bundles -> {len(ui_entries):6d} unique UI.Text strings")

    help_entries = [
        build_entry("ui/asset_help_guide", "Assets/scene/helper", "help_guide_text", txt, refs, preserved)
        for txt, refs in grouped_help.items()
    ]
    help_file = out_ui_dir / "asset_help_guide.json"
    write_authoring_file(help_file, "Assets/scene/helper", help_entries, meta={"source": "helper-list / helper-list-r"})
    print(f"  [HelpGuide] Assets/scene/helper :      2 tables  -> {len(help_entries):6d} unique Help Guide strings")

    return {
        "bundles_scanned": scanned,
        "ui_entries": len(ui_entries),
        "help_entries": len(help_entries),
        "files": ["authoring/ko/ui/asset_ui_bundles.json", "authoring/ko/ui/asset_help_guide.json"],
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Extract all static Japanese texts for Otogi Frontier R into otogi-ko authoring/")
    parser.add_argument("--masterdata", type=Path, default=DEFAULT_MASTERDATA_DIR)
    parser.add_argument("--apk", type=Path, default=DEFAULT_APK_PATH)
    parser.add_argument("--assets", type=Path, default=DEFAULT_ASSETS_DIR)
    parser.add_argument("--repo", type=Path, default=DEFAULT_REPO_DIR)
    args = parser.parse_args()

    authoring_ko = args.repo / "authoring" / "ko"
    preserved = load_existing_translations(authoring_ko)
    print(f"[*] Preserved existing translations: {len(preserved)}")

    master_report = extract_masterdata(args.masterdata, authoring_ko / "master", preserved)
    code_report = extract_apk_code_literals(args.apk, authoring_ko / "ui", preserved)
    ui_report = extract_apk_ui_prefabs(args.apk, authoring_ko / "ui", preserved)
    bundle_ui_report = extract_asset_ui_bundles(args.assets, authoring_ko / "ui", preserved)

    total_master = sum(v.get("unique_entries", 0) for v in master_report.values())
    total_master_translatable = sum(v.get("translatable_entries", 0) for v in master_report.values())
    ui_total = (
        code_report["unique_entries"]
        + ui_report["unique_entries"]
        + bundle_ui_report["ui_entries"]
        + bundle_ui_report["help_entries"]
    )
    summary = {
        "schema": 1,
        "game": "otogi-frontier-r",
        "package": "jp.co.dmm.dmmgames.kms",
        "extracted_at": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "totals": {
            "master_unique_entries": total_master,
            "master_translatable_entries": total_master_translatable,
            "apk_code_literals": code_report["unique_entries"],
            "apk_ui_prefabs": ui_report["unique_entries"],
            "asset_ui_bundles": bundle_ui_report["ui_entries"],
            "asset_help_guide": bundle_ui_report["help_entries"],
            "ui_plus_code_total": ui_total,
            "grand_total_entries": total_master + ui_total,
        },
        "masterdata": master_report,
        "apk_code_literals": code_report,
        "apk_ui_prefabs": ui_report,
        "asset_ui_bundles": bundle_ui_report,
    }
    report_path = args.repo / "review" / "extraction_report.json"
    report_path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"\n[OK] Extraction complete! Grand total: {summary['totals']['grand_total_entries']:,} entries")
    print(f"     UI + Code literals (Phase 1 target): {summary['totals']['ui_plus_code_total']:,} entries")
    print(f"     Report saved -> {report_path}")


if __name__ == "__main__":
    main()
