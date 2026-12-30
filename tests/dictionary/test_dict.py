"""python -B tests/dictionary/test_dict.py"""
import contextlib
import io
import json
import os
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import build_dict as B  # noqa: E402
import dictlib as D  # noqa: E402
import validate_dict as V  # noqa: E402


def quiet(fn, *args):
    with contextlib.redirect_stdout(io.StringIO()):
        return fn(*args)


class Icu(unittest.TestCase):
    def test_valid(self):
        for s in ["plain", "a } b", "{a }", "it's '{x}'", "<b>{a}</b>", "<br/>", "1 < 2",
                  "{n, plural, offset:1 =0 {none} one {#} other {#}}",
                  "{s, select, a {A} other {B}}", "{n, number, ::compact-short}",
                  "{d, date, short}", "{n, selectordinal, other {#}}"]:
            D.parse_icu(s)

    def test_invalid(self):
        for s in ["{", "{a", "{}", "{a,}", "{a, bogus, other {x}}", "{n, plural, one {x}}",
                  "{s, select, a {x} a {y} other {z}}", "<b>x", "</b>", "<b>x</i>",
                  "{n, number,}", "{d, date, ::YYYY}"]:
            with self.assertRaises(D.IcuError, msg=s):
                D.parse_icu(s)

    def test_compare(self):
        cmp = lambda a, b: D.compare(D.shape_of(a), D.shape_of(b))  # noqa: E731
        self.assertTrue(cmp("{a}", "{b}")[0])
        self.assertTrue(cmp("x", "<b>x</b>")[0])
        self.assertTrue(cmp("{a}", "{a, date}")[0])
        self.assertEqual(cmp("{n, plural, one {#} other {#}}", "{n} 个"), ([], []))
        err, warn = cmp("{a}", "x")
        self.assertFalse(err)
        self.assertTrue(warn)

    def test_repair(self):
        src = D.shape_of("{count} {k, select, artifacts {A} other {B}} <link>x</link>")
        self.assertEqual(B.repair("{Count} {k, select, Artifacts {甲} other {乙}} <Link>丙</Link>", src),
                         "{count} {k, select, artifacts {甲} other {乙}} <link>丙</link>")
        self.assertEqual(B.repair("创建{Artifact} Artifact", None), "创建{artifact} Artifact")


class Build(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        t = self.t = self.tmp.name
        self.ids = {s: D.msg_id(s) for s in ["Hello {name}", "Save", "Open", "Close", "New thing"]}
        i = self.ids
        js = ('a({defaultMessage:"Hello {name}",id:"%s"});b(x,"Save","%s");'
              'c("k1","Open","%s","k2","Close","%s");d({id:"%s",defaultMessage:"New thing"});'
              'e({defaultMessage:"Forward",id:"YtDrN4SEK+"});'
              'var T={slug:w(g,{defaultMessage:"Fast mode",id:"AAAAAAAAAA"}),'
              '"Low":w(g,{defaultMessage:"Low",id:"BBBBBBBBBB"})};'
              'function M(e){let t={};for(let n in T){let r=T[n].props.id;r in e&&(t[z(n)]=e[r])}return t}'
              % (i["Hello {name}"], i["Save"], i["Open"], i["Close"], i["New thing"]))
        self.put("ion/assets/v1/shared-1.js", js)
        self.put("ion/i18n/ja-JP.json", {k: "x" for k in list(i.values()) + ["YtDrN4SEK+"]})
        self.put("ion/i18n/dynamic/en-US.json", {"AAAAAAAAAA": "Fast mode", "BBBBBBBBBB": "Low"})
        self.put("src/LICENSE", "MIT")
        self.put("src/resources/frontend-zh-CN.json", {
            i["Hello {name}"]: "你好 {Name}", i["Save"]: "{broken", i["Open"]: "{nope}",
            i["Close"]: "", "YtDrN4SEK+": "转发", "old0000000": "旧", "secret:abc": "隐藏"})
        self.put("src/resources/frontend-js-zh-CN.json", {i["Save"]: "保存", i["Close"]: "关闭"})
        self.put("src/resources/dynamic-zh-CN.json", {"AAAAAAAAAA": "快速模式", "BBBBBBBBBB": "低"})
        self.put("over.json", {"override": {"YtDrN4SEK+": ["Forward", "前进"], i["Save"]: ["Changed", "错"]},
                               "supplement": {i["New thing"]: ["New thing", "新东西"],
                                              i["Save"]: ["Save", "不用"]}})

    def tearDown(self):
        self.tmp.cleanup()

    def put(self, rel, data):
        p = os.path.join(self.t, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "w", encoding="utf-8") as fh:
            fh.write(data if isinstance(data, str) else json.dumps(data))
        return p

    def build(self, out="out.json", cov="80"):
        p = lambda r: os.path.join(self.t, r)  # noqa: E731
        return quiet(B.main, ["--src", p("src"), "--ion", p("ion"), "--version", "1.0",
                              "--commit", "a" * 40, "--overrides", p("over.json"), "--out", p(out),
                              "--licenses", p("lic"), "--report", p("rep.json"), "--min-coverage", cov])

    def test_build(self):
        self.assertEqual(self.build(), 0)
        doc = D.load_json(os.path.join(self.t, "out.json"))
        i = self.ids
        self.assertEqual(doc["base"], {i["Hello {name}"]: "你好 {name}", i["Save"]: "保存",
                                       i["Close"]: "关闭", i["New thing"]: "新东西",
                                       "YtDrN4SEK+": "前进", "old0000000": "旧"})
        self.assertEqual(doc["dynamic"]["dynamic:slug"], "快速模式")
        self.assertEqual(doc["dynamic"]["AAAAAAAAAA"], "快速模式")
        rep = D.load_json(os.path.join(self.t, "rep.json"))
        self.assertEqual(len(rep["dropped"]), 2)
        self.assertEqual(rep["stale_overrides"], [i["Save"]])
        self.assertTrue(os.path.exists(os.path.join(self.t, "lic", "NOTICE")))
        self.build("out2.json")
        with open(os.path.join(self.t, "out.json"), "rb") as a, open(os.path.join(self.t, "out2.json"), "rb") as b:
            self.assertEqual(a.read(), b.read())

        ion = os.path.join(self.t, "ion")
        good = os.path.join(self.t, "out.json")
        self.assertEqual(quiet(V.main, [good, "--ion", ion, "--min-coverage", "80"]), 0)
        self.assertEqual(quiet(V.main, [good, "--ion", ion]), 1)
        doc["base"][i["Save"]] = "{nope}"
        bad = self.put("bad.json", doc)
        self.assertEqual(quiet(V.main, [bad, "--ion", ion, "--min-coverage", "0"]), 1)

    def test_low_coverage_writes_nothing(self):
        self.assertEqual(self.build(cov="99"), 1)
        self.assertFalse(os.path.exists(os.path.join(self.t, "out.json")))

    def test_validator_rejects(self):
        for body in ["[]", "{", '{"format":1,"format":1}', "\ufeff{}"]:
            self.assertEqual(quiet(V.main, [self.put("v.json", body)]), 1)


@unittest.skipUnless(os.path.exists(V.DEFAULT), "dictionary not built")
class Shipped(unittest.TestCase):
    def test_shipped(self):
        self.assertEqual(quiet(V.main, [V.DEFAULT]), 0)
        base = D.load_json(V.DEFAULT)["base"]
        self.assertEqual(base["YtDrN4SEK+"], "前进")
        self.assertEqual(base["WATN+gDedS"], "转发")


if __name__ == "__main__":
    unittest.main()
