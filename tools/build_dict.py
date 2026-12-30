"""Build data/zh-Hans.json from a javaht/claude-desktop-zh-cn checkout.

    python tools/build_dict.py --src path/to/claude-desktop-zh-cn --ion path/to/ion-dist

--ion is an extracted ion-dist directory; its bundles and official catalogs
are used to check every translation. Output is deterministic.
"""
import argparse
import collections
import hashlib
import json
import os
import re
import shutil
import sys

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import dictlib as D  # noqa: E402

REPO = "javaht/claude-desktop-zh-cn"
ROOT = os.path.dirname(HERE)

# Highest priority first. desktop-zh-CN.json (native shell) and the gated
# `secret:` messages in frontend-runtime-zh.json are deliberately left out.
BASE_FILES = ("frontend-zh-CN.json", "frontend-js-zh-CN.json",
              "frame-shell-zh-CN.json", "desktop-extra-zh-CN.json")
DYNAMIC_FILE = "dynamic-zh-CN.json"

# Upstream capitalised these identifiers along with the prose around them.
KNOWN_RENAMES = {"Artifact": "artifact", "Artifacts": "artifacts"}


def _git_dirs(src):
    g = os.path.join(src, ".git")
    if os.path.isfile(g):
        with open(g, encoding="utf-8") as fh:
            g = os.path.join(src, fh.read().split("gitdir:", 1)[1].strip())
    common = g
    if os.path.exists(os.path.join(g, "commondir")):
        with open(os.path.join(g, "commondir"), encoding="utf-8") as fh:
            common = os.path.join(g, fh.read().strip())
    return g, common


def git_tag(src, commit):
    """Release tag pointing at commit, or None."""
    common = _git_dirs(src)[1]
    tags = set()
    tdir = os.path.join(common, "refs", "tags")
    if os.path.isdir(tdir):
        for t in os.listdir(tdir):
            p = os.path.join(tdir, t)
            if os.path.isfile(p):
                with open(p, encoding="utf-8") as fh:
                    if fh.read().strip() == commit:
                        tags.add(t)
    packed = os.path.join(common, "packed-refs")
    if os.path.exists(packed):
        last = None
        with open(packed, encoding="utf-8") as fh:
            for line in fh:
                parts = line.split()
                if len(parts) == 2 and parts[1].startswith("refs/tags/"):
                    last = parts[1][10:]
                    if parts[0] == commit:
                        tags.add(last)
                elif parts and parts[0].startswith("^"):
                    if last and parts[0][1:] == commit:
                        tags.add(last)
                else:
                    last = None
    tags = sorted(t for t in tags if re.fullmatch(r"v?\d+(\.\d+)+", t))
    return tags[-1].lstrip("v") if tags else None


def git_commit(src):
    g, common = _git_dirs(src)
    with open(os.path.join(g, "HEAD"), encoding="utf-8") as fh:
        head = fh.read().strip()
    if not head.startswith("ref:"):
        return head
    ref = head[4:].strip()
    for d in (g, common):
        p = os.path.join(d, *ref.split("/"))
        if os.path.exists(p):
            with open(p, encoding="utf-8") as fh:
                return fh.read().strip()
    with open(os.path.join(common, "packed-refs"), encoding="utf-8") as fh:
        for line in fh:
            parts = line.split()
            if len(parts) == 2 and parts[1] == ref:
                return parts[0]
    raise SystemExit("cannot resolve commit; pass --commit")


def _case_map(wrong, right):
    by_low = collections.defaultdict(set)
    for r in right:
        by_low[r.lower()].add(r)
    out = {}
    for w in wrong:
        if w not in right and len(by_low.get(w.lower(), ())) == 1:
            out[w] = next(iter(by_low[w.lower()]))
    return out


def repair(value, src):
    """Undo case changes upstream made to identifiers. Returns value if none."""
    try:
        dst = D.shape_of(value)
    except D.IcuError:
        return value
    if src is None:
        args = {a: b for a, b in KNOWN_RENAMES.items() if a in dst.args}
        tags = {}
        opts = {a: b for a, b in KNOWN_RENAMES.items()
                if any(a in o for o in dst.selects.values())}
    else:
        args = _case_map(dst.args, set(src.args))
        tags = _case_map(dst.tags, src.tags)
        opts = {}
        for name, have in dst.selects.items():
            want = src.selects.get(args.get(name, name))
            if want:
                opts.update(_case_map(have, want))
    for a, b in args.items():
        value = re.sub(r"(\{\s*)" + re.escape(a) + r"(?=\s*[,}])", lambda m: m.group(1) + b, value)
    for a, b in tags.items():
        value = re.sub(r"(</?)" + re.escape(a) + r"(?=\s*>)", lambda m: m.group(1) + b, value)
    for a, b in opts.items():
        value = re.sub(r"(?<=[\s,}])" + re.escape(a) + r"(?=\s*\{)", b, value)
    return value


def merge(layers, ref, report, section):
    """layers: [(name, {id: value})], best first. The first valid value wins."""
    out, failed = {}, {}
    counts = collections.Counter()
    for name, table in layers:
        for key, value in table.items():
            if key in out:
                continue
            if key.startswith("secret:"):
                failed[key] = "gated message"
                continue
            fixed = value
            if isinstance(value, str) and ("{" in value or "<" in value):
                fixed = repair(value, ref.get(key)[0])
            errors, warnings, origin = D.check_message(key, fixed, ref)
            if errors:
                failed.setdefault(key, "; ".join(errors))
                continue
            out[key] = fixed
            failed.pop(key, None)
            counts[name] += 1
            counts["checked:" + origin] += 1
            if fixed != value:
                report["repaired"].append({"section": section, "id": key, "from": value, "to": fixed})
            if warnings:
                report["warnings"].append({"section": section, "id": key, "warning": "; ".join(warnings)})
    for key in sorted(failed):
        report["dropped"].append({"section": section, "id": key, "reason": failed[key]})
    report["counts"][section] = dict(sorted(counts.items()))
    return out


def applicable(table, english, report):
    out = {}
    for key, (en, zh) in table.items():
        actual = english.get(key)
        if actual is not None and actual != en:
            report["stale_overrides"].append(key)
            continue
        out[key] = zh
    return out


def dumps(doc):
    def j(v):
        return json.dumps(v, ensure_ascii=False, separators=(",", ":"))

    def table(t):
        if not t:
            return "{}"
        return "{\n" + ",\n".join(j(k) + ":" + j(t[k]) for k in sorted(t)) + "\n}"

    return ('{"format":%d,"locale":%s,"source":%s,\n"base":%s,\n"dynamic":%s}\n'
            % (doc["format"], j(doc["locale"]), j(doc["source"]),
               table(doc["base"]), table(doc["dynamic"])))


NOTICE = """Third-party notices

claude-desktop-zh-cn
  Project:  https://github.com/{repo}
  Version:  {version}
  Commit:   {commit}
  License:  MIT, Copyright (c) 2025 javaht (see javaht-LICENSE.txt)

The Simplified Chinese strings in data/zh-Hans.json are taken from these
files in that project's resources directory:
{files}

Changes made for this plugin: the files were merged into one catalog,
invalid or incompatible messages were repaired or removed, dynamic messages
were also stored under the keys the app looks up, and {n_over} corrected and
{n_supp} additional translations were added (tools/dict_overrides.json).

Claude is a trademark of Anthropic; this project is unofficial.
"""


def write(path, data):
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    with open(path, "wb") as fh:
        fh.write(data)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", required=True, help=f"checkout of {REPO}")
    ap.add_argument("--ion", required=True, help="extracted ion-dist directory")
    ap.add_argument("--version", help="upstream release version (default: tag on the commit)")
    ap.add_argument("--commit", help="upstream commit (default: HEAD of --src)")
    ap.add_argument("--overrides", default=os.path.join(HERE, "dict_overrides.json"))
    ap.add_argument("--out", default=os.path.join(ROOT, "data", "zh-Hans.json"))
    ap.add_argument("--licenses", default=os.path.join(ROOT, "licenses"),
                    help="directory for the license and NOTICE ('' to skip)")
    ap.add_argument("--report", help="write a detailed JSON report here")
    ap.add_argument("--min-coverage", type=float, default=98.5)
    a = ap.parse_args(argv)
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    commit = a.commit or git_commit(a.src)
    version = a.version or git_tag(a.src, commit)
    if not version:
        raise SystemExit("no release tag found for this commit; pass --version")

    res = os.path.join(a.src, "resources")
    layers = []
    for f in BASE_FILES:
        p = os.path.join(res, f)
        if f == BASE_FILES[0] or os.path.exists(p):
            layers.append((f, D.load_json(p)))
    dyn_src = D.load_json(os.path.join(res, DYNAMIC_FILE))
    extra = D.load_json(a.overrides) if a.overrides else {}

    known = set(dyn_src) | set(extra.get("override", {})) | set(extra.get("supplement", {}))
    for _, t in layers:
        known.update(t)
    S = D.Sources(a.ion, known)

    report = {"counts": {}, "repaired": [], "dropped": [], "warnings": [], "stale_overrides": []}
    over = applicable(extra.get("override", {}), S.english, report)
    supp = applicable(extra.get("supplement", {}), S.english, report)
    base = merge([("override", over)] + layers + [("supplement", supp)], S.base_ref, report, "base")
    dynamic = merge([(DYNAMIC_FILE, dyn_src)], S.dynamic_ref, report, "dynamic")

    aliases = {}
    for key, (mid, _) in S.dynamic_map.items():
        if mid in dynamic:
            aliases[D.DYNAMIC_PREFIX + key] = dynamic[mid]
    if not S.dynamic_map:
        print("warning: dynamic key table not found in bundles; no dynamic: aliases written")

    doc = {"format": 1, "locale": "zh-Hans",
           "source": {"repo": REPO, "version": version, "commit": commit, "license": "MIT"},
           "base": base, "dynamic": {**dynamic, **aliases}}

    upstream = set().union(*(t for _, t in layers))
    cov = {"upstream_base": D.coverage(S.base, upstream),
           "base": D.coverage(S.base, base),
           "dynamic": D.coverage(S.dynamic, dynamic),
           "frame_shell": D.coverage(S.frame_shell, base)}
    report.update(coverage=cov, locale=S.locale, english_extracted=len(S.english),
                  dynamic_aliases=len(aliases),
                  missing_base=sorted(k for k in S.base if k not in base),
                  missing_dynamic=sorted(k for k in S.dynamic if k not in dynamic))

    data = dumps(doc).encode("utf-8")
    report["sha256"] = hashlib.sha256(data).hexdigest()
    report["bytes"] = len(data)
    if a.report:
        write(a.report, json.dumps(report, ensure_ascii=False, indent=1).encode("utf-8"))

    print(f"source        {REPO} {version} @ {commit}")
    print(f"english       {len(S.english)} messages extracted")
    for sec in ("base", "dynamic"):
        print(f"{sec:<13} " + ", ".join(f"{k}={v}" for k, v in report["counts"][sec].items()))
    print(f"aliases       {len(aliases)} dynamic: keys")
    print(f"repaired {len(report['repaired'])}, dropped {len(report['dropped'])}, "
          f"warnings {len(report['warnings'])}, stale overrides {len(report['stale_overrides'])}")
    for d in report["dropped"]:
        print(f"  dropped {d['section']} {d['id']}: {d['reason']}")
    for k, c in cov.items():
        print(f"coverage {k:<13} {D.fmt_cov(c)}")

    low = [k for k in ("base", "dynamic") if cov[k]["percent"] < a.min_coverage]
    if low:
        print(f"error: coverage below {a.min_coverage}% for {', '.join(low)}; nothing written")
        return 1

    write(a.out, data)
    print(f"wrote {a.out} ({len(data)} bytes, sha256 {report['sha256']})")
    if a.licenses:
        os.makedirs(a.licenses, exist_ok=True)
        shutil.copyfile(os.path.join(a.src, "LICENSE"), os.path.join(a.licenses, "javaht-LICENSE.txt"))
        used = [f for f, _ in layers if report["counts"]["base"].get(f)] + [DYNAMIC_FILE]
        write(os.path.join(a.licenses, "NOTICE"), NOTICE.format(
            repo=REPO, version=version, commit=commit,
            files="\n".join("  " + f for f in used),
            n_over=report["counts"]["base"].get("override", 0),
            n_supp=report["counts"]["base"].get("supplement", 0)).encode("utf-8"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
