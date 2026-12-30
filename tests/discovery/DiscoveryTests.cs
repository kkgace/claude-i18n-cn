using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ClaudeI18n;

static class DiscoveryTests
{
    static int passed, failed, skipped;
    static string fixtures, work, verifier;
    static int seq;
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    const string Shape = "(e,t)=>({messages:{},messagesLocale:null,setLocaleOverride:n=>e({messagesLocale:n})})";
    const string Store = "var st=mk(" + Shape + ");";

    static int Main(string[] args)
    {
        Console.OutputEncoding = Utf8;
        string here = args.Length > 0 ? args[0] : ".";
        fixtures = Path.Combine(here, "fixtures");
        verifier = Path.Combine(here, "verify-export.mjs");
        work = Path.Combine(Path.GetTempPath(), "disc-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(work);
        string saved = Environment.GetEnvironmentVariable("CLAUDE_I18N_APPDIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", null);
            Run("install", InstallTests);
            Run("fixtures", FixtureTests);
            Run("shapes", ShapeTests);
            Run("exports", ExportTests);
            Run("lexer", LexerTests);
            Run("search order", OrderTests);
            Run("unwrap", UnwrapTests);
            Run("asar", AsarTests);
            Run("locales", LocaleTests);
            Run("real install", RealTests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", saved);
            try { Directory.Delete(work, true); } catch (Exception) { }
        }
        Console.WriteLine(passed + " passed, " + failed + " failed, " + skipped + " skipped");
        return failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- helpers

    static void Run(string name, Action a)
    {
        Console.WriteLine("== " + name);
        try { a(); }
        catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + " threw " + e); }
    }

    static void Check(bool ok, string what)
    {
        if (ok) { passed++; Console.WriteLine("ok   " + what); }
        else { failed++; Console.WriteLine("FAIL " + what); }
    }

    static void Eq(object want, object got, string what)
    {
        bool ok = Equals(want, got);
        Check(ok, ok ? what : what + " (want <" + (want ?? "null") + ">, got <" + (got ?? "null") + ">)");
    }

    static void Throws(Action a, string what)
    {
        try { a(); Check(false, what + " (no exception)"); }
        catch (DiscoveryException e)
        {
            bool zh = false;
            foreach (char c in e.Message) if (c >= 0x4e00 && c <= 0x9fff) { zh = true; break; }
            Check(zh, what + (zh ? "" : " (message not Chinese: " + e.Message + ")"));
        }
        catch (Exception e) { Check(false, what + " (wrong exception " + e.GetType().Name + ")"); }
    }

    static string NewDir()
    {
        string d = Path.Combine(work, "d" + (++seq));
        Directory.CreateDirectory(d);
        return d;
    }

    static void Put(string root, string rel, string text) { Put(root, rel, Utf8.GetBytes(text)); }

    static void Put(string root, string rel, byte[] data)
    {
        string f = Path.Combine(root, rel.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(f));
        File.WriteAllBytes(f, data);
    }

    static string Mod(string js)
    {
        string d = NewDir();
        Put(d, "assets/v1/shared-0-t.js", js);
        return d;
    }

    static void Finds(string js, string want, string what)
    {
        try { Eq(want, Discovery.FindLocaleStore(Mod(js)).StoreExport, what); }
        catch (Exception e) { Check(false, what + " threw " + e.Message); }
    }

    static void Rejects(string js, string what)
    {
        string d = Mod(js);
        Throws(delegate { Discovery.FindLocaleStore(d); }, what);
    }

    static string Sha(byte[] b)
    {
        using (SHA256 s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(b)).Replace("-", "").ToLowerInvariant();
    }

    static void Verify(string dist, LocaleStoreInfo i, string what)
    {
        ProcessStartInfo psi = new ProcessStartInfo("node", "--experimental-vm-modules --no-warnings \"" + verifier + "\" \"" + dist + "\" " +
            i.StoreExport + " " + (i.UnwrapExport ?? "-") + " " + i.ModuleSha256 + " " + i.ModuleUrl);
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        Process p;
        try { p = Process.Start(psi); }
        catch (Exception) { skipped++; Console.WriteLine("skip " + what + " (node not available)"); return; }
        var err = p.StandardError.ReadToEndAsync();
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Console.WriteLine("     " + o.Trim().Replace("\n", "\n     "));
        Check(p.ExitCode == 0, what + (p.ExitCode == 0 ? "" : ": " + err.Result));
    }

    // ---------------------------------------------------------------- asar writer

    sealed class Node
    {
        public SortedDictionary<string, Node> Kids = new SortedDictionary<string, Node>(StringComparer.Ordinal);
        public byte[] Data;
    }

    static byte[] Asar(IDictionary<string, byte[]> files)
    {
        Node root = new Node();
        foreach (KeyValuePair<string, byte[]> kv in files)
        {
            Node n = root;
            foreach (string part in kv.Key.Split('/'))
            {
                Node c;
                if (!n.Kids.TryGetValue(part, out c)) { c = new Node(); n.Kids[part] = c; }
                n = c;
            }
            n.Data = kv.Value;
        }
        MemoryStream body = new MemoryStream();
        StringBuilder sb = new StringBuilder();
        WriteNode(root, sb, body);
        return Pack(sb.ToString(), body.ToArray());
    }

    static void WriteNode(Node n, StringBuilder sb, MemoryStream body)
    {
        if (n.Data != null)
        {
            sb.Append("{\"size\":" + n.Data.Length + ",\"offset\":\"" + body.Length + "\",\"integrity\":{\"algorithm\":\"SHA256\",\"hash\":\"" + Sha(n.Data) + "\",\"blockSize\":4194304,\"blocks\":[\"x\"]}}");
            body.Write(n.Data, 0, n.Data.Length);
            return;
        }
        sb.Append("{\"files\":{");
        bool first = true;
        foreach (KeyValuePair<string, Node> kv in n.Kids)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("\"" + kv.Key + "\":");
            WriteNode(kv.Value, sb, body);
        }
        sb.Append("}}");
    }

    static byte[] Pack(string json, byte[] body)
    {
        byte[] j = Utf8.GetBytes(json);
        int padded = (j.Length + 3) & ~3;
        MemoryStream m = new MemoryStream();
        BinaryWriter w = new BinaryWriter(m);
        w.Write(4); w.Write(8 + padded); w.Write(4 + padded); w.Write(j.Length);
        w.Write(j); w.Write(new byte[padded - j.Length]); w.Write(body);
        w.Flush();
        return m.ToArray();
    }

    static Dictionary<string, byte[]> ReadTree(string root)
    {
        Dictionary<string, byte[]> d = new Dictionary<string, byte[]>();
        root = Path.GetFullPath(root).TrimEnd('\\');
        foreach (string f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            d[f.Substring(root.Length + 1).Replace('\\', '/')] = File.ReadAllBytes(f);
        return d;
    }

    static string AsarFile(byte[] data)
    {
        string d = NewDir();
        Put(d, "ion-dist.asar", data);
        return Path.Combine(d, "ion-dist.asar");
    }

    // ---------------------------------------------------------------- install

    static string FakeApp(string dir, bool asar)
    {
        Put(dir, "claude.exe", "MZ");
        if (asar) Put(dir, "resources/ion-dist.asar", "x");
        else Put(dir, "resources/ion-dist/index.html", "<html></html>");
        return dir;
    }

    static Discovery.Package FakePkg(string root, string full, string publisher)
    {
        string r = Path.Combine(root, full);
        FakeApp(Path.Combine(r, "app"), true);
        Put(r, "AppxManifest.xml", "<?xml version=\"1.0\"?><Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
            "<Identity Name=\"Claude\" Publisher=\"" + publisher + "\"/><Applications>" +
            "<Application Id=\"Helper\" Executable=\"app\\resources\\h.exe\"/><Application Id=\"Main\" Executable=\"app\\Claude.exe\"/></Applications></Package>");
        Discovery.Package p = new Discovery.Package();
        p.FullName = full; p.Root = r;
        return p;
    }

    static void InstallTests()
    {
        string root = NewDir(), local = NewDir();
        List<Discovery.Package> none = new List<Discovery.Package>();
        Throws(delegate { Discovery.FindInstallIn(none, local); }, "nothing installed");

        string sq = Path.Combine(local, "AnthropicClaude");
        Put(sq, "app-1.0.0/claude.exe", "MZ");
        Throws(delegate { Discovery.FindInstallIn(none, local); }, "only stale legacy dir");
        FakeApp(Path.Combine(sq, "app-9.1.0"), true);
        FakeApp(Path.Combine(sq, "app-10.2.3"), false);
        Put(sq, "app-11.0.0/claude.exe", "MZ");
        ClaudeInstall c = Discovery.FindInstallIn(none, local);
        Eq(Path.Combine(sq, "app-10.2.3"), c.AppDir, "legacy picks newest complete app-*");
        Eq("10.2.3", c.Version, "legacy version");
        Eq(null, c.AppUserModelId, "legacy has no AUMID");
        Eq(Path.Combine(c.AppDir, "resources", "ion-dist"), c.IonDistPath, "unpacked ion-dist dir");
        Eq(Path.Combine(c.AppDir, "claude.exe"), c.ExePath, "legacy exe");

        List<Discovery.Package> pk = new List<Discovery.Package>();
        pk.Add(FakePkg(root, "Claude_9.0.0.0_x64__pzs8sxrjxfjjc", "CN=Anthropic, PBC"));
        pk.Add(FakePkg(root, "Claude_20.1.0.0_x64__pzs8sxrjxfjjc", "CN=Anthropic, PBC"));
        pk.Add(FakePkg(root, "Claude_30.0.0.0_neutral_split.scale-100_pzs8sxrjxfjjc", "CN=Anthropic, PBC"));
        pk.Add(FakePkg(root, "ClaudeClone_40.0.0.0_x64__aaaaaaaaaaaaa", "CN=Someone"));
        Discovery.Package gone = new Discovery.Package();
        gone.FullName = "Claude_50.0.0.0_x64__pzs8sxrjxfjjc"; gone.Root = Path.Combine(root, "missing");
        pk.Add(gone);
        c = Discovery.FindInstallIn(pk, local);
        Eq("20.1.0.0", c.Version, "MSIX preferred, newest main package");
        Eq("Claude_pzs8sxrjxfjjc!Main", c.AppUserModelId, "AUMID from manifest");
        Eq(Path.Combine(pk[1].Root, "app"), c.AppDir, "MSIX app dir");
        Eq(Path.Combine(c.AppDir, "claude.exe"), c.ExePath, "exe keeps on-disk casing");
        Check(c.IonDistPath.EndsWith("\\resources\\ion-dist.asar"), "MSIX asar path");

        List<Discovery.Package> store = new List<Discovery.Package>();
        store.Add(FakePkg(root, "AnthropicPBC.Claude_2.0.0.0_x64__fnn82j28hfe8t", "CN=X"));
        Eq("AnthropicPBC.Claude_fnn82j28hfe8t!Main", Discovery.FindInstallIn(store, local).AppUserModelId, "store family");
        List<Discovery.Package> renamed = new List<Discovery.Package>();
        renamed.Add(FakePkg(root, "Claude.Next_3.0.0.0_arm64__bbbbbbbbbbbbb", "CN=Anthropic, PBC"));
        Eq("Claude.Next_bbbbbbbbbbbbb!Main", Discovery.FindInstallIn(renamed, local).AppUserModelId, "renamed Anthropic package");

        string app = FakeApp(Path.Combine(NewDir(), "app-7.8.9"), true);
        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", app + "\\");
        c = Discovery.FindInstall();
        Eq(app, c.AppDir, "override app dir");
        Eq("7.8.9", c.Version, "override version from dir name");
        Eq(null, c.AppUserModelId, "override unpackaged");

        string bare = NewDir();
        Put(bare, "resources/ion-dist/index.html", "");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", bare);
        Eq(Path.Combine(bare, "resources", "ion-dist"), Discovery.FindInstall().IonDistPath, "override without exe");

        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", sq);
        Eq("10.2.3", Discovery.FindInstall().Version, "override at squirrel root");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", pk[1].Root);
        Eq("Claude_pzs8sxrjxfjjc!Main", Discovery.FindInstall().AppUserModelId, "override at package root");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", Path.Combine(pk[1].Root, "app"));
        Eq("Claude_pzs8sxrjxfjjc!Main", Discovery.FindInstall().AppUserModelId, "override at package app dir");

        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", Path.Combine(work, "nope"));
        Throws(delegate { Discovery.FindInstall(); }, "override missing dir");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", NewDir());
        Throws(delegate { Discovery.FindInstall(); }, "override without resources");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_APPDIR", null);
    }

    // ---------------------------------------------------------------- fixtures

    static void FixtureTests()
    {
        string basic = Path.GetFullPath(Path.Combine(fixtures, "basic"));
        LocaleStoreInfo i = Discovery.FindLocaleStore(basic);
        Eq("/assets/v1/shared-0-Fx1.js", i.ModuleUrl, "basic module url");
        Eq("Qq", i.StoreExport, "basic export");
        Eq(null, i.UnwrapExport, "basic no unwrap");
        Eq(Sha(File.ReadAllBytes(Path.Combine(basic, "assets\\v1\\shared-0-Fx1.js"))), i.ModuleSha256, "basic sha256");
        Eq("en-US,de-DE,ja-JP,es-419", string.Join(",", i.OfficialLocales), "basic locales");
        Verify(basic, i, "basic independent check");

        string packed = AsarFile(Asar(ReadTree(basic)));
        LocaleStoreInfo j = Discovery.FindLocaleStore(packed);
        Check(j.ModuleUrl == i.ModuleUrl && j.StoreExport == i.StoreExport && j.ModuleSha256 == i.ModuleSha256 &&
            string.Join(",", j.OfficialLocales) == string.Join(",", i.OfficialLocales), "basic asar matches dir");
        Verify(packed, j, "basic asar independent check");

        string wrapped = Path.GetFullPath(Path.Combine(fixtures, "wrapped"));
        i = Discovery.FindLocaleStore(wrapped);
        Eq("S", i.StoreExport, "wrapped export");
        Eq("U", i.UnwrapExport, "wrapped unwrap export");
        Eq(0, i.OfficialLocales.Length, "no index.html gives empty locales");
        Verify(wrapped, i, "wrapped independent check");
    }

    static void ShapeTests()
    {
        Finds(Store + "export{st}", "st", "plain");
        Finds("const a=1,b={c:2},st=mk(" + Shape + "),d=3;export{st as Z}", "Z", "middle declarator");
        Finds("let st=mk()(" + Shape + ");export{st as Z}", "Z", "curried factory");
        Finds("var st=mk(persist(" + Shape + ",{name:'x'}));export{st as Z}", "Z", "middleware");
        Finds("var st=ns.mk(" + Shape + ");export{st as Z}", "Z", "member factory");
        Finds("var st=mk(function(e){return{setLocaleOverride:function(v){},\"messagesLocale\":null}});export{st as Z}", "Z", "function form, reordered, quoted key");
        Finds("var st=mk(e=>{let q=1;return{messagesLocale:null,async setLocaleOverride(v){}}});export{st as Z}", "Z", "block body, method");
        Finds("var st=mk(e=>({messagesLocale:null,setLocaleOverride:async(v)=>v}));export{st as Z}", "Z", "async arrow");
        Finds("var init=" + Shape + ",st=mk(init);export{st as Z}", "Z", "separate initializer");
        Finds("function init(e){return{messagesLocale:null,setLocaleOverride:v=>v}}var st=mk(init);export{st as Z}", "Z", "initializer function");
        Finds("var a=1\nconst st=mk(" + Shape + ")\nexport { st as Z }\n", "Z", "ASI");
        Finds("foo();st=mk(" + Shape + ");export{st as Z}", "Z", "assignment");
        Finds("var a=mk(e=>({messagesLocale:null}));" + Store + "export{a,st as Z}", "Z", "partial shape ignored");
        Finds("function f(o){let{messagesLocale:a,setLocaleOverride:b}=o;({messagesLocale:a,setLocaleOverride:b}=o);g(({messagesLocale:a,setLocaleOverride:b})=>a)}" + Store + "export{st as Z}", "Z", "destructuring ignored");
        Rejects("var st=mk(e=>({messagesLocale:null,x:{setLocaleOverride:v=>v}}));export{st}", "keys in different objects");
        Rejects("var st=mk(e=>({messagesLocale:null,setLocaleOverride:1}));export{st}", "non-callable action");
        Rejects("var s='st=mk(" + Shape + ")';export{s}", "shape only in string");
        Rejects("/* " + Store + " */ var s=1;export{s}", "shape only in comment");
        Rejects(Store + "var s2=mk(" + Shape + ");export{st,s2}", "two stores ambiguous");
    }

    static void ExportTests()
    {
        Finds("import{st as other,zz as yy}from'./a.js';" + Store + "export{st as real}", "real", "import alias ignored");
        Finds(Store + "export{st as fake}from'./a.js';export{st}from'./b.js';export*as ns from'./c.js';export{st as real};", "real", "re-exports ignored");
        Rejects("import{st as q}from'./a.js';" + Store + "export{st as fake}from'./b.js';", "only re-export");
        Rejects(Store + "export{other}", "not exported");
        Rejects(Store + "export{st as a,st as b}", "two export names");
        Rejects(Store + "export{st};export{st as b}", "two export names across lists");
        Finds("export{st as early};" + Store, "early", "export before definition");
        Finds(Store + "export { st as spaced , }", "spaced", "whitespace and trailing comma");
        Finds(Store + "export{st as \"quoted\"}", "quoted", "string export name");
        Finds(Store + "export{st as default}", "default", "as default");
        Finds(Store + "export default st;", "default", "export default ident");
        Finds("export default mk(" + Shape + ");", "default", "export default expr");
        Finds("export const a=1,st=mk(" + Shape + ");", "st", "export const");
        Finds(Store + "var al=st;export{al as Z}", "Z", "alias");
        Finds("var o={export:1,import:2};o.import;" + Store + "export{st as Z}", "Z", "keyword properties");
        Finds("import x,{y}from'./a.js' with {type:'json'};import'./b.js';" + Store + "export{st as Z}", "Z", "import forms");
    }

    static void LexerTests()
    {
        string[] noise = {
            "var r=/[\"'`]/g;",
            "var r=/\\/\\//;var q=a/b/c;",
            "function f(){return/'/}",
            "function f(a){if(a)/'/.test(a);for(;a;)/\"/.test(a)}",
            "function f(){}/'/.test(a);",
            "var t=typeof /'/;",
            "var d={a:1}.a/2,e=[1][0]/2,g=(1)/2,h=i++/2,j=k.in/2;",
            "var t=`a${b+`c${d}`}e${ {x:'}'}.x }\\`f`;",
            "var t=tag`\\unicode`;",
            "// it's\n/* \" */var z=1;",
            "var s='\\'\"',u=\"\\\\\",w='line\\\ncont';",
            "var n=1.5e-3+.5+0x1e+10n,m=a?.5:1;",
            "class A{#p=1;static{}}",
            "var C=class extends B{};var o={class:1};",
            "var f=function(){return 1},g=async()=>{};",
            "async function f(){for await(const x of y)/'/.test(x);await /'/}",
            "switch(a){case 1:{b()}/'/.test(a)}",
            "var c=a?{b:1}:{b:/'/};",
            "var é=1,ü=/\\p{L}/v;",
        };
        foreach (string n in noise)
            Finds(n + Store + "export{st as Z}", "Z", "lex " + n.Replace("\n", "\\n"));
        Rejects("var s='unterminated " + Store, "unterminated string");
        Rejects("var s=(1;" + Store, "unbalanced");
    }

    static void OrderTests()
    {
        string a = Store + "export{st as A}", b = Store + "export{st as B}", c = Store + "export{st as C}";
        string d = NewDir();
        Put(d, "assets/v1/index-1.js", c);
        Eq("C", Discovery.FindLocaleStore(d).StoreExport, "other assets");
        Put(d, "assets/v1/shared-12-x.js", b);
        Eq("B", Discovery.FindLocaleStore(d).StoreExport, "shared-* before others");
        Put(d, "assets/v1/shared-0-x.js", "function f(o){return o.messagesLocale+o.setLocaleOverride}");
        Eq("B", Discovery.FindLocaleStore(d).StoreExport, "falls through when shared-0 only uses the store");
        Put(d, "assets/v1/shared-0-y.js", a);
        Eq("A", Discovery.FindLocaleStore(d).StoreExport, "shared-0 first");
        Put(d, "assets/v1/shared-0-z.js", a);
        Throws(delegate { Discovery.FindLocaleStore(d); }, "ambiguous across modules");

        string e = NewDir();
        Put(e, "assets/index-old.js", a);
        Eq("/assets/index-old.js", Discovery.FindLocaleStore(e).ModuleUrl, "flat assets dir");
        string f = NewDir();
        Put(f, "assets/v1/x.js", "var a=1");
        Throws(delegate { Discovery.FindLocaleStore(f); }, "not found");
        Throws(delegate { Discovery.FindLocaleStore(NewDir()); }, "empty dir");
        Throws(delegate { Discovery.FindLocaleStore(Path.Combine(work, "missing.asar")); }, "missing path");
        Throws(delegate { Discovery.FindLocaleStore(null); }, "null path");
    }

    static void UnwrapTests()
    {
        string w = "var M=new WeakMap;function W(e){let r=mk(e);return M.set(r.subscribe,{getState:r.getState}),r}";
        string h = "function H(e){return M.get(e.subscribe)??e}";
        Func<string, string> u = delegate(string js) { return Discovery.FindLocaleStore(Mod(js)).UnwrapExport; };
        Eq("U", u(w + h + "var st=W(" + Shape + ");export{st,H as U}"), "direct wrapper");
        Eq("U", u(w + "var H=e=>M.get(e.subscribe)||e;var st=W(" + Shape + ");export{st,H as U}"), "arrow helper");
        Eq("U", u(w + "var H=(e)=>{return M.get(e)??e;};var st=W(" + Shape + ");export{st,H as U}"), "bare key helper");
        Eq(null, u(w + h + Store + "var o=W(e=>({}));export{st,o,H as U}"), "helper for other stores ignored");
        Eq(null, u(w + h + "var st=W(" + Shape + ");export{st}"), "unexported helper");
        Eq(null, u(w + h + "function H2(e){return M.get(e.subscribe)??e}var st=W(" + Shape + ");export{st,H,H2}"), "ambiguous helper");
        Eq(null, u("var M=new Map;function W(e){return M.set(e,1),mk(e)}" + h + "var st=W(" + Shape + ");export{st,H}"), "unrelated cache ignored");
    }

    static void AsarTests()
    {
        // needle straddling the 256 KiB scan boundary
        byte[] js = Utf8.GetBytes("/*" + new string(' ', 256 * 1024 - 2 - Store.IndexOf("setLocaleOverride") - 5) + "*/" + Store + "export{st as Z}");
        Dictionary<string, byte[]> t = new Dictionary<string, byte[]>();
        t["assets/v1/empty.js"] = new byte[0];
        t["assets/v1/big.js"] = js;
        t["assets/v1/shared-1.js"] = Utf8.GetBytes(new string(' ', 600000));
        LocaleStoreInfo i = Discovery.FindLocaleStore(AsarFile(Asar(t)));
        Eq("Z", i.StoreExport, "needle across chunk boundary");
        Eq(Sha(js), i.ModuleSha256, "sha of large module");

        string f = AsarFile(Pack("{\"files\":{\"assets\":{\"files\":{\"a\\u0062.js\":{\"size\":1,\"unpacked\":true},\"l.js\":{\"link\":\"x\"}}}}}", new byte[0]));
        Put(f + ".unpacked", "assets/ab.js", Store + "export{st as Z}");
        Eq("/assets/ab.js", Discovery.FindLocaleStore(f).ModuleUrl, "unpacked entry and escaped name");

        byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF };
        byte[] src = Utf8.GetBytes(Store + "export{st}// 中文");
        byte[] all = new byte[bom.Length + src.Length];
        bom.CopyTo(all, 0); src.CopyTo(all, bom.Length);
        string d = NewDir();
        Put(d, "assets/v1/shared-0-b.js", all);
        Eq(Sha(all), Discovery.FindLocaleStore(d).ModuleSha256, "sha covers raw bytes");

        string[] bad = {
            "not json", "[]", "{}", "{\"files\":{\"a\":{\"size\":10,\"offset\":\"0\"}}}",
            "{\"files\":{\"a\":{\"size\":1,\"offset\":\"99999999999999999999\"}}}",
            "{\"files\":{\"..\":{\"files\":{}}}}", "{\"files\":{\"a\":{\"size\":-1,\"offset\":\"0\"}}}",
        };
        foreach (string b in bad)
        {
            string p = AsarFile(Pack(b, new byte[4]));
            Throws(delegate { Discovery.FindLocaleStore(p); }, "corrupt header " + b);
        }
        string tiny = AsarFile(new byte[5]);
        Throws(delegate { Discovery.FindLocaleStore(tiny); }, "truncated asar");
        byte[] huge = Pack("{\"files\":{}}", new byte[0]);
        huge[7] = 0x7f;
        string hp = AsarFile(huge);
        Throws(delegate { Discovery.FindLocaleStore(hp); }, "oversized header");

        using (FileStream hold = new FileStream(AsarFile(Asar(t)), FileMode.Open, FileAccess.Read, FileShare.Read))
            Eq("Z", Discovery.FindLocaleStore(hold.Name).StoreExport, "works while another reader holds the file");
    }

    static void LocaleTests()
    {
        Eq("en-US,fr-FR,zh-Hant", string.Join(",", Discovery.ParseLocales("<META NAME=i18n-catalogs DATA-I18N-CATALOGS=fr-FR:a.b,en-US:c.d,zh-Hant:e.f,fr-FR:g.h />")), "case, unquoted, dedupe");
        Eq(0, Discovery.ParseLocales("<meta name=\"other\" content=\"x\">").Length, "no meta");
        Eq(0, Discovery.ParseLocales("<meta name=\"i18n-catalogs\">").Length, "no attribute");
        Eq("en-US", string.Join(",", Discovery.ParseLocales("<meta name=\"i18n-catalogs\" data-i18n-catalogs=\"\">")), "empty list");
        Eq(0, Discovery.ParseLocales("<meta name=\"i18n-catalogs").Length, "truncated html");
    }

    // ---------------------------------------------------------------- real install

    static void RealTests()
    {
        ClaudeInstall c;
        try { c = Discovery.FindInstall(); }
        catch (DiscoveryException e) { skipped++; Console.WriteLine("skip real install: " + e.Message); return; }
        Console.WriteLine("     AppDir=" + c.AppDir + "\n     ExePath=" + c.ExePath + "\n     IonDistPath=" + c.IonDistPath +
            "\n     Version=" + c.Version + "\n     AppUserModelId=" + (c.AppUserModelId ?? "null"));
        Check(File.Exists(c.ExePath), "real exe exists");
        Check(File.Exists(c.IonDistPath) || Directory.Exists(c.IonDistPath), "real ion-dist exists");
        if (c.AppUserModelId != null)
        {
            Eq(c.AppDir, Discovery.FindInstallIn(Discovery.ListPackagesRegistry(), null).AppDir, "registry lookup agrees");
            if (Discovery.ListPackagesApi().Count > 0)
                Eq(c.AppDir, Discovery.FindInstallIn(Discovery.ListPackagesApi(), null).AppDir, "Win32 package API agrees");
        }

        Stopwatch sw = Stopwatch.StartNew();
        LocaleStoreInfo i = Discovery.FindLocaleStore(c.IonDistPath);
        sw.Stop();
        Console.WriteLine("     ModuleUrl=" + i.ModuleUrl + "\n     StoreExport=" + i.StoreExport + "\n     UnwrapExport=" + (i.UnwrapExport ?? "null") +
            "\n     ModuleSha256=" + i.ModuleSha256 + "\n     OfficialLocales=" + string.Join(",", i.OfficialLocales) + "\n     elapsed=" + sw.ElapsedMilliseconds + "ms");
        Check(sw.ElapsedMilliseconds < 5000, "real discovery is fast");
        Check(i.OfficialLocales.Length > 1, "real locales present");
        Verify(c.IonDistPath, i, "real independent check");

        string copy = Environment.GetEnvironmentVariable("DISCOVERY_TEST_UNPACKED");
        string rel = i.ModuleUrl.Substring(1).Replace('/', '\\');
        if (string.IsNullOrEmpty(copy) || !File.Exists(Path.Combine(copy, rel))) { skipped++; Console.WriteLine("skip unpacked copy"); return; }
        LocaleStoreInfo j = Discovery.FindLocaleStore(copy);
        Check(j.StoreExport == i.StoreExport && j.ModuleSha256 == i.ModuleSha256 && j.UnwrapExport == i.UnwrapExport, "unpacked copy agrees");

        // Exercise the fallback tiers against the real bundles, minus the module itself.
        string moved = NewDir();
        string src = File.ReadAllText(Path.Combine(copy, rel));
        foreach (string f in Directory.GetFiles(Path.Combine(copy, "assets"), "*.js", SearchOption.AllDirectories))
        {
            string r = f.Substring(copy.TrimEnd('\\').Length + 1).Replace('\\', '/');
            if (r == i.ModuleUrl.Substring(1)) continue;
            string text = File.ReadAllText(f);
            if (text.Contains("setLocaleOverride")) Put(moved, r, text);
        }
        Throws(delegate { Discovery.FindLocaleStore(moved); }, "real consumers alone are not stores");
        Put(moved, "assets/v1/zz-moved.js", src);
        Eq(i.StoreExport, Discovery.FindLocaleStore(moved).StoreExport, "real module found in last tier");
    }
}
