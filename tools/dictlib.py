"""Shared helpers for building and validating data/zh-Hans.json.

Standard library only. Contains:
  * an ICU MessageFormat parser that follows the grammar accepted by the
    intl-messageformat 11.x runtime bundled with Claude Desktop 20.x;
  * placeholder compatibility checks between a source and a translation;
  * extraction of English source messages from the extracted ion-dist bundles.
"""
import base64
import glob
import hashlib
import json
import os
import re

# --------------------------------------------------------------------------
# ICU MessageFormat
# --------------------------------------------------------------------------


class IcuError(ValueError):
    pass


_WS = frozenset("\t\n\v\f\r \x85\u200e\u200f\u2028\u2029")

# Unicode White_Space and Pattern_Syntax: characters that end an identifier.
_STOP_RANGES = (
    (0x09, 0x0D), (0x20, 0x2F), (0x3A, 0x40), (0x5B, 0x5E), (0x60, 0x60),
    (0x7B, 0x7E), (0x85, 0x85), (0xA0, 0xA7), (0xA9, 0xA9), (0xAB, 0xAC),
    (0xAE, 0xAE), (0xB0, 0xB1), (0xB6, 0xB6), (0xBB, 0xBB), (0xBF, 0xBF),
    (0xD7, 0xD7), (0xF7, 0xF7), (0x1680, 0x1680), (0x2000, 0x200B),
    (0x200E, 0x2029), (0x202F, 0x203E), (0x2041, 0x2053), (0x2055, 0x205F),
    (0x2190, 0x245F), (0x2500, 0x2775), (0x2794, 0x2BFF), (0x2E00, 0x2E7F),
    (0x3000, 0x3003), (0x3008, 0x3020), (0x3030, 0x3030), (0xFD3E, 0xFD3F),
    (0xFE45, 0xFE46),
)
_STOP = frozenset(chr(c) for lo, hi in _STOP_RANGES for c in range(lo, hi + 1))

_TAG_OPEN = re.compile(r"<([A-Za-z][A-Za-z0-9_.-]*)")
_TAG_CLOSE = re.compile(r"</([A-Za-z0-9_.-]+)")
_STYLE = re.compile(r"(?:[^}']|'[^']*')+")
_INT = re.compile(r"[+-]?[0-9]+")
_EXACT = re.compile(r"=[+-]?[0-9]+")
_SPECIAL = re.compile(r"[{<']")
_DATE_TOKEN = re.compile(
    r"(?:[Eec]{1,6}|G{1,5}|[Qq]{1,5}|(?:[yYur]+|U{1,5})|[ML]{1,5}|d{1,2}|D{1,3}|F|"
    r"[abB]{1,5}|[hkHK]{1,2}|w{1,2}|W|m{1,2}|s{1,2}|[zZOvVxX]{1,4})")


def _check_skeleton(kind, skel):
    if not skel:
        raise IcuError("empty skeleton")
    if kind == "number":
        for tok in re.split(r"[\t-\r \x85\u200e\u200f\u2028\u2029]", skel):
            if not tok:
                continue
            stem, *opts = tok.split("/")
            if any(not o for o in opts):
                raise IcuError("bad number skeleton")
            if stem in ("currency", "measure-unit", "unit") and not opts:
                raise IcuError("number skeleton needs an option")
            if stem == "integer-width" and (not opts or len(opts) > 1
                                            or re.search(r"#+0|^(?!.*\*0).*0", opts[0])):
                raise IcuError("bad integer-width")
            if re.match(r"E", stem) and not re.fullmatch(r"EE?(?:\+[!?])?0+", stem):
                raise IcuError("bad scientific skeleton")
            if re.fullmatch(r"[rs]", stem) or re.fullmatch(r"\+?[rs]?", stem):
                raise IcuError("bad precision skeleton")
        return
    skel = re.sub(r"'[^']*'", "", skel)
    for m in _DATE_TOKEN.finditer(skel):
        t = m.group(0)
        if t[0] in "YuUrqQwWDFbBZOvVXx" or (t[0] in "ec" and len(t) < 4):
            raise IcuError("unsupported date skeleton " + t)


class _Parser:
    def __init__(self, s):
        self.s = s
        self.i = 0
        self.n = len(s)

    def peek(self, k=0):
        j = self.i + k
        return self.s[j] if j < self.n else ""

    def fail(self, msg):
        raise IcuError(f"{msg} at {self.i}")

    def ws(self):
        while self.i < self.n and self.s[self.i] in _WS:
            self.i += 1

    def eat(self, tok):
        self.ws()
        if self.s.startswith(tok, self.i):
            self.i += len(tok)
            return True
        return False

    def need(self, tok):
        if not self.eat(tok):
            self.fail(f"expected {tok!r}")

    def match(self, rx):
        m = rx.match(self.s, self.i)
        if m:
            self.i = m.end()
        return m

    def ident(self):
        self.ws()
        j = self.i
        while j < self.n and self.s[j] not in _STOP:
            j += 1
        if j == self.i:
            return None
        out, self.i = self.s[self.i:j], j
        return out

    def message(self, nested, plural):
        out, buf = [], []
        s = self.s

        def flush():
            if buf:
                out.append(("lit", "".join(buf)))
                buf.clear()

        while self.i < self.n:
            c = s[self.i]
            if c == "{":
                flush()
                self.i += 1
                out.append(self.argument())
                self.need("}")
            elif c == "}":
                if nested:
                    break
                buf.append(c)
                self.i += 1
            elif c == "#":
                if plural:
                    flush()
                    out.append(("pound",))
                else:
                    buf.append(c)
                self.i += 1
            elif c == "'":
                nxt = self.peek(1)
                if nxt and (nxt in "{}<>" or (plural and nxt == "#")):
                    self.i += 1
                    while self.i < self.n:
                        d = s[self.i]
                        if d == "'":
                            if self.peek(1) == "'":
                                buf.append("'")
                                self.i += 2
                                continue
                            self.i += 1
                            break
                        buf.append(d)
                        self.i += 1
                else:
                    buf.append("'")
                    self.i += 2 if nxt == "'" else 1
            elif c == "<" and self.peek(1) and (self.peek(1) == "/" or
                                                ("a" <= self.peek(1).lower() <= "z"
                                                 and self.peek(1).isascii())):
                m = self.match(_TAG_OPEN)
                if not m:
                    if nested:
                        break
                    self.fail("unexpected closing tag")
                name = m.group(1)
                self.ws()
                if s.startswith("/>", self.i):
                    self.i += 2
                    buf.append(f"<{name}/>")
                    continue
                if self.peek() != ">":
                    self.fail("bad tag")
                self.i += 1
                flush()
                kids = self.message(True, plural)
                m = self.match(_TAG_CLOSE)
                if not m or m.group(1) != name:
                    self.fail(f"unclosed tag <{name}>")
                self.need(">")
                out.append(("tag", name, kids))
            else:
                buf.append(c)
                self.i += 1
        flush()
        return out

    def options(self, plural):
        opts = {}
        while True:
            key = self.ident()
            if key is None and plural:
                m = self.match(_EXACT)
                key = m.group(0) if m else None
            if key is None:
                break
            if key in opts:
                self.fail("duplicate option " + key)
            self.need("{")
            opts[key] = self.message(True, plural)
            self.need("}")
        if "other" not in opts:
            self.fail("missing 'other' option")
        return opts

    def argument(self):
        name = self.ident()
        if name is None:
            self.fail("expected argument name")
        if not self.eat(","):
            return ("arg", name)
        kind = self.ident()
        if kind in ("number", "date", "time"):
            style = None
            if self.eat(","):
                self.ws()
                m = self.match(_STYLE)
                style = m.group(0).rstrip() if m else ""
                if not style:
                    self.fail("expected style")
                if style.startswith("::"):
                    _check_skeleton(kind, style[2:].strip())
            return (kind, name, style)
        self.need(",")
        if kind == "select":
            return ("select", name, self.options(False))
        offset = 0
        if self.eat("offset:"):
            self.ws()
            m = self.match(_INT)
            if not m:
                self.fail("bad offset")
            offset = int(m.group(0))
        opts = self.options(True)
        if kind not in ("plural", "selectordinal"):
            self.fail(f"unknown argument type {kind!r}")
        return (kind, name, opts, offset)


def parse_icu(s):
    if not _SPECIAL.search(s):
        return [("lit", s)] if s else []
    p = _Parser(s)
    ast = p.message(False, False)
    if p.i < p.n:
        p.fail("trailing input")
    return ast


class Shape:
    """What a message needs from its caller."""
    __slots__ = ("args", "tags", "selects", "styles")

    def __init__(self, ast):
        self.args = {}      # name -> set of kinds
        self.tags = set()
        self.selects = {}   # name -> set of options
        self.styles = set()
        self._walk(ast)

    def _walk(self, ast):
        for node in ast:
            k = node[0]
            if k in ("lit", "pound"):
                continue
            if k == "tag":
                self.tags.add(node[1])
                self._walk(node[2])
                continue
            self.args.setdefault(node[1], set()).add(k)
            if k in ("number", "date", "time"):
                if node[2]:
                    self.styles.add((node[1], k, node[2]))
            elif k != "arg":
                if k == "select":
                    self.selects.setdefault(node[1], set()).update(node[2])
                for sub in node[2].values():
                    self._walk(sub)


_SAFE_STYLES = {"number": {"integer", "percent"},
                "date": {"short", "medium", "long", "full"},
                "time": {"short", "medium", "long", "full"}}


def shape_of(s):
    return Shape(parse_icu(s))


def check_standalone(shape):
    """Problems that break formatting regardless of the source message."""
    for name, kind, style in sorted(shape.styles):
        if kind == "number" and style == "currency":
            return f"{{{name}, number, currency}} has no currency code"
    return None


def compare(src, dst):
    """Return (errors, warnings) for using dst where src is expected.

    errors break react-intl formatting; warnings only lose information.
    """
    errors, warnings = [], []
    extra = sorted(set(dst.args) - set(src.args))
    if extra:
        errors.append("unknown placeholder " + ", ".join("{%s}" % a for a in extra))
    extra_t = sorted(dst.tags - src.tags)
    if extra_t:
        errors.append("unknown tag " + ", ".join(f"<{t}>" for t in extra_t))
    for name in sorted(set(dst.args) & set(src.args)):
        for kind in ("date", "time"):
            if kind in dst.args[name] and not ({"date", "time"} & src.args[name]):
                errors.append(f"{{{name}}} used as {kind}")
        if "number" in dst.args[name] and ({"date", "time"} & src.args[name]):
            errors.append(f"{{{name}}} used as number")
    for st in sorted(dst.styles - src.styles):
        name, kind, style = st
        if style not in _SAFE_STYLES[kind]:
            errors.append(f"{{{name}, {kind}, {style}}} not in source")
    missing = sorted(set(src.args) - set(dst.args))
    if missing:
        warnings.append("missing placeholder " + ", ".join("{%s}" % a for a in missing))
    missing_t = sorted(src.tags - dst.tags)
    if missing_t:
        warnings.append("missing tag " + ", ".join(f"<{t}>" for t in missing_t))
    for name in sorted(set(dst.selects) & set(src.selects)):
        lost = sorted(src.selects[name] - dst.selects[name])
        if lost:
            warnings.append(f"select {{{name}}} lacks " + ", ".join(lost))
    return errors, warnings


def merge_shapes(shapes):
    """Union of several reference shapes (used when English is unavailable)."""
    out = Shape([])
    for sh in shapes:
        for k, v in sh.args.items():
            out.args.setdefault(k, set()).update(v)
        out.tags |= sh.tags
        out.styles |= sh.styles
        for k, v in sh.selects.items():
            out.selects.setdefault(k, set()).update(v)
    return out


# --------------------------------------------------------------------------
# JS string literals
# --------------------------------------------------------------------------

STR = r"""(?:"(?:[^"\\\n]|\\[\s\S])*"|'(?:[^'\\\n]|\\[\s\S])*'|`(?:[^`\\$]|\\[\s\S]|\$(?!\{))*`)"""
_ESC = re.compile(r"\\(u\{[0-9a-fA-F]+\}|u[0-9a-fA-F]{4}|x[0-9a-fA-F]{2}|\r\n|[\s\S])")
_SIMPLE = {"n": "\n", "t": "\t", "r": "\r", "b": "\b", "f": "\f", "v": "\v", "0": "\0",
           "\n": "", "\r": "", "\r\n": "", "\u2028": "", "\u2029": ""}


def _unesc(m):
    e = m.group(1)
    if len(e) > 1 and e[0] in "ux":
        return chr(int(e[1:].strip("{}"), 16))
    return _SIMPLE.get(e, e)


def js_str(lit):
    body = lit[1:-1]
    if "\\" not in body:
        return body
    out = _ESC.sub(_unesc, body)
    if any("\ud800" <= c <= "\udfff" for c in out):
        out = out.encode("utf-16", "surrogatepass").decode("utf-16", "replace")
    return out


def msg_id(text):
    """formatjs id: first 10 chars of base64(sha512(message))."""
    return base64.b64encode(hashlib.sha512(text.encode("utf-8")).digest()).decode()[:10]


# --------------------------------------------------------------------------
# Extraction
# --------------------------------------------------------------------------

_ID = r'"([^"\\\n]{1,120})"'
_HASH_ID = re.compile(r"[A-Za-z0-9+/]{10}\Z")
_DESC = r"(?:,description:" + STR + r")?"
_OBJ1 = re.compile(r"defaultMessage:(" + STR + r")" + _DESC + r",id:" + _ID)
_OBJ2 = re.compile(r"[{,]id:" + _ID + _DESC + r",defaultMessage:(" + STR + r")")
# defaultMessage:"..",values:{...},id:".."
_OBJ3 = re.compile(r"defaultMessage:(" + STR + r"),values:\{")
_OBJ3_TAIL = re.compile(r",id:" + _ID)
_IDLIT = re.compile(r'(?<=[,=])"([^"\\\s]{3,80})"(?=[,)\]};])')

_ASSIGN = re.compile(r"([A-Za-z_$][\w$]*)=$")
_IDENT = r"[A-Za-z_$][\w$]*"
_CALL_HEAD = re.compile(r"(?<![\w$.])(" + _IDENT + r")\((?=[\"'`])")
_FIRST_ARG = re.compile(STR)
_NEXT_ARG = re.compile(r",(" + STR + r")")


def _prev_literal(s, end):
    """Start index of the string literal that ends just before `end`, or -1."""
    if end < 2:
        return -1
    q = s[end - 1]
    if q not in "\"'`":
        return -1
    j = end - 1
    while True:
        j = s.rfind(q, 0, j)
        if j < 0:
            return -1
        k = j - 1
        while k >= 0 and s[k] == "\\":
            k -= 1
        if (j - 1 - k) % 2 == 0:
            return j


def _looks_like_id(k):
    if not _HASH_ID.match(k):
        return False
    return (any(c.isdigit() or c in "+/" for c in k)
            or (any(c.isupper() for c in k[1:]) and any(c.islower() for c in k)))


def _hashed(k, v):
    return bool(_HASH_ID.match(k)) and msg_id(v) == k


def _callee(s, pos):
    """(callee, index) when the literal at `pos` is argument 0 or 1 of a call."""
    idx = 0
    i = pos
    while i > 0:
        c = s[i - 1]
        if c == "(":
            j = i - 1
            while j > 0 and (s[j - 1].isalnum() or s[j - 1] in "_$"):
                j -= 1
            return (s[j:i - 1], idx) if j < i - 1 else None
        if c != "," or idx > 0:
            return None
        j = i - 1
        while j > 0 and (s[j - 1].isalnum() or s[j - 1] in "_$."):
            j -= 1
        if j == i - 1:
            return None
        i = j
        idx += 1
    return None


def _close_brace(s, i, limit=3000):
    depth = 0
    end = min(len(s), i + limit)
    while i < end:
        c = s[i]
        if c in "\"'":
            m = _FIRST_ARG.match(s, i)
            if m:
                i = m.end()
                continue
        elif c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0:
                return i
        i += 1
    return -1


def _hoisted(s, start, after):
    """Resolve a="text",[b="description",]c="id" followed by a use of a and c."""
    am = _ASSIGN.search(s, max(0, start - 12), start)
    if not am:
        return None
    idv = re.escape(am.group(1))
    window = s[after:after + 4000]
    end = am.start() - 1
    for _ in range(2):
        if end < 0 or s[end] != ",":
            return None
        st = _prev_literal(s, end)
        if st < 0:
            return None
        bm = _ASSIGN.search(s, max(0, st - 12), st)
        if not bm:
            return None
        mv = re.escape(bm.group(1))
        use = (r"[\w$]\(" + _IDENT + "," + mv + "," + idv + r"[,)]|defaultMessage:" + mv
               + r",(?:[A-Za-z]+:" + _IDENT + r",)*id:" + idv + r"[,}]")
        if re.search(use, window):
            return js_str(s[st:end])
        end = bm.start() - 1
    return None


def extract_english(ion_dir, known_ids):
    """Return {id: english} for the messages embedded in ion_dir/assets.

    Recognised shapes: {defaultMessage,id} objects, helper calls
    f(x,"text","id"), f("text","id"), f("key","text","id",...) and
    React-compiler hoisted assignments a="text",b="id".
    """
    files = sorted(glob.glob(os.path.join(ion_dir, "assets", "**", "*.js"), recursive=True))
    strong, weak = {}, {}
    candidates = []          # (callee, index, id, text)
    trusted = {}             # (callee, index) -> number of hash-verified hits

    def add(table, k, v):
        if k:
            table.setdefault(k, v)

    def is_id(k):
        return k in known_ids or _looks_like_id(k)

    for f in files:
        with open(f, encoding="utf-8", errors="replace", newline="") as fh:
            s = fh.read()
        if "defaultMessage:" in s:
            for m in _OBJ1.finditer(s):
                add(strong, m.group(2), js_str(m.group(1)))
            for m in _OBJ2.finditer(s):
                add(strong, m.group(1), js_str(m.group(2)))
            for m in _OBJ3.finditer(s):
                end = _close_brace(s, m.end() - 1)
                t = _OBJ3_TAIL.match(s, end + 1) if end > 0 else None
                if t:
                    add(strong, t.group(1), js_str(m.group(1)))

        # f("key","text","id","key","text","id",...)
        for m in _CALL_HEAD.finditer(s):
            a = _FIRST_ARG.match(s, m.end())
            if not a:
                continue
            args, pos = [a.group(0)], a.end()
            while True:
                a = _NEXT_ARG.match(s, pos)
                if not a:
                    break
                args.append(a.group(1))
                pos = a.end()
                if len(args) == 3 and not is_id(args[2][1:-1]):
                    break
            if len(args) < 3 or len(args) % 3 or s[pos:pos + 1] != ")":
                continue
            trip = [(js_str(args[t + 2]), js_str(args[t + 1])) for t in range(0, len(args), 3)]
            if not all(is_id(k) for k, _ in trip):
                continue
            hits = sum(_hashed(k, v) for k, v in trip)
            known = sum(k in known_ids for k, _ in trip)
            key = (m.group(1), 3)
            if hits:
                trusted[key] = trusted.get(key, 0) + hits
            for k, v in trip:
                if hits or (known == len(trip) and len(trip) > 1):
                    add(strong, k, v)
                elif k in known_ids:
                    candidates.append((key, k, v))

        for m in _IDLIT.finditer(s):
            k = m.group(1)
            if k in strong:
                continue
            known = k in known_ids
            if not known and not _looks_like_id(k):
                continue
            sep = m.start() - 1
            if s[sep] == ",":
                st = _prev_literal(s, sep)
                if st < 0:
                    continue
                lit = s[st:sep]
                if lit[0] == "`" and "${" in lit:
                    continue
                c = _callee(s, st)
                if not c:
                    continue
                v = js_str(lit)
                if _hashed(k, v):
                    trusted[c] = trusted.get(c, 0) + 1
                    add(strong, k, v)
                elif known:
                    candidates.append((c, k, v))
            elif known and k not in weak:
                v = _hoisted(s, m.start(), m.end())
                if v is not None:
                    add(strong if _hashed(k, v) else weak, k, v)

    for c, k, v in candidates:
        n = trusted.get(c, 0)
        if n:
            add(strong, k, v)
        elif c[1] == 1:
            add(weak, k, v)
    for k, v in weak.items():
        strong.setdefault(k, v)
    return strong


_DYN_FN = re.compile(
    r"function [\w$]+\(([\w$]+)\)\{let ([\w$]+)=\{\};for\(let ([\w$]+) in ([\w$]+)\)\{"
    r"let ([\w$]+)=\4\[\3\](?:\.props)?\.id;\5 in \1&&\(\2\[[\w$]+\(\3\)\]=\1\[\5\]\)\}")
_DYN_ITEM = re.compile(
    r"[{,](" + _IDENT + r"|" + STR + r"):(?:[\w$]+\([\w$]+,)?\{defaultMessage:(" + STR
    + r")" + _DESC + r",id:" + _ID + r"\}\)?")


def extract_dynamic_map(ion_dir):
    """{key: (id, english)} from the table the app uses to turn dynamic
    catalog ids into the `dynamic:<key>` messages its UI looks up."""
    files = sorted(glob.glob(os.path.join(ion_dir, "assets", "**", "*.js"), recursive=True))
    files.sort(key=lambda f: not os.path.basename(f).startswith("shared-"))
    for f in files:
        with open(f, encoding="utf-8", errors="replace", newline="") as fh:
            s = fh.read()
        if "dynamic i18n" not in s and ".props.id;" not in s:
            continue
        m = _DYN_FN.search(s)
        if not m:
            continue
        for h in re.finditer(r"(?<![\w$.])" + re.escape(m.group(4)) + r"=\{", s):
            out, pos = {}, h.end() - 1
            while True:
                it = _DYN_ITEM.match(s, pos)
                if not it:
                    break
                key = it.group(1)
                if key[0] in "\"'`":
                    key = js_str(key)
                out[key] = (it.group(3), js_str(it.group(2)))
                pos = it.end()
            if out and s[pos:pos + 1] == "}":
                return out
    return {}


DYNAMIC_PREFIX = "dynamic:"


def load_json(path):
    with open(path, encoding="utf-8") as fh:
        return json.load(fh)


def official_catalogs(ion_dir):
    """{locale: base catalog merged with the frame-shell catalog}."""
    out = {}
    root = os.path.join(ion_dir, "i18n")
    for f in sorted(glob.glob(os.path.join(root, "*.json"))):
        loc = os.path.basename(f)[:-5]
        cat = dict(load_json(f))
        fs = os.path.join(root, "frame-shell", loc + ".json")
        if os.path.exists(fs):
            for k, v in load_json(fs).items():
                cat.setdefault(k, v)
        out[loc] = cat
    return out


class Reference:
    """Expected message shapes: English when known, else official catalogs."""

    def __init__(self, english, catalogs):
        self.english = english
        self.catalogs = [c for _, c in sorted(catalogs.items())]
        self._cache = {}

    def get(self, key):
        """(shape or None, origin); origin is en, official, raw or none."""
        res = self._cache.get(key)
        if res is not None:
            return res
        res = (None, "none")
        en = self.english.get(key)
        if en is not None:
            try:
                res = (shape_of(en), "en")
            except IcuError:
                res = (None, "raw")
        else:
            shapes = []
            for c in self.catalogs:
                v = c.get(key)
                if isinstance(v, str):
                    try:
                        shapes.append(shape_of(v))
                    except IcuError:
                        pass
            if shapes:
                res = (merge_shapes(shapes), "official")
        self._cache[key] = res
        return res


def check_message(key, value, ref):
    """Validate one translation. Returns (errors, warnings, origin)."""
    if not key:
        return ["empty id"], [], "none"
    if not isinstance(value, str):
        return ["value is not a string"], [], "none"
    try:
        value.encode("utf-8")
    except UnicodeEncodeError:
        return ["invalid unicode"], [], "none"
    src, origin = ref.get(key)
    if not value.strip():
        en = ref.english.get(key)
        # The app disables fallbackOnEmptyString, so this would render blank.
        if en is None or en.strip() or (value == "" and en != ""):
            return ["empty value"], [], origin
    try:
        dst = shape_of(value)
    except IcuError as e:
        return ["ICU syntax: " + str(e)], [], origin
    problem = check_standalone(dst)
    if problem:
        return [problem], [], origin
    if src is None:
        return [], [], origin
    errors, warnings = compare(src, dst)
    return errors, warnings, origin


class Sources:
    """Reference data taken from an extracted ion-dist directory."""

    def __init__(self, ion_dir, known_ids=()):
        root = os.path.join(ion_dir, "i18n")
        self.ion_dir = ion_dir
        self.catalogs = official_catalogs(ion_dir)
        if not self.catalogs:
            raise SystemExit(f"no official catalogs under {root}")
        self.locale = "ja-JP" if "ja-JP" in self.catalogs else sorted(self.catalogs)[0]
        self.base = load_json(os.path.join(root, self.locale + ".json"))
        fs = os.path.join(root, "frame-shell", self.locale + ".json")
        self.frame_shell = load_json(fs) if os.path.exists(fs) else {}
        dyn_dir = os.path.join(root, "dynamic")
        dyn_cats = {os.path.basename(f)[:-5]: load_json(f)
                    for f in sorted(glob.glob(os.path.join(dyn_dir, "*.json")))}
        self.dynamic = dyn_cats.get("en-US") or dyn_cats.get(self.locale) or {}

        known = set(known_ids) | set(self.dynamic)
        for c in self.catalogs.values():
            known.update(c)
        self.english = extract_english(ion_dir, known)
        self.dynamic_map = extract_dynamic_map(ion_dir)

        dyn_en = dict(self.english)
        dyn_en.update({k: v for k, v in dyn_cats.get("en-US", {}).items() if isinstance(v, str)})
        for key, (mid, en) in self.dynamic_map.items():
            dyn_en[DYNAMIC_PREFIX + key] = dyn_en.get(mid, en)
        base_en = {k: v for k, v in dyn_cats.get("en-US", {}).items() if isinstance(v, str)}
        base_en.update(self.english)
        self.base_ref = Reference(base_en, self.catalogs)
        self.dynamic_ref = Reference(dyn_en, dyn_cats)


def coverage(keys, have):
    total = len(keys)
    hit = sum(1 for k in keys if k in have)
    return {"covered": hit, "total": total, "missing": total - hit,
            "percent": round(100.0 * hit / total, 3) if total else 100.0}


def fmt_cov(c):
    return f"{c['covered']}/{c['total']} ({c['percent']:.2f}%, {c['missing']} missing)"