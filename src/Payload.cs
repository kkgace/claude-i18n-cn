using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeI18n
{
    sealed class Payload
    {
        readonly string loader, runtime, spec, sha;
        public readonly string DataFile;
        public const string DataName = "claude-i18n-zh-Hans.gz";

        // Windows records files chosen in an Open dialog under Recent; drop our own entry.
        public static void ForgetRecent()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
                foreach (var n in new[] { DataName + ".lnk", Path.GetFileNameWithoutExtension(DataName) + ".lnk" })
                {
                    string f = Path.Combine(dir, n);
                    if (File.Exists(f)) File.Delete(f);
                }
            }
            catch (Exception) { }
        }

        public Payload(LocaleStoreInfo info, string previousLocale, string stateDir)
        {
            loader = OneLine(Encoding.UTF8.GetString(Resource("loader.js")));
            runtime = OneLine(Encoding.UTF8.GetString(Resource("runtime.js")));
            byte[] data = Resource("zh-Hans.json.gz");
            using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
            Directory.CreateDirectory(stateDir);
            DataFile = Path.Combine(stateDir, DataName);
            if (!File.Exists(DataFile) || new FileInfo(DataFile).Length != data.Length) File.WriteAllBytes(DataFile, data);
            spec = "{moduleUrl:" + Q(info.ModuleUrl) + ",storeExport:" + Q(info.StoreExport) + ",unwrapExport:" + Q(info.UnwrapExport)
                + ",moduleSha256:" + Q(info.ModuleSha256) + ",locale:'zh-Hans',previousLocale:" + Q(previousLocale) + ",timeoutMs:20000}";
        }

        public string Apply(bool peers)
        {
            return "void (" + loader + ")({mode:'apply',sha:'" + sha + "',peers:" + (peers ? "true" : "false") + ",spec:" + spec + "},(" + runtime + "));";
        }

        public string Restore()
        {
            return "void (" + loader + ")({mode:'restore'},null);";
        }

        static byte[] Resource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var m = new MemoryStream())
            {
                if (s == null) throw new InvalidOperationException("缺少内置资源：" + name);
                s.CopyTo(m);
                return m.ToArray();
            }
        }

        public static string OneLine(string js)
        {
            var sb = new StringBuilder(js.Length);
            foreach (var raw in js.TrimStart('\uFEFF').Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0 || l.StartsWith("//")) continue;
                foreach (char c in l)
                {
                    if (c > 126) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                }
                sb.Append(' ');
            }
            return sb.ToString().TrimEnd().TrimEnd(';');
        }

        static string Q(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder("'");
            foreach (char c in s)
            {
                if (c == '\'' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 32 || c > 126) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('\'').ToString();
        }
    }
}
