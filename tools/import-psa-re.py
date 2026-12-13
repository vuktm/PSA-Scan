#!/usr/bin/env python3
"""Convert pinned PSA-RE diagnostic YAML into PSA Scan reading files.

Usage:
  python3 tools/import-psa-re.py --psa-re <checkout> --config tools/psa-re-import.json \
      --out data/vehicles/citroen-c4-picasso-b78

Run by hand (not in CI). Needs Python 3 and PyYAML. Reads only cars/, nodes/ and diag/ of the
PSA-RE checkout (never sandbox/). Rewrites <out>/readings/ completely.
"""
import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys

import yaml

KEPT_KINDS = {"live", "other"}
ALT_NOTE = "PSA-RE lists another layout of these bytes"
# Same rule as ReadingCatalog.BitsPattern (Task 1). PSA-RE also allows '<b>.<bit>-n', which the
# loader rejects: such params are dropped and counted as skipped-bits.
LOADER_BITS = re.compile(r"^(\d+)\.([0-7])(?:-(\d+|n)\.([0-7]))?$")
TYPE_MAP = {
    "uint": "uint", "uint8": "uint", "uint16": "uint", "uint24": "uint",
    "sint": "int", "int8": "int", "int16": "int", "int24": "int",
    "bool": "bool", "enum": "enum", "bcd": "bcd", "bytes": "bytes", "str": "str",
}
SNAPSHOT_LID = 0x87  # KWP fault snapshot (freeze frame) record: see snapshot_params()
DPF = re.compile(r"particul|regenerat|additive|soot", re.I)
INJECTORS = re.compile(r"inject|rail", re.I)


class ConfigError(Exception):
    pass


def load_yaml(path):
    with open(path, encoding="utf-8") as f:
        return yaml.safe_load(f)


def english(ml):
    if isinstance(ml, dict):
        text = ml.get("en")
        return text.strip() if isinstance(text, str) and text.strip() else None
    return None


def loader_accepts(bits):
    m = LOADER_BITS.match(bits)
    if not m or int(m.group(1)) < 1:
        return False
    if m.group(3) is not None and m.group(3) != "n":
        sb, sbit, eb, ebit = int(m.group(1)), int(m.group(2)), int(m.group(3)), int(m.group(4))
        return eb > sb or (eb == sb and ebit <= sbit)
    return True


def group_for(text):
    if DPF.search(text):
        return "DPF"
    if INJECTORS.search(text):
        return "Injectors"
    return "Other"


def pretty(name):
    return name.replace("_", " ").capitalize()


def value_key(k):
    if isinstance(k, bool):
        return str(int(k))
    if isinstance(k, int):
        return str(k)
    s = str(k).strip()
    return str(int(s, 16)) if s.lower().startswith("0x") else str(int(s))


def convert_param(name, p):
    """Returns (param dict, None) or (None, reason)."""
    bits = str(p.get("bits", ""))
    if not loader_accepts(bits):
        return None, "bits"
    raw_type = p.get("type") or "uint"
    if p.get("signed") and raw_type == "uint":
        raw_type = "sint"
    if raw_type not in TYPE_MAP or p.get("byte_order", "big_endian") != "big_endian":
        return None, "type"
    values = {}
    for k, v in (p.get("values") or {}).items():
        text = english(v)
        if text:
            values[value_key(k)] = text
    factor = p.get("factor", p.get("resolution"))
    return {
        "name": name,
        "displayName": english(p.get("comment")) or pretty(name),
        "bits": bits,
        "type": TYPE_MAP[raw_type],
        "factor": 1 if factor is None else factor,
        "offset": p.get("offset", 0),
        "units": p.get("units"),
        "values": values,
    }, None


def new_stats():
    return {"records": 0, "kept": 0, "identification": 0, "skipped-mux": 0, "skipped-mapped": 0,
            "skipped-bits": 0, "skipped-type": 0, "skipped-service": 0, "skipped-kind": 0,
            "skipped-access": 0, "alternatives-noted": 0, "snapshots": 0}


def snapshot_params(rec):
    """Fault snapshot record (LID 0x87): the selector (fault code) first, then every param whose meaning does
    not depend on the fault. PSA-RE marks fault-dependent params with a 'mux' key, or (at the pinned commit)
    gives those bytes other names or bits in an 'alternatives' layout; both kinds are left out. Returns
    (selector name, [param dicts]) or (None, [])."""
    params = rec.get("params") or {}
    alts = [a.get("params") or {} for a in rec.get("alternatives") or [] if isinstance(a, dict)]
    selector, kept = None, []
    for name, p in params.items():
        if not isinstance(p, dict) or p.get("unused") or "mux" in p:
            continue
        if not all(isinstance(a.get(name), dict) and str(a[name].get("bits")) == str(p.get("bits")) for a in alts):
            continue
        param, _ = convert_param(name, p)
        if param is None:
            continue
        if p.get("mux_selector"):
            if selector is not None:
                return None, []
            selector = param
        else:
            kept.append(param)
    if selector is None:
        return None, []
    return selector["name"], [selector] + kept


def record_files(model_dir):
    files = []
    for sub, key, service in (("lids", "lid", "kwp21"), ("dids", "did", "uds22")):
        for path in sorted(glob.glob(os.path.join(model_dir, sub, "*.yml"))):
            files.append((path, key, service))
    return files


def convert_model(psa_re, module, model, model_dirs, short_commit, stats):
    readings, identification, snapshots, seen = [], [], [], set()
    for model_dir in model_dirs:
        for path, key, service in record_files(model_dir):
            rec = load_yaml(path) or {}
            if key not in rec:
                continue
            stats["records"] += 1
            if "service" in rec and rec["service"] not in (0x21, 0x22):
                stats["skipped-service"] += 1
                continue
            kind = rec.get("kind")
            if kind not in KEPT_KINDS and kind != "identification":
                stats["skipped-kind"] += 1
                continue
            if "read" not in str(rec.get("access", "")):
                stats["skipped-access"] += 1
                continue
            params = rec.get("params") or {}
            if "mapped" in rec:
                stats["skipped-mapped"] += 1
                continue
            ident = rec[key]
            if any(isinstance(p, dict) and (p.get("mux_selector") or "mux" in p) for p in params.values()):
                if key == "lid" and ident == SNAPSHOT_LID and ("lid", ident) not in seen:
                    selector, kept = snapshot_params(rec)
                    if selector is not None:
                        seen.add((key, ident))
                        length = rec.get("length")
                        snapshots.append({
                            "id": f"{module}.{model}.lid{ident:02X}",
                            "name": english(rec.get("display_name")) or rec.get("name") or "Fault snapshot",
                            "service": service, "identifier": f"0x{ident:02X}",
                            "recordLength": -1 if length is None else length,
                            "verified": False, "selector": selector, "params": kept})
                        stats["snapshots"] += 1
                        continue
                stats["skipped-mux"] += 1
                continue
            hexid = f"{ident:02X}" if key == "lid" else f"{ident:04X}"
            if (key, ident) in seen:
                continue  # same identifier in an earlier architecture folder wins
            seen.add((key, ident))
            length = rec.get("length")
            length = -1 if length is None else length
            has_alt = bool(rec.get("alternatives")) or any(
                isinstance(p, dict) and p.get("alternatives") for p in params.values())
            base_id = f"{module}.{model}.{key}{hexid}"

            converted = []
            for pname, p in params.items():
                if not isinstance(p, dict) or p.get("unused"):
                    continue
                param, reason = convert_param(pname, p)
                if param is None:
                    stats["skipped-" + reason] += 1
                    continue
                converted.append(param)

            if kind == "identification":
                if converted:
                    identification.append({
                        "id": base_id, "name": english(rec.get("display_name")) or rec.get("name") or base_id,
                        "service": service, "identifier": f"0x{hexid}", "recordLength": length,
                        "params": converted})
                    stats["identification"] += 1
                continue

            if has_alt and converted:
                stats["alternatives-noted"] += 1
            for param in converted:
                text = param["displayName"]
                readings.append({
                    "id": f"{base_id}.{param['name']}",
                    "name": text,
                    "group": group_for(text),
                    "service": service,
                    "identifier": f"0x{hexid}",
                    "recordLength": length,
                    "verified": False,
                    "notes": ALT_NOTE if has_alt else None,
                    "params": [param],
                })
                stats["kept"] += 1
    rel = "; ".join(os.path.relpath(d, psa_re).replace(os.sep, "/") for d in model_dirs)
    return {"moduleId": module, "ecuModel": model, "source": f"PSA-RE {short_commit} {rel}",
            "readings": readings, "identification": identification, "snapshots": snapshots}


def resolve_node(psa_re, phase, spec):
    if "node" in spec:
        return spec["node"]
    needle = spec["nodeNameContains"].lower()
    nodes = load_yaml(os.path.join(psa_re, "nodes", phase["architecture"] + ".yml")) or {}
    on_car = set(sum((phase.get("nodes") or {}).values(), []))
    hits = sorted(n for n, v in nodes.items()
                  if n in on_car and isinstance(v, dict) and needle in (english(v.get("name")) or "").lower())
    if len(hits) != 1:
        raise ConfigError(f"node whose display name contains '{needle}': found {hits or 'none'}")
    return hits[0]


def dump(data):
    """One reading per line: compact but diff-friendly."""
    def one(x):
        return json.dumps(x, ensure_ascii=False, separators=(",", ":"))
    lines = ["{",
             f'"moduleId":{one(data["moduleId"])},',
             f'"ecuModel":{one(data["ecuModel"])},',
             f'"source":{one(data["source"])},']
    keys = ["readings", "identification"] + (["snapshots"] if data.get("snapshots") else [])
    for key in keys:
        items = data[key]
        body = ",\n".join(one(i) for i in items)
        sep = "," if key != keys[-1] else ""
        lines.append(f'"{key}":[\n{body}\n]{sep}' if items else f'"{key}":[]{sep}')
    lines.append("}")
    return "\n".join(lines) + "\n"


def convert(psa_re, config, out, check_commit=True):
    commit = config["commit"]
    if check_commit:
        head = subprocess.run(["git", "-C", psa_re, "rev-parse", "HEAD"], capture_output=True,
                              text=True, check=True).stdout.strip()
        if head != commit:
            raise ConfigError(f"PSA-RE checkout is at {head}, config pins {commit}")
    car = load_yaml(os.path.join(psa_re, "cars", config["car"] + ".yml"))
    phase = car["versions"][config["phase"]]
    ecu_models = phase.get("ecu_models") or {}
    summary = {"models": {}, "problems": []}

    readings_dir = os.path.join(out, "readings")
    if os.path.isdir(readings_dir):
        shutil.rmtree(readings_dir)

    all_ids = set()
    for module, spec in config["modules"].items():
        try:
            node = resolve_node(psa_re, phase, spec)
        except ConfigError as e:
            summary["problems"].append(f"{module}: {e}; skipped")
            continue
        listed = ecu_models.get(node, [])
        models = spec.get("models") or listed
        for model in models:
            key = f"{module}/{model}"
            if model not in listed:
                summary["problems"].append(f"{key}: {model} is not in {config['car']} {config['phase']} "
                                           f"ecu_models for {node}; skipped")
                continue
            dirs = sorted(d for d in glob.glob(os.path.join(psa_re, "diag", "*", node, model))
                          if os.path.isdir(d))
            if not dirs:
                summary["problems"].append(f"{key}: no diag/*/{node}/{model}/ folder; skipped")
                continue
            stats = new_stats()
            data = convert_model(psa_re, module, model, dirs, commit[:7], stats)
            summary["models"][key] = stats
            for r in data["readings"]:
                if r["id"] in all_ids:
                    raise ConfigError(f"duplicate reading id {r['id']}")
                all_ids.add(r["id"])
            if not data["readings"] and not data["identification"] and not data["snapshots"]:
                summary["problems"].append(f"{key}: nothing to keep; no file written")
                continue
            target = os.path.join(readings_dir, module)
            os.makedirs(target, exist_ok=True)
            with open(os.path.join(target, model + ".json"), "w", encoding="utf-8", newline="\n") as f:
                f.write(dump(data))
    return summary


def print_summary(summary, out=sys.stdout):
    cols = ["kept", "identification", "skipped-mux", "skipped-mapped", "skipped-bits", "skipped-type",
            "skipped-service", "skipped-kind", "skipped-access", "alternatives-noted", "snapshots"]
    for key, s in summary["models"].items():
        print(f"{key}: {s['records']} records; " + ", ".join(f"{c} {s[c]}" for c in cols), file=out)
    totals = {c: sum(s[c] for s in summary["models"].values()) for c in cols}
    print("TOTAL: " + ", ".join(f"{c} {totals[c]}" for c in cols), file=out)
    for p in summary["problems"]:
        print("PROBLEM: " + p, file=out)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--psa-re", required=True, help="PSA-RE checkout at the pinned commit")
    ap.add_argument("--config", required=True)
    ap.add_argument("--out", required=True, help="vehicle folder (readings/ is rewritten)")
    args = ap.parse_args(argv)
    with open(args.config, encoding="utf-8") as f:
        config = json.load(f)
    try:
        summary = convert(args.psa_re, config, args.out)
    except ConfigError as e:
        print("error: " + str(e), file=sys.stderr)
        return 1
    print_summary(summary)
    return 0


if __name__ == "__main__":
    sys.exit(main())
