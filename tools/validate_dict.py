"""Validate data/zh-Hans.json.

    python tools/validate_dict.py [--ion path/to/ion-dist] [file]

Without --ion only the schema and ICU syntax are checked. With --ion
(an extracted ion-dist directory) placeholders and coverage are checked too.
Exit code 0 means valid, 1 means errors were found.
"""
import argparse
import collections
import glob
import json
import os
import re
import sys

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import dictlib as D  # noqa: E402

DEFAULT = os.path.join(os.path.dirname(HERE), "data", "zh-Hans.json")
TOP = {"format", "locale", "source", "base", "dynamic"}
SOURCE = {"repo", "version", "commit", "license"}
EXPECT = {"YtDrN4SEK+": "前进"}  # navigation "Forward"


def load_strict(path, errors):
    with open(path, "rb") as fh:
        raw = fh.read()
    if raw.startswith(b"\xef\xbb\xbf"):
        errors.append("file starts with a UTF-8 BOM")
        raw = raw[3:]

    def pairs(items):
        d = dict(items)
        if len(d) != len(items):
            seen = collections.Counter(k for k, _ in items)
            errors.extend(f"duplicate key {k!r}" for k, n in seen.items() if n > 1)
        return d

    try:
        return json.loads(raw.decode("utf-8"), object_pairs_hook=pairs)
    except (UnicodeDecodeError, ValueError) as e:
        errors.append(f"cannot parse: {e}")
        return None


def check_schema(doc, errors):
    if not isinstance(doc, dict):
        errors.append("top level is not an object")
        return False
    if set(doc) != TOP:
        errors.append(f"top-level keys {sorted(doc)} != {sorted(TOP)}")
    if doc.get("format") != 1 or isinstance(doc.get("format"), bool):
        errors.append("format must be 1")
    if doc.get("locale") != "zh-Hans":
        errors.append("locale must be zh-Hans")
    src = doc.get("source")
    if not isinstance(src, dict) or set(src) != SOURCE or not all(
            isinstance(v, str) and v for v in src.values()):
        errors.append("source must have non-empty string fields " + ", ".join(sorted(SOURCE)))
    elif not re.fullmatch(r"[0-9a-f]{40}", src["commit"]):
        errors.append("source.commit must be a full 40-char sha")
    ok = True
    for sec in ("base", "dynamic"):
        if not isinstance(doc.get(sec), dict):
            errors.append(f"{sec} must be an object")
            ok = False
    if ok and not doc["base"]:
        errors.append("base is empty")
    return ok


def non_string_official(ion):
    bad = collections.Counter()
    for f in glob.glob(os.path.join(ion, "i18n", "**", "*.json"), recursive=True):
        for v in D.load_json(f).values():
            if not isinstance(v, str):
                bad[os.path.relpath(f, ion)] += 1
    return bad


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("file", nargs="?", default=DEFAULT)
    ap.add_argument("--ion", help="extracted ion-dist directory")
    ap.add_argument("--min-coverage", type=float, default=98.5)
    ap.add_argument("--strict", action="store_true", help="treat warnings as errors")
    ap.add_argument("--json", action="store_true", help="print a JSON summary")
    a = ap.parse_args(argv)
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    errors, warnings, stats, cov = [], [], {}, {}
    doc = load_strict(a.file, errors)
    if doc is not None and check_schema(doc, errors):
        S = D.Sources(a.ion, set(doc["base"]) | set(doc["dynamic"])) if a.ion else None
        empty = D.Reference({}, {})
        refs = {"base": S.base_ref if S else empty, "dynamic": S.dynamic_ref if S else empty}
        for sec in ("base", "dynamic"):
            c = collections.Counter()
            for key, value in doc[sec].items():
                if key.startswith("secret:"):
                    errors.append(f"{sec} {key}: gated message would unlock hidden UI")
                if sec == "base" and key.startswith(D.DYNAMIC_PREFIX):
                    errors.append(f"{sec} {key}: belongs in dynamic")
                err, warn, origin = D.check_message(key, value, refs[sec])
                c[origin] += 1
                errors.extend(f"{sec} {key}: {e}" for e in err)
                warnings.extend(f"{sec} {key}: {w}" for w in warn)
            stats[sec] = {"entries": len(doc[sec]), "checked": dict(sorted(c.items()))}
        for key, want in EXPECT.items():
            if key in doc["base"] and doc["base"][key] != want:
                errors.append(f"base {key}: expected {want!r}, got {doc['base'][key]!r}")
        if S:
            for f, n in non_string_official(a.ion).items():
                warnings.append(f"{f}: {n} non-string values in official catalog")
            cov = {"base": D.coverage(S.base, doc["base"]),
                   "dynamic": D.coverage(S.dynamic, doc["dynamic"]),
                   "frame_shell": D.coverage(S.frame_shell, doc["base"])}
            for sec in ("base", "dynamic"):
                if cov[sec]["percent"] < a.min_coverage:
                    errors.append(f"{sec} coverage {cov[sec]['percent']}% < {a.min_coverage}%")
            if S.dynamic_map:
                cov["dynamic_aliases"] = D.coverage(
                    [D.DYNAMIC_PREFIX + k for k in S.dynamic_map], doc["dynamic"])
                for key, (mid, _) in S.dynamic_map.items():
                    alias = D.DYNAMIC_PREFIX + key
                    if alias in doc["dynamic"] and mid in doc["dynamic"] \
                            and doc["dynamic"][alias] != doc["dynamic"][mid]:
                        warnings.append(f"dynamic {alias}: differs from {mid}")
            else:
                warnings.append("dynamic key table not found in bundles")
    if a.strict:
        errors, warnings = errors + warnings, []

    if a.json:
        print(json.dumps({"ok": not errors, "stats": stats, "coverage": cov,
                          "errors": errors, "warnings": warnings}, ensure_ascii=False, indent=1))
    else:
        for sec, s in stats.items():
            print(f"{sec}: {s['entries']} entries, reference " +
                  ", ".join(f"{k}={v}" for k, v in s["checked"].items()))
        for k, c in cov.items():
            print(f"coverage {k}: {D.fmt_cov(c)}")
        for w in warnings[:50]:
            print("warning: " + w)
        for e in errors[:100]:
            print("error: " + e)
        print(f"{'FAILED' if errors else 'OK'}: {len(errors)} errors, {len(warnings)} warnings")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
