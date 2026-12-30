// Discovery of the installed Claude Desktop and of its frontend locale store.
// Read-only. C# 5, no references beyond the csc defaults.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace ClaudeI18n
{
    public sealed class ClaudeInstall
    {
        public string AppDir, ExePath, IonDistPath, Version, AppUserModelId;
    }

    public sealed class LocaleStoreInfo
    {
        public string ModuleUrl;      // "/assets/v1/shared-0-xxx.js"
        public string StoreExport;
        public string UnwrapExport;   // nullable
        public string ModuleSha256;   // lowercase hex
        public string[] OfficialLocales;
    }

    public sealed class DiscoveryException : Exception
    {
        public DiscoveryException(string m) : base(m) { }
        public DiscoveryException(string m, Exception inner) : base(m, inner) { }
    }

    public static class Discovery
    {
        internal const string OverrideVar = "CLAUDE_I18N_APPDIR";
        const string RepoKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        static readonly string[] KnownFamilies = { "Claude_pzs8sxrjxfjjc", "AnthropicPBC.Claude_fnn82j28hfe8t" };
        const string SourceLocale = "en-US";
        const string ShapeState = "messagesLocale";
        const string ShapeAction = "setLocaleOverride";

        // ------------------------------------------------------------------ install

        public static ClaudeInstall FindInstall()
        {
            try
            {
                string over = Environment.GetEnvironmentVariable(OverrideVar);
                if (!string.IsNullOrEmpty(over) && over.Trim().Length > 0)
                    return FromOverride(over.Trim().Trim('"'));

                string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrEmpty(local))
                    local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return FindInstallIn(ListPackages(), local);
            }
            catch (DiscoveryException) { throw; }
            catch (Exception e) { throw new DiscoveryException("查找 Claude 安装目录时出错：" + e.Message, e); }
        }

        internal sealed class Package
        {
            public string FullName, Root;
        }

        internal static ClaudeInstall FindInstallIn(IEnumerable<Package> packages, string localAppData)
        {
            ClaudeInstall best = null;
            Version bestVer = null;
            bool sawIncomplete = false;
            foreach (Package p in packages)
            {
                PackageId id = PackageId.Parse(p.FullName);
                if (id == null || id.ResourceId.Length > 0) continue;
                bool known = IsKnownFamily(id.Family);
                if (!known && id.Name.IndexOf("claude", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (string.IsNullOrEmpty(p.Root) || !Directory.Exists(p.Root)) continue;
                Manifest man = Manifest.Read(p.Root);
                if (!known && (man == null || man.Publisher == null ||
                    man.Publisher.IndexOf("Anthropic", StringComparison.OrdinalIgnoreCase) < 0)) continue;
                ClaudeInstall c = FromPackage(id, p.Root, man);
                if (c == null) { if (known) sawIncomplete = true; continue; }
                if (best == null || id.Ver > bestVer) { best = c; bestVer = id.Ver; }
            }
            if (best != null) return best;

            if (!string.IsNullOrEmpty(localAppData))
            {
                string legacy = Path.Combine(localAppData, "AnthropicClaude");
                if (Directory.Exists(legacy))
                {
                    ClaudeInstall c = FromSquirrel(legacy, ref sawIncomplete);
                    if (c != null) return c;
                }
            }
            if (sawIncomplete)
                throw new DiscoveryException("找到了 Claude，但缺少界面资源（resources\\ion-dist）。请将 Claude 更新到最新版本后重试。");
            throw new DiscoveryException("未找到已安装的 Claude 桌面版。请先安装 Claude 后重试。");
        }

        static bool IsKnownFamily(string family)
        {
            foreach (string f in KnownFamilies)
                if (string.Equals(f, family, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static ClaudeInstall FromOverride(string dir)
        {
            string full;
            try { full = TrimSlash(Path.GetFullPath(dir)); }
            catch (Exception e) { throw new DiscoveryException(OverrideVar + " 指定的路径无效：" + dir, e); }
            if (!Directory.Exists(full))
                throw new DiscoveryException(OverrideVar + " 指定的目录不存在：" + full);

            // Pointing at a real MSIX package (root or its app folder) keeps the package identity.
            foreach (string root in new[] { full, Path.GetDirectoryName(full) })
            {
                if (root == null || !File.Exists(Path.Combine(root, "AppxManifest.xml"))) continue;
                PackageId id = PackageId.Parse(Path.GetFileName(root));
                if (id == null) continue;
                ClaudeInstall c = FromPackage(id, root, Manifest.Read(root));
                if (c != null && (root == full || SamePath(c.AppDir, full))) return c;
            }

            foreach (string d in new[] { full, Path.Combine(full, "app") })
            {
                ClaudeInstall c = FromDir(d, false);
                if (c != null)
                {
                    c.Version = SquirrelVersion(d) ?? ExeVersion(c.ExePath) ?? "";
                    return c;
                }
            }
            bool incomplete = false;
            ClaudeInstall s = FromSquirrel(full, ref incomplete);
            if (s != null) return s;
            throw new DiscoveryException(OverrideVar + " 指定的目录中没有找到 resources\\ion-dist.asar 或 resources\\ion-dist：" + full);
        }

        static ClaudeInstall FromPackage(PackageId id, string root, Manifest man)
        {
            root = TrimSlash(root);
            string appDir = null, appId = null;
            if (man != null)
            {
                foreach (string[] app in man.Apps)
                {
                    string exe;
                    try { exe = Path.GetFullPath(Path.Combine(root, app[1])); }
                    catch (Exception) { continue; }
                    string d = Path.GetDirectoryName(exe);
                    if (d != null && FindIonDist(d) != null && File.Exists(exe)) { appDir = d; appId = app[0]; break; }
                }
            }
            if (appDir == null)
            {
                appDir = Path.Combine(root, "app");
                if (FindIonDist(appDir) == null) appDir = root;
                appId = "Claude";
            }
            ClaudeInstall c = FromDir(appDir, true);
            if (c == null) return null;
            c.Version = id.VersionText;
            c.AppUserModelId = id.Family + "!" + appId;
            return c;
        }

        static ClaudeInstall FromSquirrel(string baseDir, ref bool sawIncomplete)
        {
            ClaudeInstall best = null;
            Version bestVer = null;
            foreach (string d in Directory.GetDirectories(baseDir, "app-*"))
            {
                string text = SquirrelVersion(d);
                if (text == null) continue;
                Version v = ParseVersion(text);
                if (v == null) continue;
                ClaudeInstall c = FromDir(d, true);
                if (c == null) { sawIncomplete = true; continue; }
                c.Version = text;
                if (best == null || v > bestVer) { best = c; bestVer = v; }
            }
            return best;
        }

        static string SquirrelVersion(string dir)
        {
            Match m = Regex.Match(Path.GetFileName(dir) ?? "", @"^app-(\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.\-]+)?)$", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        static Version ParseVersion(string text)
        {
            int dash = text.IndexOf('-');
            Version v;
            return Version.TryParse(dash < 0 ? text : text.Substring(0, dash), out v) ? v : null;
        }

        static string ExeVersion(string exe)
        {
            try
            {
                if (!File.Exists(exe)) return null;
                FileVersionInfo vi = FileVersionInfo.GetVersionInfo(exe);
                string v = vi.ProductVersion;
                if (string.IsNullOrEmpty(v)) v = vi.FileVersion;
                return string.IsNullOrEmpty(v) ? null : v.Trim();
            }
            catch (Exception) { return null; }
        }

        static ClaudeInstall FromDir(string dir, bool requireExe)
        {
            string ion = FindIonDist(dir);
            if (ion == null) return null;
            string exe = Path.Combine(dir, "claude.exe");
            if (File.Exists(exe))
            {
                string[] real = Directory.GetFiles(dir, "claude.exe");
                if (real.Length > 0) exe = real[0];
            }
            else if (requireExe) return null;
            ClaudeInstall c = new ClaudeInstall();
            c.AppDir = dir;
            c.ExePath = exe;
            c.IonDistPath = ion;
            return c;
        }

        static string FindIonDist(string appDir)
        {
            string res = Path.Combine(appDir, "resources");
            string asar = Path.Combine(res, "ion-dist.asar");
            if (File.Exists(asar)) return asar;
            string dir = Path.Combine(res, "ion-dist");
            return Directory.Exists(dir) ? dir : null;
        }

        static string TrimSlash(string p)
        {
            return p.Length > 3 ? p.TrimEnd('\\', '/') : p;
        }

        static bool SamePath(string a, string b)
        {
            return string.Equals(TrimSlash(a), TrimSlash(b), StringComparison.OrdinalIgnoreCase);
        }

        sealed class PackageId
        {
            public string Name, VersionText, ResourceId, Family;
            public Version Ver;

            // Name_Version_Arch_ResourceId_PublisherId
            public static PackageId Parse(string full)
            {
                if (string.IsNullOrEmpty(full)) return null;
                string[] p = full.Split('_');
                if (p.Length != 5 || p[0].Length == 0 || p[4].Length == 0) return null;
                Version v;
                if (!Version.TryParse(p[1], out v)) return null;
                PackageId id = new PackageId();
                id.Name = p[0]; id.VersionText = p[1]; id.Ver = v; id.ResourceId = p[3];
                id.Family = p[0] + "_" + p[4];
                return id;
            }
        }

        sealed class Manifest
        {
            public string Publisher;
            public List<string[]> Apps = new List<string[]>();

            public static Manifest Read(string root)
            {
                string file = Path.Combine(root, "AppxManifest.xml");
                if (!File.Exists(file)) return null;
                try
                {
                    XmlReaderSettings s = new XmlReaderSettings();
                    s.DtdProcessing = DtdProcessing.Prohibit;
                    s.XmlResolver = null;
                    XmlDocument doc = new XmlDocument();
                    doc.XmlResolver = null;
                    using (FileStream fs = OpenRead(file))
                    using (XmlReader r = XmlReader.Create(fs, s)) doc.Load(r);
                    Manifest m = new Manifest();
                    foreach (XmlNode n in doc.DocumentElement.ChildNodes)
                    {
                        XmlElement e = n as XmlElement;
                        if (e == null) continue;
                        if (e.LocalName == "Identity") m.Publisher = e.GetAttribute("Publisher");
                        if (e.LocalName != "Applications") continue;
                        foreach (XmlNode a in e.ChildNodes)
                        {
                            XmlElement ae = a as XmlElement;
                            if (ae == null || ae.LocalName != "Application") continue;
                            string id = ae.GetAttribute("Id"), exe = ae.GetAttribute("Executable");
                            if (id.Length > 0 && exe.Length > 0) m.Apps.Add(new[] { id, exe });
                        }
                    }
                    return m;
                }
                catch (Exception) { return null; }
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr[] names, ref uint bufLen, [Out] char[] buf);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagePathByFullName(string fullName, ref uint len, [Out] char[] path);

        const int ErrorInsufficientBuffer = 122;

        internal static List<Package> ListPackages()
        {
            List<Package> list = new List<Package>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Package p in ListPackagesApi())
                if (seen.Add(p.FullName)) list.Add(p);
            foreach (Package p in ListPackagesRegistry())
                if (seen.Add(p.FullName)) list.Add(p);
            return list;
        }

        internal static List<Package> ListPackagesApi()
        {
            List<Package> list = new List<Package>();
            try
            {
                foreach (string fam in KnownFamilies)
                {
                    uint count = 0, len = 0;
                    if (GetPackagesByPackageFamily(fam, ref count, null, ref len, null) != ErrorInsufficientBuffer || count == 0) continue;
                    IntPtr[] names = new IntPtr[count];
                    char[] buf = new char[len];
                    if (GetPackagesByPackageFamily(fam, ref count, names, ref len, buf) != 0) continue;
                    foreach (string name in new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        uint plen = 0;
                        if (GetPackagePathByFullName(name, ref plen, null) != ErrorInsufficientBuffer) continue;
                        char[] path = new char[plen];
                        if (GetPackagePathByFullName(name, ref plen, path) != 0) continue;
                        Package p = new Package();
                        p.FullName = name;
                        p.Root = new string(path).TrimEnd('\0');
                        list.Add(p);
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        internal static List<Package> ListPackagesRegistry()
        {
            List<Package> list = new List<Package>();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RepoKey, false))
                {
                    if (k == null) return list;
                    foreach (string name in k.GetSubKeyNames())
                    {
                        if (name.IndexOf("claude", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        try
                        {
                            using (RegistryKey sub = k.OpenSubKey(name, false))
                            {
                                if (sub == null) continue;
                                Package p = new Package();
                                p.FullName = name;
                                p.Root = sub.GetValue("PackageRootFolder") as string;
                                if (!string.IsNullOrEmpty(p.Root)) list.Add(p);
                            }
                        }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        static FileStream OpenRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        }

        // ------------------------------------------------------------------ locale store

        public static LocaleStoreInfo FindLocaleStore(string ionDistPath)
        {
            if (string.IsNullOrEmpty(ionDistPath))
                throw new DiscoveryException("未指定 Claude 界面资源路径。");
            try
            {
                using (Dist dist = Dist.Open(ionDistPath))
                {
                    List<Entry>[] tiers = { new List<Entry>(), new List<Entry>(), new List<Entry>() };
                    foreach (Entry e in dist.Files.Values)
                    {
                        int t = Tier(e.Path);
                        if (t >= 0) tiers[t].Add(e);
                    }
                    if (tiers[0].Count + tiers[1].Count + tiers[2].Count == 0)
                        throw new DiscoveryException("Claude 界面资源中没有找到脚本文件：" + ionDistPath);

                    byte[] needle = Encoding.ASCII.GetBytes(ShapeAction);
                    byte[] buf = new byte[256 * 1024];
                    foreach (List<Entry> tier in tiers)
                    {
                        tier.Sort(delegate(Entry a, Entry b) { return a.Offset != b.Offset ? a.Offset.CompareTo(b.Offset) : string.CompareOrdinal(a.Path, b.Path); });
                        Entry hit = null;
                        byte[] hitBytes = null;
                        Module hitMod = null;
                        Def hitDef = null;
                        foreach (Entry e in tier)
                        {
                            if (!dist.Contains(e, needle, buf)) continue;
                            byte[] bytes = dist.Read(e);
                            string text = Encoding.UTF8.GetString(bytes);
                            if (text.IndexOf(ShapeState, StringComparison.Ordinal) < 0) continue;
                            Module mod;
                            List<Def> defs;
                            try
                            {
                                mod = new Module(text);
                                defs = mod.FindStores();
                            }
                            catch (LexError err)
                            {
                                throw new DiscoveryException("无法解析 Claude 界面脚本 " + e.Path + "（" + err.Message + "）。", err);
                            }
                            if (defs.Count == 0) continue;
                            if (defs.Count > 1 || hit != null)
                                throw new DiscoveryException("在 Claude 界面资源中找到多个语言状态模块（" + (hit != null ? hit.Path + "、" : "") + e.Path + "），无法确定使用哪一个。");
                            hit = e; hitBytes = bytes; hitMod = mod; hitDef = defs[0];
                        }
                        if (hit == null) continue;

                        List<string> exports = hitMod.ExportsOfStore(hitDef);
                        if (exports.Count == 0)
                            throw new DiscoveryException("Claude 界面脚本 " + hit.Path + " 中的语言状态没有导出，当前版本暂不支持。");
                        if (exports.Count > 1)
                            throw new DiscoveryException("Claude 界面脚本 " + hit.Path + " 中的语言状态有多个导出名（" + string.Join("、", exports.ToArray()) + "），无法确定使用哪一个。");

                        LocaleStoreInfo info = new LocaleStoreInfo();
                        info.ModuleUrl = "/" + hit.Path;
                        info.StoreExport = exports[0];
                        info.UnwrapExport = hitMod.FindUnwrapExport(hitDef);
                        info.ModuleSha256 = Sha256Hex(hitBytes);
                        Entry index;
                        info.OfficialLocales = dist.Files.TryGetValue("index.html", out index)
                            ? ParseLocales(Encoding.UTF8.GetString(dist.Read(index)))
                            : new string[0];
                        return info;
                    }
                }
            }
            catch (DiscoveryException) { throw; }
            catch (Exception e) { throw new DiscoveryException("读取 Claude 界面资源失败：" + e.Message, e); }
            throw new DiscoveryException("在 Claude 界面资源中没有找到语言状态模块，当前版本暂不支持。");
        }

        // Test hook: every export name the lexer-based scanner sees in a module.
        internal static List<string> LocalExportNames(string source)
        {
            return new Module(source).AllExports();
        }

        static int Tier(string path)
        {
            if (!path.StartsWith("assets/", StringComparison.Ordinal)) return -1;
            if (!path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)) return -1;
            string name = path.Substring(path.LastIndexOf('/') + 1);
            if (path.StartsWith("assets/v1/shared-0-", StringComparison.Ordinal) && path.IndexOf('/', 10) < 0) return 0;
            return name.StartsWith("shared-", StringComparison.Ordinal) ? 1 : 2;
        }

        static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = new SHA256CryptoServiceProvider())
            {
                byte[] h = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(64);
                foreach (byte b in h) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ index.html

        static readonly Regex CatalogEntry = new Regex(@"^([A-Za-z0-9_\-]+):[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\z", RegexOptions.CultureInvariant);

        internal static string[] ParseLocales(string html)
        {
            Dictionary<string, string> meta = FindMeta(html, "i18n-catalogs");
            string value;
            if (meta == null || !meta.TryGetValue("data-i18n-catalogs", out value)) return new string[0];
            List<string> list = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The built-in source locale never has a catalog entry in the manifest.
            list.Add(SourceLocale);
            seen.Add(SourceLocale);
            foreach (string part in value.Split(','))
            {
                Match m = CatalogEntry.Match(part);
                if (m.Success && seen.Add(m.Groups[1].Value)) list.Add(m.Groups[1].Value);
            }
            return list.ToArray();
        }

        static Dictionary<string, string> FindMeta(string h, string wanted)
        {
            int i = 0;
            while (i < h.Length)
            {
                i = h.IndexOf('<', i);
                if (i < 0) return null;
                if (string.CompareOrdinal(h, i, "<!--", 0, 4) == 0)
                {
                    int end = h.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (end < 0) return null;
                    i = end + 3;
                    continue;
                }
                int s = ++i;
                while (i < h.Length && (char.IsLetterOrDigit(h[i]) || h[i] == '-')) i++;
                if (i == s) continue;
                string tag = h.Substring(s, i - s).ToLowerInvariant();
                Dictionary<string, string> attrs = new Dictionary<string, string>();
                while (i < h.Length)
                {
                    char c = h[i];
                    if (c == '>') { i++; break; }
                    if (char.IsWhiteSpace(c) || c == '/') { i++; continue; }
                    int a = i;
                    i++;
                    while (i < h.Length && !char.IsWhiteSpace(h[i]) && h[i] != '=' && h[i] != '>' && h[i] != '/') i++;
                    string name = h.Substring(a, i - a).ToLowerInvariant();
                    while (i < h.Length && char.IsWhiteSpace(h[i])) i++;
                    string val = "";
                    if (i < h.Length && h[i] == '=')
                    {
                        i++;
                        while (i < h.Length && char.IsWhiteSpace(h[i])) i++;
                        if (i < h.Length && (h[i] == '"' || h[i] == '\''))
                        {
                            int end = h.IndexOf(h[i], i + 1);
                            if (end < 0) return null;
                            val = h.Substring(i + 1, end - i - 1);
                            i = end + 1;
                        }
                        else
                        {
                            int v = i;
                            while (i < h.Length && !char.IsWhiteSpace(h[i]) && h[i] != '>') i++;
                            val = h.Substring(v, i - v);
                        }
                    }
                    if (!attrs.ContainsKey(name)) attrs[name] = System.Net.WebUtility.HtmlDecode(val);
                }
                if (tag == "script" || tag == "style")
                {
                    int end = h.IndexOf("</" + tag, i, StringComparison.OrdinalIgnoreCase);
                    if (end < 0) return null;
                    i = end;
                    continue;
                }
                string n;
                if (tag == "meta" && attrs.TryGetValue("name", out n) && n == wanted) return attrs;
            }
            return null;
        }

        // ------------------------------------------------------------------ asar / directory

        sealed class Entry
        {
            public string Path;
            public string File;   // backing file
            public long Offset, Size;
        }

        sealed class Dist : IDisposable
        {
            const long MaxFile = 256L * 1024 * 1024;
            public Dictionary<string, Entry> Files = new Dictionary<string, Entry>(StringComparer.Ordinal);
            FileStream archive;

            public static Dist Open(string path)
            {
                Dist d = new Dist();
                try
                {
                    path = Path.GetFullPath(path);
                    if (Directory.Exists(path)) d.OpenDir(TrimSlash(path));
                    else if (File.Exists(path)) d.OpenAsar(path);
                    else throw new DiscoveryException("找不到 Claude 界面资源：" + path);
                    return d;
                }
                catch { d.Dispose(); throw; }
            }

            void OpenDir(string root)
            {
                string index = Path.Combine(root, "index.html");
                if (File.Exists(index)) AddFile("index.html", index);
                string assets = Path.Combine(root, "assets");
                if (!Directory.Exists(assets)) return;
                Stack<string> stack = new Stack<string>();
                stack.Push(assets);
                while (stack.Count > 0)
                {
                    DirectoryInfo di = new DirectoryInfo(stack.Pop());
                    foreach (FileSystemInfo fi in di.GetFileSystemInfos())
                    {
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (fi is DirectoryInfo) { stack.Push(fi.FullName); continue; }
                        Entry e = new Entry();
                        e.Path = fi.FullName.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                        e.File = fi.FullName;
                        e.Size = ((FileInfo)fi).Length;
                        Files[e.Path] = e;
                    }
                }
            }

            void AddFile(string rel, string file)
            {
                Entry e = new Entry();
                e.Path = rel; e.File = file; e.Size = new FileInfo(file).Length;
                Files[rel] = e;
            }

            void OpenAsar(string path)
            {
                archive = OpenRead(path);
                long total = archive.Length;
                if (total < 16) throw Corrupt(path);
                byte[] pre = new byte[16];
                ReadExact(archive, pre, 16);
                uint a = BitConverter.ToUInt32(pre, 0), headerSize = BitConverter.ToUInt32(pre, 4);
                uint payload = BitConverter.ToUInt32(pre, 8), jsonLen = BitConverter.ToUInt32(pre, 12);
                if (a != 4 || headerSize < 8 || headerSize > 64 * 1024 * 1024 || 8L + headerSize > total ||
                    payload > headerSize - 4 || jsonLen > payload - 4 || payload < 4) throw Corrupt(path);
                byte[] json = new byte[jsonLen];
                ReadExact(archive, json, (int)jsonLen);
                long dataStart = 8L + headerSize;
                try
                {
                    AsarHeader h = new AsarHeader(Encoding.UTF8.GetString(json));
                    h.Parse(this, path, dataStart, total);
                }
                catch (FormatException) { throw Corrupt(path); }
                catch (OverflowException) { throw Corrupt(path); }
            }

            static DiscoveryException Corrupt(string path)
            {
                return new DiscoveryException("Claude 界面资源文件已损坏或格式无法识别：" + path);
            }

            internal void AddPacked(string rel, long offset, long size)
            {
                Entry e = new Entry();
                e.Path = rel; e.Offset = offset; e.Size = size;
                Files[rel] = e;
            }

            internal void AddUnpacked(string rel, string archivePath)
            {
                string file = Path.Combine(archivePath + ".unpacked", rel.Replace('/', '\\'));
                if (File.Exists(file)) AddFile(rel, file);
            }

            static void ReadExact(Stream s, byte[] buf, int n)
            {
                int got = 0;
                while (got < n)
                {
                    int r = s.Read(buf, got, n - got);
                    if (r <= 0) throw new EndOfStreamException();
                    got += r;
                }
            }

            Stream Seek(Entry e)
            {
                if (e.File != null) return OpenRead(e.File);
                archive.Position = e.Offset;
                return archive;
            }

            void Release(Stream s) { if (s != archive) s.Dispose(); }

            public byte[] Read(Entry e)
            {
                if (e.Size > MaxFile) throw new DiscoveryException("Claude 界面资源中的文件过大：" + e.Path);
                Stream s = Seek(e);
                try
                {
                    byte[] b = new byte[e.Size];
                    ReadExact(s, b, b.Length);
                    return b;
                }
                finally { Release(s); }
            }

            // Chunked search so that large unrelated bundles are never loaded whole.
            public bool Contains(Entry e, byte[] needle, byte[] buf)
            {
                if (e.Size < needle.Length) return false;
                Stream s = Seek(e);
                try
                {
                    long left = e.Size;
                    int keep = 0;
                    while (left > 0)
                    {
                        int n = (int)Math.Min(left, buf.Length - keep);
                        int got = 0;
                        while (got < n)
                        {
                            int r = s.Read(buf, keep + got, n - got);
                            if (r <= 0) throw new EndOfStreamException();
                            got += r;
                        }
                        left -= n;
                        int len = keep + n;
                        if (IndexOf(buf, len, needle) >= 0) return true;
                        keep = Math.Min(needle.Length - 1, len);
                        Buffer.BlockCopy(buf, len - keep, buf, 0, keep);
                    }
                    return false;
                }
                finally { Release(s); }
            }

            static int IndexOf(byte[] h, int len, byte[] n)
            {
                // Boyer-Moore-Horspool
                int m = n.Length;
                int[] skip = new int[256];
                for (int i = 0; i < 256; i++) skip[i] = m;
                for (int i = 0; i < m - 1; i++) skip[n[i]] = m - 1 - i;
                int pos = 0;
                while (pos <= len - m)
                {
                    int j = m - 1;
                    while (j >= 0 && h[pos + j] == n[j]) j--;
                    if (j < 0) return pos;
                    pos += skip[h[pos + m - 1]];
                }
                return -1;
            }

            public void Dispose()
            {
                if (archive != null) { archive.Dispose(); archive = null; }
            }
        }

        // Minimal JSON walker for the asar header; skips "integrity" and unknown fields.
        sealed class AsarHeader
        {
            readonly string s;
            int i;
            Dist dist;
            string archivePath;
            long dataStart, total;

            public AsarHeader(string json) { s = json; }

            public void Parse(Dist d, string path, long start, long len)
            {
                dist = d; archivePath = path; dataStart = start; total = len;
                Node("", 0);
                Ws();
                if (i != s.Length) throw new FormatException();
            }

            void Node(string rel, int depth)
            {
                if (depth > 64) throw new FormatException();
                long size = -1, offset = -1;
                bool unpacked = false, isDir = false, link = false;
                Expect('{');
                if (!Peek('}'))
                {
                    while (true)
                    {
                        string key = Str();
                        Expect(':');
                        switch (key)
                        {
                            case "files":
                                isDir = true;
                                Expect('{');
                                if (!Peek('}'))
                                {
                                    while (true)
                                    {
                                        string name = Str();
                                        if (name.Length == 0 || name == "." || name == ".." || name.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0)
                                            throw new FormatException();
                                        Expect(':');
                                        Node(rel.Length == 0 ? name : rel + "/" + name, depth + 1);
                                        if (Peek(',')) { i++; continue; }
                                        break;
                                    }
                                }
                                Expect('}');
                                break;
                            case "size": size = Num(); break;
                            case "offset": offset = Peek('"') ? long.Parse(Str(), NumberStyles.None, CultureInfo.InvariantCulture) : Num(); break;
                            case "unpacked": unpacked = Lit() == "true"; break;
                            case "link": link = true; Skip(depth); break;
                            default: Skip(depth); break;
                        }
                        if (Peek(',')) { i++; continue; }
                        break;
                    }
                }
                Expect('}');
                if (depth == 0) { if (!isDir) throw new FormatException(); return; }
                if (isDir || link) return;
                if (unpacked) { dist.AddUnpacked(rel, archivePath); return; }
                if (size < 0 || offset < 0 || offset > total - dataStart || size > total - dataStart - offset) throw new FormatException();
                dist.AddPacked(rel, dataStart + offset, size);
            }

            void Ws() { while (i < s.Length && (s[i] == ' ' || s[i] == '\n' || s[i] == '\r' || s[i] == '\t')) i++; }
            bool Peek(char c) { Ws(); if (i >= s.Length) throw new FormatException(); return s[i] == c; }
            void Expect(char c) { if (!Peek(c)) throw new FormatException(); i++; }

            string Str()
            {
                Expect('"');
                int st = i;
                while (i < s.Length && s[i] != '"' && s[i] != '\\') i++;
                if (i >= s.Length) throw new FormatException();
                if (s[i] == '"') return s.Substring(st, i++ - st);
                StringBuilder sb = new StringBuilder(s, st, i - st, 32);
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (i >= s.Length) break;
                    c = s[i++];
                    switch (c)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            if (i + 4 > s.Length) throw new FormatException();
                            sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                            i += 4; break;
                        default: sb.Append(c); break;
                    }
                }
                throw new FormatException();
            }

            string Lit()
            {
                Ws();
                int st = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.')) i++;
                if (i == st) throw new FormatException();
                return s.Substring(st, i - st);
            }

            long Num() { return long.Parse(Lit(), NumberStyles.None, CultureInfo.InvariantCulture); }

            void Skip(int depth)
            {
                if (depth > 80) throw new FormatException();
                if (Peek('"')) { Str(); return; }
                char c = s[i];
                if (c == '{' || c == '[')
                {
                    char close = c == '{' ? '}' : ']';
                    i++;
                    if (!Peek(close))
                    {
                        while (true)
                        {
                            if (c == '{') { Str(); Expect(':'); }
                            Skip(depth + 1);
                            if (Peek(',')) { i++; continue; }
                            break;
                        }
                    }
                    Expect(close);
                    return;
                }
                Lit();
            }
        }

        // ------------------------------------------------------------------ JS lexer

        internal sealed class LexError : Exception
        {
            public LexError(string m) : base(m) { }
        }

        const byte KId = 0, KNum = 1, KStr = 2, KTpl = 3, KRe = 4, KPunc = 5;

        struct Tok
        {
            public byte Kind;
            public bool Nl;       // newline before this token
            public string Text;   // for strings: raw inner text; for templates: null
            public int Match;     // matching bracket index, or -1
            public int Parent;    // enclosing open bracket, or -1
        }

        static readonly HashSet<string> RegexKeywords = new HashSet<string>(new[] {
            "return", "typeof", "instanceof", "in", "of", "new", "delete", "void", "throw", "case", "do", "else", "yield", "await", "extends", "default" });

        static readonly string[] Punct3 = { "===", "!==", "**=", "<<=", ">>=", "...", "&&=", "||=", "??=", ">>>" };
        static readonly Dictionary<string, string> Punct2 = MakePunct2(new[] {
            "=>", "==", "!=", "<=", ">=", "&&", "||", "??", "?.", "++", "--", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "**", "<<", ">>" });
        static Dictionary<string, string> MakePunct2(string[] a) { Dictionary<string, string> d = new Dictionary<string, string>(); foreach (string x in a) d[x] = x; return d; }

        sealed class Frame
        {
            public int Open;
            public char Kind;      // ( [ { $
            public bool Control;   // ( after if/while/for/with
            public bool Value;     // { that ends an expression (object literal, function expression)
            public bool IsClass, Block;
            public int Ternary;
        }

        static bool IsIdStart(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '$' || c == '\\' ||
                (c > 127 && !char.IsWhiteSpace(c) && c != '\uFEFF');
        }

        static bool IsIdPart(char c) { return (c >= '0' && c <= '9') || IsIdStart(c); }

        static bool IsNl(char c) { return c == '\n' || c == '\r' || c == '\u2028' || c == '\u2029'; }

        sealed class Lexer
        {
            readonly string s;
            int i;
            public List<Tok> T;
            readonly List<Frame> stack = new List<Frame>();
            readonly Dictionary<string, string> intern = new Dictionary<string, string>();
            bool regexOk = true;
            bool pendingClass;
            int pendingClassDepth;
            bool pendingClassValue;

            public Lexer(string src)
            {
                s = src;
                T = new List<Tok>(src.Length / 3 + 16);
                Run();
            }

            Frame Top { get { return stack.Count > 0 ? stack[stack.Count - 1] : null; } }

            string Intern(string v)
            {
                string r;
                if (intern.TryGetValue(v, out r)) return r;
                intern[v] = v;
                return v;
            }

            int Add(byte kind, string text, bool nl)
            {
                Tok t = new Tok();
                t.Kind = kind; t.Text = text; t.Nl = nl; t.Match = -1;
                t.Parent = stack.Count > 0 ? stack[stack.Count - 1].Open : -1;
                T.Add(t);
                return T.Count - 1;
            }

            bool PrevIs(int back, string text)
            {
                int k = T.Count - 1 - back;
                return k >= 0 && (T[k].Kind == KPunc || T[k].Kind == KId) && T[k].Text == text;
            }

            bool PrevId(int back, string text)
            {
                int k = T.Count - 1 - back;
                return k >= 0 && T[k].Kind == KId && T[k].Text == text && !AfterDot(k);
            }

            bool AfterDot(int k)
            {
                return k > 0 && T[k - 1].Kind == KPunc && (T[k - 1].Text == "." || T[k - 1].Text == "?.");
            }

            void Run()
            {
                if (s.StartsWith("#!", StringComparison.Ordinal)) while (i < s.Length && !IsNl(s[i])) i++;
                while (true)
                {
                    bool nl = false;
                    while (i < s.Length)
                    {
                        char w = s[i];
                        if (w == ' ' || w == '\t' || w == '\f' || w == '\v' || w == '\uFEFF' || w == '\u00A0') { i++; continue; }
                        if (IsNl(w)) { nl = true; i++; continue; }
                        if (w > 127 && char.IsWhiteSpace(w)) { i++; continue; }
                        if (w == '/' && i + 1 < s.Length)
                        {
                            if (s[i + 1] == '/') { while (i < s.Length && !IsNl(s[i])) i++; continue; }
                            if (s[i + 1] == '*')
                            {
                                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                                if (end < 0) throw new LexError("unterminated comment");
                                for (int k = i + 2; k < end && !nl; k++) if (IsNl(s[k])) nl = true;
                                i = end + 2;
                                continue;
                            }
                        }
                        break;
                    }
                    if (i >= s.Length) break;
                    char c = s[i];

                    if (IsIdStart(c) || (c == '#' && i + 1 < s.Length && IsIdStart(s[i + 1])))
                    {
                        int st = i++;
                        while (i < s.Length && IsIdPart(s[i]))
                        {
                            if (s[i] == '\\' && i + 2 < s.Length && s[i + 2] == '{') { while (i < s.Length && s[i] != '}') i++; }
                            if (i < s.Length) i++;
                        }
                        string id = Intern(s.Substring(st, i - st));
                        bool prop = AfterDot(T.Count);
                        if (id == "class" && !prop)
                        {
                            pendingClass = true;
                            pendingClassDepth = stack.Count;
                            pendingClassValue = ExprPosition();
                        }
                        Add(KId, id, nl);
                        regexOk = !prop && RegexKeywords.Contains(id);
                        continue;
                    }
                    if ((c >= '0' && c <= '9') || (c == '.' && i + 1 < s.Length && s[i + 1] >= '0' && s[i + 1] <= '9'))
                    {
                        int st = i;
                        bool hex = c == '0' && i + 1 < s.Length && (s[i + 1] == 'x' || s[i + 1] == 'X');
                        i++;
                        while (i < s.Length)
                        {
                            char d = s[i];
                            if (IsIdPart(d) || d == '.') { i++; continue; }
                            if ((d == '+' || d == '-') && !hex && (s[i - 1] == 'e' || s[i - 1] == 'E')) { i++; continue; }
                            break;
                        }
                        Add(KNum, s.Substring(st, i - st), nl);
                        regexOk = false;
                        continue;
                    }
                    if (c == '"' || c == '\'')
                    {
                        int st = ++i;
                        while (true)
                        {
                            if (i >= s.Length || s[i] == '\n' || s[i] == '\r') throw new LexError("unterminated string at " + st);
                            char d = s[i];
                            if (d == '\\') { i += (i + 2 < s.Length && s[i + 1] == '\r' && s[i + 2] == '\n') ? 3 : 2; continue; }
                            if (d == c) break;
                            i++;
                        }
                        Add(KStr, i - st <= 64 ? s.Substring(st, i - st) : null, nl);
                        i++;
                        regexOk = false;
                        continue;
                    }
                    if (c == '`') { i++; Template(nl); continue; }
                    if (c == '/' && regexOk && Regex(nl)) continue;

                    switch (c)
                    {
                        case '(':
                        case '[':
                        case '{':
                            Open(c, nl);
                            i++;
                            continue;
                        case ')':
                        case ']':
                        case '}':
                            Close(c, nl);
                            continue;
                    }

                    string p = Punc();
                    i += p.Length;
                    Frame f = Top;
                    if (f != null)
                    {
                        if (p == "?") f.Ternary++;
                        else if (p == ":" && f.Ternary > 0) f.Ternary--;
                        else if (p == ";") f.Ternary = 0;
                    }
                    else
                    {
                        if (p == "?") topTernary++;
                        else if (p == ":" && topTernary > 0) topTernary--;
                        else if (p == ";") topTernary = 0;
                    }
                    if ((p == ";" || p == ":" || p == "," || p == "=") && pendingClass && pendingClassDepth == stack.Count) pendingClass = false;
                    lastColonTernary = p == ":" && colonWasTernary;
                    Add(KPunc, p, nl);
                    regexOk = !(p == "++" || p == "--");
                }
                if (stack.Count > 0) throw new LexError("unbalanced brackets");
            }

            int topTernary;
            bool colonWasTernary, lastColonTernary;

            string Punc()
            {
                char c = s[i];
                colonWasTernary = c == ':' && (Top != null ? Top.Ternary : topTernary) > 0;
                if ("({[,;".IndexOf(c) >= 0 || i + 1 >= s.Length) return Single(c);
                char d = s[i + 1];
                if ("=!<>&|?+-*/%.^".IndexOf(d) < 0) return Single(c);
                if (i + 2 < s.Length)
                {
                    string p3 = s.Substring(i, 3);
                    if (p3 == ">>>" && i + 3 < s.Length && s[i + 3] == '=') return ">>>=";
                    foreach (string q in Punct3) if (q == p3) return q;
                }
                if (c == '?' && d == '.' && i + 2 < s.Length && s[i + 2] >= '0' && s[i + 2] <= '9') return "?";
                string p2;
                return Punct2.TryGetValue(s.Substring(i, 2), out p2) ? p2 : Single(c);
            }

            static readonly string[] singles = MakeSingles();
            static string[] MakeSingles()
            {
                string[] a = new string[128];
                for (int k = 0; k < 128; k++) a[k] = ((char)k).ToString();
                return a;
            }
            static string Single(char c) { return c < 128 ? singles[c] : c.ToString(); }

            // Is the next token in expression position (as opposed to statement position)?
            bool ExprPosition()
            {
                if (T.Count == 0) return false;
                Tok p = T[T.Count - 1];
                if (p.Kind == KId)
                {
                    if (AfterDot(T.Count - 1)) return false;
                    if (p.Text == "async" || p.Text == "default") return false;
                    return RegexKeywords.Contains(p.Text) && p.Text != "else" && p.Text != "do";
                }
                if (p.Kind != KPunc) return false;
                if (p.Text == ";" || p.Text == ")" || p.Text == "}" || p.Text == "]") return false;
                if (p.Text == "{" || p.Text == "${") return p.Text == "${" || (Top != null && Top.Value && !TopBlock());
                if (p.Text == ":")
                {
                    if (lastColonTernary) return true;
                    return Top != null && Top.Kind == '{' && Top.Value && !Top.IsClass && !TopBlock();
                }
                return true;
            }

            bool TopBlock() { return Top != null && Top.Block; }

            void Open(char c, bool nl)
            {
                Frame f = new Frame();
                f.Kind = c;
                if (c == '(')
                {
                    f.Control = PrevId(0, "if") || PrevId(0, "while") || PrevId(0, "for") || PrevId(0, "with") ||
                        (PrevId(0, "await") && PrevId(1, "for"));
                }
                else if (c == '{')
                {
                    if (pendingClass && pendingClassDepth == stack.Count)
                    {
                        f.IsClass = true; f.Block = true; f.Value = pendingClassValue;
                        pendingClass = false;
                    }
                    else if (PrevIs(0, "=>")) f.Block = true;
                    else if (PrevIs(0, ")"))
                    {
                        f.Block = true;
                        f.Value = FunctionExprBefore();
                    }
                    else if (ExprPosition()) f.Value = true;
                    else f.Block = true;
                }
                f.Open = Add(KPunc, Single(c), nl);
                stack.Add(f);
                regexOk = true;
            }

            // For `function name?(...) {`, decide whether it is an expression.
            bool FunctionExprBefore()
            {
                int k = T[T.Count - 1].Match - 1;
                if (k >= 0 && T[k].Kind == KId && T[k].Text != "function") k--;
                if (k >= 0 && T[k].Kind == KPunc && T[k].Text == "*") k--;
                if (k < 0 || T[k].Kind != KId || T[k].Text != "function") return false;
                k--;
                if (k >= 0 && T[k].Kind == KId && T[k].Text == "async") k--;
                if (k < 0) return false;
                Tok p = T[k];
                if (p.Kind == KId) return p.Text == "return" || p.Text == "yield" || p.Text == "await" || p.Text == "typeof";
                return p.Kind == KPunc && p.Text != ";" && p.Text != ")" && p.Text != "}" && p.Text != "{" && p.Text != "=>";
            }

            void Close(char c, bool nl)
            {
                Frame f = Top;
                if (f == null) throw new LexError("unexpected '" + c + "' at " + i);
                i++;
                if (f.Kind == '$' && c == '}')
                {
                    Link(f, Add(KPunc, "}", nl));
                    stack.RemoveAt(stack.Count - 1);
                    Template(false);
                    return;
                }
                char want = c == ')' ? '(' : c == ']' ? '[' : '{';
                if (f.Kind != want) throw new LexError("mismatched '" + c + "' at " + i);
                stack.RemoveAt(stack.Count - 1);
                Link(f, Add(KPunc, Single(c), nl));
                if (c == ')') regexOk = f.Control;
                else if (c == ']') regexOk = false;
                else regexOk = !f.Value;
            }

            void Link(Frame f, int close)
            {
                Tok o = T[f.Open]; o.Match = close; T[f.Open] = o;
                Tok e = T[close]; e.Match = f.Open; e.Parent = o.Parent; T[close] = e;
            }

            void Template(bool nl)
            {
                while (i < s.Length)
                {
                    char c = s[i];
                    if (c == '\\') { i += 2; continue; }
                    if (c == '`') { i++; Add(KTpl, null, nl); regexOk = false; return; }
                    if (c == '$' && i + 1 < s.Length && s[i + 1] == '{')
                    {
                        i += 2;
                        Add(KTpl, null, nl);
                        Frame f = new Frame();
                        f.Kind = '$';
                        f.Open = Add(KPunc, "${", false);
                        stack.Add(f);
                        regexOk = true;
                        return;
                    }
                    i++;
                }
                throw new LexError("unterminated template");
            }

            bool Regex(bool nl)
            {
                int k = i + 1;
                bool cls = false;
                while (k < s.Length)
                {
                    char c = s[k];
                    if (IsNl(c)) return false;
                    if (c == '\\') { if (k + 1 < s.Length && IsNl(s[k + 1])) return false; k += 2; continue; }
                    if (c == '[') cls = true;
                    else if (c == ']') cls = false;
                    else if (c == '/' && !cls)
                    {
                        k++;
                        while (k < s.Length && IsIdPart(s[k])) k++;
                        i = k;
                        Add(KRe, null, nl);
                        regexOk = false;
                        return true;
                    }
                    k++;
                }
                return false;
            }
        }

        // ------------------------------------------------------------------ module analysis

        sealed class Def
        {
            public string Name;       // null for anonymous default export
            public int Start, End;    // token range [Start, End) of the initializer / body
            public bool IsFunction;
            public List<string> Callees = new List<string>();
        }

        sealed class Module
        {
            readonly Tok[] t;
            readonly List<Def> defs = new List<Def>();
            readonly Dictionary<string, Def> byName = new Dictionary<string, Def>(StringComparer.Ordinal);
            readonly Dictionary<string, List<string>> exports = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            const string DefaultKey = "*default*";

            public Module(string src)
            {
                t = new Lexer(src).T.ToArray();
                Scan();
            }

            bool P(int k, string p) { return k >= 0 && k < t.Length && t[k].Kind == KPunc && t[k].Text == p; }
            bool Id(int k) { return k >= 0 && k < t.Length && t[k].Kind == KId; }
            bool Id(int k, string v) { return Id(k) && t[k].Text == v; }
            bool Member(int k) { return P(k - 1, ".") || P(k - 1, "?."); }
            bool Kw(int k, string v) { return Id(k, v) && !Member(k); }
            bool Opens(int k) { return k >= 0 && k < t.Length && t[k].Match > k; }
            bool Closes(int k) { return k >= 0 && k < t.Length && t[k].Match >= 0 && t[k].Match < k; }

            void Export(string local, string name)
            {
                List<string> l;
                if (!exports.TryGetValue(local, out l)) { l = new List<string>(); exports[local] = l; }
                if (!l.Contains(name)) l.Add(name);
            }

            public List<string> AllExports()
            {
                List<string> all = new List<string>();
                foreach (List<string> l in exports.Values) all.AddRange(l);
                return all;
            }

            void Define(string name, int start, int end, bool fn)
            {
                Def d = new Def();
                d.Name = name; d.Start = start; d.End = end; d.IsFunction = fn;
                defs.Add(d);
                if (name != null && !byName.ContainsKey(name)) byName[name] = d;
            }

            static readonly HashSet<string> StmtWords = new HashSet<string>(new[] {
                "var", "let", "const", "export", "if", "for", "while", "try", "return", "throw", "switch", "do", "break", "continue", "debugger", "with" });

            bool EndsExpr(int k)
            {
                if (k < 0) return false;
                switch (t[k].Kind)
                {
                    case KNum: case KStr: case KRe: return true;
                    case KTpl: return !P(k + 1, "${");
                    case KId: return Member(k) || !RegexKeywords.Contains(t[k].Text);
                    default: return Closes(k) || t[k].Text == "++" || t[k].Text == "--";
                }
            }

            bool NewStatement(int k)
            {
                if (Id(k) && !Member(k))
                {
                    string w = t[k].Text;
                    if (StmtWords.Contains(w)) return !(w == "let" && !Id(k + 1) && !P(k + 1, "[") && !P(k + 1, "{"));
                    if (w == "import") return !P(k + 1, "(") && !P(k + 1, ".");
                    if (!EndsExpr(k - 1)) return false;
                    if (w == "function" || w == "class" || (w == "async" && Id(k + 1, "function"))) return true;
                    return t[k].Nl && w != "in" && w != "instanceof" && w != "of";
                }
                return t[k].Nl && EndsExpr(k - 1) && (t[k].Kind == KStr || t[k].Kind == KNum);
            }

            int ExprEnd(int k, bool comma)
            {
                int st = k;
                while (k < t.Length)
                {
                    if (k > st && NewStatement(k)) return k;
                    if (Opens(k)) { k = t[k].Match + 1; continue; }
                    if (Closes(k) || P(k, ";") || (comma && P(k, ","))) return k;
                    k++;
                }
                return k;
            }

            void Scan()
            {
                int k = 0;
                while (k < t.Length)
                {
                    if (Kw(k, "import") && !P(k + 1, "(") && !P(k + 1, ".")) { k = SkipImport(k + 1); continue; }
                    if (Kw(k, "export")) { k = ParseExport(k + 1); continue; }
                    int n = ParseDecl(k, false);
                    if (n > k) { k = n; continue; }
                    if (Id(k) && P(k + 1, "=") && (k == 0 || P(k - 1, ";") || P(k - 1, ",") || P(k - 1, "}") || t[k].Nl))
                    {
                        int e = ExprEnd(k + 2, true);
                        Define(t[k].Text, k + 2, e, false);
                        k = e;
                        continue;
                    }
                    k = Opens(k) ? t[k].Match + 1 : k + 1;
                }
            }

            int SkipSpec(int k)
            {
                // after the module specifier: optional import attributes
                k++;
                if ((Id(k, "with") || Id(k, "assert")) && P(k + 1, "{")) k = t[k + 1].Match + 1;
                return k;
            }

            int SkipImport(int k)
            {
                while (k < t.Length)
                {
                    if (t[k].Kind == KStr) return SkipSpec(k);
                    if (P(k, ";")) return k;
                    k = Opens(k) ? t[k].Match + 1 : k + 1;
                }
                return k;
            }

            string SpecName(int k)
            {
                if (k < t.Length && (t[k].Kind == KId || t[k].Kind == KStr)) return t[k].Text;
                return null;
            }

            int ParseExport(int k)
            {
                if (P(k, "*")) return SkipImport(k + 1);
                if (P(k, "{"))
                {
                    int close = t[k].Match;
                    if (Id(close + 1, "from")) return SkipImport(close + 2);
                    int j = k + 1;
                    while (j < close)
                    {
                        string local = SpecName(j), name = local;
                        j++;
                        if (Id(j, "as")) { name = SpecName(j + 1); j += 2; }
                        if (local != null && name != null) Export(local, name);
                        while (j < close && !P(j, ",")) j++;
                        j++;
                    }
                    return close + 1;
                }
                if (Id(k, "default"))
                {
                    k++;
                    int f = Id(k, "async") && Id(k + 1, "function") ? k + 1 : k;
                    if (Id(f, "function") || Id(f, "class"))
                    {
                        int before = defs.Count;
                        int n = ParseDecl(k, false);
                        if (n > k)
                        {
                            if (defs.Count > before)
                            {
                                Def d = defs[defs.Count - 1];
                                Export(d.Name ?? DefaultKey, "default");
                            }
                            return n;
                        }
                    }
                    int e = ExprEnd(k, false);
                    if (e == k + 1 && Id(k)) Export(t[k].Text, "default");
                    else { Define(DefaultKey, k, e, false); Export(DefaultKey, "default"); }
                    return e;
                }
                int r = ParseDecl(k, true);
                return r > k ? r : k;
            }

            int ParseDecl(int k, bool exported)
            {
                if (Kw(k, "var") || Kw(k, "const") || (Kw(k, "let") && (Id(k + 1) || P(k + 1, "[") || P(k + 1, "{"))))
                {
                    k++;
                    while (k < t.Length)
                    {
                        string name = null;
                        if (Id(k)) { name = t[k].Text; k++; }
                        else if (P(k, "{") || P(k, "[")) k = t[k].Match + 1;
                        else return k;
                        if (exported && name != null) Export(name, name);
                        if (P(k, "="))
                        {
                            int e = ExprEnd(k + 1, true);
                            Define(name, k + 1, e, false);
                            k = e;
                        }
                        if (P(k, ",")) { k++; continue; }
                        return k;
                    }
                    return k;
                }
                int f = k;
                if (Kw(f, "async") && Id(f + 1, "function")) f++;
                if (Kw(f, "function"))
                {
                    f++;
                    if (P(f, "*")) f++;
                    string name = null;
                    if (Id(f)) { name = t[f].Text; f++; }
                    if (!P(f, "(")) return k;
                    int body = t[f].Match + 1;
                    if (!P(body, "{")) return k;
                    int e = t[body].Match + 1;
                    Define(name ?? DefaultKey, f, e, true);
                    if (exported && name != null) Export(name, name);
                    return e;
                }
                if (Kw(f, "class"))
                {
                    f++;
                    string name = null;
                    if (Id(f) && !Id(f, "extends")) { name = t[f].Text; f++; }
                    while (f < t.Length && !P(f, "{")) f = Opens(f) ? t[f].Match + 1 : f + 1;
                    if (f >= t.Length) return k;
                    int e = t[f].Match + 1;
                    Define(name ?? DefaultKey, f, e, true);
                    if (exported && name != null) Export(name, name);
                    return e;
                }
                return k;
            }

            Def Enclosing(int k)
            {
                int lo = 0, hi = defs.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    if (k < defs[mid].Start) hi = mid - 1;
                    else if (k >= defs[mid].End) lo = mid + 1;
                    else return defs[mid];
                }
                return null;
            }

            // ---- store shape

            public List<Def> FindStores()
            {
                List<Def> found = new List<Def>();
                HashSet<int> seen = new HashSet<int>();
                for (int k = 0; k < t.Length; k++)
                {
                    if ((t[k].Kind != KId && t[k].Kind != KStr) || t[k].Text != ShapeAction) continue;
                    int o = t[k].Parent;
                    if (!P(o, "{") || !seen.Add(o) || !IsStoreShape(o)) continue;
                    Def d = Bind(o);
                    if (d != null) found.Add(d);
                }
                return found;
            }

            bool IsStoreShape(int o)
            {
                int close = t[o].Match;
                if (P(close + 1, "=")) return false;                       // destructuring assignment
                if (Kw(o - 1, "var") || Kw(o - 1, "let") || Kw(o - 1, "const")) return false;
                bool state = false, action = false;
                int k = o + 1;
                while (k < close)
                {
                    int end = k;
                    while (end < close && !P(end, ",")) end = Opens(end) ? t[end].Match + 1 : end + 1;
                    int j = k;
                    bool modified = false;
                    if ((Id(j, "async") || Id(j, "get") || Id(j, "set")) && j + 1 < end && !P(j + 1, ":") && !P(j + 1, "(")) { j++; modified = true; }
                    if (P(j, "*")) { j++; modified = true; }
                    string key = SpecName(j);
                    if (key == ShapeState && (P(j + 1, ":") || P(j + 1, "(") || j + 1 == end)) state = true;
                    if (key == ShapeAction)
                    {
                        if (P(j + 1, "(") && P(t[j + 1].Match + 1, "{")) action = true;
                        else if (!modified && P(j + 1, ":") && IsCallable(j + 2, end)) action = true;
                    }
                    k = end + 1;
                }
                return state && action;
            }

            bool IsCallable(int k, int end)
            {
                while (P(k, "(") && t[k].Match == end - 1) { k++; end--; }
                if (Id(k, "async") && !P(k + 1, "=>")) k++;
                if (Id(k, "function")) return true;
                if (Id(k) && P(k + 1, "=>")) return true;
                return P(k, "(") && P(t[k].Match + 1, "=>");
            }

            // Name of the function called by the argument list opening at `open`.
            string CalleeAt(int open)
            {
                int k = open - 1;
                while (true)
                {
                    if (P(k, "?.")) k--;
                    if (P(k, ")") && t[k].Match >= 0) { k = t[k].Match - 1; continue; }
                    break;
                }
                if (!Id(k)) return null;
                string w = t[k].Text;
                if (!Member(k) && (RegexKeywords.Contains(w) || StmtWords.Contains(w) || w == "function" || w == "catch" || w == "import" || w == "async" || w == "super")) return null;
                if (Kw(k - 1, "function") || (P(k - 1, "*") && Kw(k - 2, "function"))) return null;
                // method definition `name(...) {`
                if (P(t[open].Match + 1, "{")) return null;
                return Member(k) ? "." + w : w;
            }

            List<string> CalleesAround(int o, int limit)
            {
                List<string> l = new List<string>();
                for (int f = t[o].Parent; f >= limit && f >= 0; f = t[f].Parent)
                {
                    if (!P(f, "(")) continue;
                    string c = CalleeAt(f);
                    if (c != null && !l.Contains(c)) l.Add(c);
                }
                return l;
            }

            Def Bind(int o)
            {
                Def d = Enclosing(o);
                if (d == null) return null;
                List<string> callees = CalleesAround(o, d.Start);
                if (!d.IsFunction && callees.Count > 0)
                {
                    Def r = new Def();
                    r.Name = d.Name; r.Start = d.Start; r.End = d.End; r.Callees = callees;
                    return r;
                }
                if (d.Name == null) return null;
                // One hop: the initializer lives in a separate top-level binding used by `X = create(init)`.
                Def via = null;
                int uses = 0;
                foreach (Def u in defs)
                {
                    if (u == d || u.IsFunction || u.Name == null) continue;
                    for (int k = u.Start; k < u.End; k++)
                    {
                        if (!Id(k, d.Name) || Member(k) || (P(k + 1, ":") && (P(k - 1, "{") || P(k - 1, ",")))) continue;
                        List<string> c = CalleesAround(k, u.Start);
                        if (c.Count == 0) continue;
                        uses++;
                        via = new Def();
                        via.Name = u.Name; via.Start = u.Start; via.End = u.End; via.Callees = c;
                        break;
                    }
                }
                return uses == 1 ? via : null;
            }

            public List<string> ExportsOfStore(Def d)
            {
                List<string> l;
                if (d.Name == null) return new List<string>();
                if (exports.TryGetValue(d.Name, out l)) return l;
                // Fall back to plain aliases: `var alias = store; export { alias }`.
                List<string> r = new List<string>();
                foreach (Def a in defs)
                {
                    if (a.Name != null && !a.IsFunction && a.End == a.Start + 1 && Id(a.Start, d.Name) && exports.TryGetValue(a.Name, out l))
                        r.AddRange(l);
                }
                return r;
            }

            // ---- unwrap helper: function h(e){return M.get(e.subscribe)??e}

            public string FindUnwrapExport(Def store)
            {
                List<string> result = new List<string>();
                for (int k = 1; k < t.Length - 8; k++)
                {
                    if (!Id(k, "get") || !P(k - 1, ".") || !P(k + 1, "(") || !Id(k - 2) || Member(k - 2)) continue;
                    string map = t[k - 2].Text;
                    int close = t[k + 1].Match;
                    if (!Id(k + 2)) continue;
                    string param = t[k + 2].Text;
                    bool keyed = close == k + 5 && P(k + 3, ".") && Id(k + 4, "subscribe");
                    if (!keyed && close != k + 3) continue;
                    if (!(P(close + 1, "??") || P(close + 1, "||")) || !Id(close + 2, param)) continue;
                    Def h = Enclosing(k);
                    if (h == null || h.Name == null || !IsLookupHelper(h, param, k - 2, close + 2)) continue;
                    List<string> ex;
                    if (!exports.TryGetValue(h.Name, out ex)) continue;
                    if (!ReachesRegistrar(store, map, h)) continue;
                    foreach (string e in ex) if (!result.Contains(e)) result.Add(e);
                }
                return result.Count == 1 ? result[0] : null;
            }

            bool IsLookupHelper(Def h, string param, int from, int to)
            {
                int k = h.Start, end = h.End;
                if (!h.IsFunction) while (P(k, "(") && t[k].Match == end - 1) { k++; end--; }
                if (!h.IsFunction && Id(k, "function")) { k++; if (Id(k)) k++; }
                if (P(k, "("))
                {
                    if (t[k].Match != k + 2 || !Id(k + 1, param)) return false;
                    k += 3;
                }
                else if (Id(k, param) && P(k + 1, "=>")) k++;
                else return false;
                if (P(k, "=>")) k++;
                if (P(k, "{"))
                {
                    if (t[k].Match != end - 1 || !Id(k + 1, "return")) return false;
                    end--;
                    k += 2;
                    if (P(end - 1, ";")) end--;
                }
                return k == from && to == end - 1;
            }

            bool ReachesRegistrar(Def store, string map, Def helper)
            {
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                List<string> level = new List<string>(store.Callees);
                for (int depth = 0; depth < 4 && level.Count > 0; depth++)
                {
                    List<string> next = new List<string>();
                    foreach (string name in level)
                    {
                        Def d;
                        if (!seen.Add(name) || !byName.TryGetValue(name, out d) || d == helper) continue;
                        if (!d.IsFunction && !IsCallable(d.Start, d.End) && !(d.End == d.Start + 1 && Id(d.Start))) continue;
                        bool sets = false, storeLike = false;
                        for (int k = d.Start; k < d.End; k++)
                        {
                            if (!Id(k)) continue;
                            if (Id(k, "subscribe") || Id(k, "getState")) storeLike = true;
                            if (Member(k)) continue;
                            if (t[k].Text == map && P(k + 1, ".") && Id(k + 2, "set") && P(k + 3, "(")) sets = true;
                            else if (byName.ContainsKey(t[k].Text) && (P(k + 1, "(") || d.End - d.Start < 40)) next.Add(t[k].Text);
                        }
                        if (sets && storeLike) return true;
                    }
                    level = next;
                }
                return false;
            }
        }
    }
}
