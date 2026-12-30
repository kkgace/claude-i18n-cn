// ProfileGuard: records and restores the few Claude profile settings touched while the
// Simplified Chinese UI is active. C# 5, depends only on mscorlib and System.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ClaudeI18n
{
    public sealed class ProfileGuardException : Exception
    {
        public ProfileGuardException(string message) : base(message) { }
        public ProfileGuardException(string message, Exception inner) : base(message, inner) { }
    }

    public static class ProfileGuard
    {
        const string OverrideEnv = "CLAUDE_I18N_PROFILE";
        const string ProfileName = "Claude-3p";
        const string DevFile = "developer_settings.json";
        const string ConfigFile = "config.json";
        const string JournalFile = "config.json.journal";
        const string SessionsDir = "local-agent-mode-sessions";
        const string AccountFile = "cowork_account_settings.json";
        const string StateFile = "profile-guard.json";

        const string DevKey = "allowDevTools";
        const string LocaleKey = "locale";
        const string AccountKey = "__account_profile";
        const string TargetLocale = "zh-Hans";
        const string FallbackLocale = "en-US";

        const int MaxFileBytes = 64 * 1024 * 1024;
        const int MaxRecordedLength = 128;

        static readonly string[] PackageFamilies = { "Claude_pzs8sxrjxfjjc", "AnthropicPBC.Claude_fnn82j28hfe8t" };
        static readonly string[] NonAccountDirs = { "skills-plugin", "plugin-command", "plugin-cache" };
        static readonly object Gate = new object();

        // ------------------------------------------------------------------ public API

        public static string FindProfileDir()
        {
            try
            {
                string overridden = Environment.GetEnvironmentVariable(OverrideEnv);
                if (!string.IsNullOrEmpty(overridden) && overridden.Trim().Length > 0)
                {
                    string full = NormalizeDir(overridden.Trim().Trim('"'));
                    return Directory.Exists(full) ? full : null;
                }

                string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrEmpty(local))
                    local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) return null;

                string direct = NormalizeDir(Path.Combine(local, ProfileName));
                if (Directory.Exists(direct)) return direct;

                foreach (string family in PackageFamilies)
                {
                    string virt = NormalizeDir(Path.Combine(local, "Packages", family, "LocalCache", "Local", ProfileName));
                    if (Directory.Exists(virt)) return virt;
                }
                return null;
            }
            catch (Exception e)
            {
                if (IsIoError(e)) return null;
                throw;
            }
        }

        public static bool IsDevToolsEnabled(string profileDir)
        {
            try
            {
                if (string.IsNullOrEmpty(profileDir)) return false;
                Doc doc = LoadDoc(Path.Combine(profileDir, DevFile), DevFile, null, false);
                if (doc == null) return false;
                Member m = doc.Find(doc.Root, DevKey);
                return m != null && doc.Raw(m) == "true";
            }
            catch (Exception e)
            {
                if (e is ProfileGuardException || IsIoError(e)) return false;
                throw;
            }
        }

        public static string ReadLocale(string profileDir)
        {
            try
            {
                if (string.IsNullOrEmpty(profileDir)) return null;
                Doc doc = LoadConfig(profileDir);
                if (doc == null) return null;
                Member m = doc.Find(doc.Root, LocaleKey);
                if (m == null) return null;
                string value = doc.StringValue(m);
                return string.IsNullOrEmpty(value) ? null : value;
            }
            catch (Exception e)
            {
                if (e is ProfileGuardException || IsIoError(e)) return null;
                throw;
            }
        }

        public static string Begin(string profileDir, string stateDir)
        {
            lock (Gate)
            {
                return Guard(delegate
                {
                    string profile = RequireProfile(profileDir);
                    string statePath = RequireStatePath(stateDir);

                    State state = LoadState(statePath);
                    string devPath = Path.Combine(profile, DevFile);
                    Doc dev = LoadDoc(devPath, DevFile, null, false);
                    Member devMember = dev == null ? null : dev.Find(dev.Root, DevKey);
                    string devRaw = devMember == null ? null : dev.Raw(devMember);
                    if (devRaw != null && devRaw != "true" && devRaw != "false")
                        throw new ProfileGuardException(DevFile + " 中的 allowDevTools 不是布尔值，已停止修改。请修正或删除该文件后重试。");

                    if (state == null)
                    {
                        state = new State();
                        state.DevExisted = dev != null;
                        state.DevValue = devRaw;

                        Doc config = LoadConfig(profile);
                        if (config != null)
                            state.Locale = Recordable(config, config.Find(config.Root, LocaleKey));

                        foreach (KeyValuePair<string, string> acct in FindAccounts(profile))
                        {
                            Doc doc = LoadDoc(acct.Value, AccountLabel(acct.Key), AccountKey, true);
                            if (doc == null) continue;
                            Obj inner;
                            Member m = AccountLocale(doc, out inner);
                            string recorded = Recordable(doc, m);
                            if (recorded != null) state.Accounts[acct.Key] = recorded;
                        }

                        // The record must be on disk before the profile is touched.
                        Directory.CreateDirectory(Path.GetDirectoryName(statePath));
                        WriteAtomic(statePath, Encoding.UTF8.GetBytes(state.Serialize()), false);
                    }

                    if (dev == null)
                        WriteAtomic(devPath, Encoding.ASCII.GetBytes("{\n  \"" + DevKey + "\": true\n}"), false);
                    else if (devRaw != "true")
                        dev.Save(dev.Set(dev.Root, DevKey, "true"));

                    return state.EffectivePrevious();
                });
            }
        }

        public static string PreviousLocale(string stateDir)
        {
            try
            {
                if (string.IsNullOrEmpty(stateDir)) return null;
                State state = LoadState(RequireStatePath(stateDir));
                return state == null ? null : state.EffectivePrevious();
            }
            catch (Exception e)
            {
                if (e is ProfileGuardException || IsIoError(e)) return null;
                throw;
            }
        }

        public static bool HasPendingRestore(string stateDir)
        {
            try
            {
                return !string.IsNullOrEmpty(stateDir) && File.Exists(Path.Combine(stateDir, StateFile));
            }
            catch (Exception e)
            {
                if (IsIoError(e)) return false;
                throw;
            }
        }

        public static void End(string profileDir, string stateDir)
        {
            lock (Gate)
            {
                Guard(delegate
                {
                    string statePath = RequireStatePath(stateDir);
                    State state = LoadState(statePath);
                    if (state == null) return null;
                    string profile = RequireProfile(profileDir);

                    // Parse and plan every change before writing anything.
                    List<Change> changes = new List<Change>();

                    Doc dev = LoadDoc(Path.Combine(profile, DevFile), DevFile, null, true);
                    if (dev != null)
                    {
                        Member m = dev.Find(dev.Root, DevKey);
                        string edited = null;
                        if (state.DevValue != null)
                        {
                            if (m == null || dev.Raw(m) != state.DevValue)
                                edited = dev.Set(dev.Root, DevKey, state.DevValue);
                        }
                        else if (!state.DevExisted && dev.Root.Members.Count == (m == null ? 0 : 1))
                        {
                            Change del = new Change();
                            del.Doc = dev;
                            del.Delete = true;
                            changes.Add(del);
                        }
                        else if (m != null)
                            edited = dev.Remove(dev.Root, m);
                        if (edited != null) changes.Add(Change.Edit(dev, edited));
                    }

                    Doc config = LoadConfig(profile);
                    if (config != null)
                        PlanLocale(changes, config, config.Root, config.Find(config.Root, LocaleKey), state.Locale);

                    foreach (KeyValuePair<string, string> acct in FindAccounts(profile))
                    {
                        Doc doc = LoadDoc(acct.Value, AccountLabel(acct.Key), AccountKey, true);
                        if (doc == null) continue;
                        Obj inner;
                        Member m = AccountLocale(doc, out inner);
                        string original;
                        state.Accounts.TryGetValue(acct.Key, out original);
                        PlanLocale(changes, doc, inner, m, original);
                    }

                    foreach (Change c in changes) c.Apply();
                    DeleteFile(statePath);
                    return null;
                });
            }
        }

        // True when End would have to rewrite a locale value, which is only safe while Claude is stopped.
        public static bool NeedsOfflineRestore(string profileDir, string stateDir)
        {
            lock (Gate)
            {
                try
                {
                    State state = LoadState(RequireStatePath(stateDir));
                    if (state == null) return false;
                    string profile = RequireProfile(profileDir);
                    List<Change> changes = new List<Change>();
                    Doc config = LoadConfig(profile);
                    if (config != null)
                        PlanLocale(changes, config, config.Root, config.Find(config.Root, LocaleKey), state.Locale);
                    foreach (KeyValuePair<string, string> acct in FindAccounts(profile))
                    {
                        Doc doc = LoadDoc(acct.Value, AccountLabel(acct.Key), AccountKey, true);
                        if (doc == null) continue;
                        Obj inner;
                        Member m = AccountLocale(doc, out inner);
                        string original;
                        state.Accounts.TryGetValue(acct.Key, out original);
                        PlanLocale(changes, doc, inner, m, original);
                    }
                    return changes.Count > 0;
                }
                catch (Exception e)
                {
                    if (e is ProfileGuardException || IsIoError(e)) return true;
                    throw;
                }
            }
        }

        // ------------------------------------------------------------------ planning

        sealed class Change
        {
            public Doc Doc;
            public string Text;
            public bool Delete;

            public static Change Edit(Doc doc, string text)
            {
                Change c = new Change();
                c.Doc = doc;
                c.Text = text;
                return c;
            }

            public void Apply()
            {
                if (Delete) DeleteFile(Doc.Path);
                else Doc.Save(Text);
            }
        }

        static void PlanLocale(List<Change> changes, Doc doc, Obj obj, Member m, string original)
        {
            if (m == null || !IsTarget(doc.StringValue(m))) return;
            if (original == null)
            {
                changes.Add(Change.Edit(doc, doc.Remove(obj, m)));
                return;
            }
            if (IsTarget(DecodeRecorded(original))) return;
            changes.Add(Change.Edit(doc, doc.Set(obj, LocaleKey, original)));
        }

        static bool IsTarget(string value)
        {
            return value != null && string.Equals(value, TargetLocale, StringComparison.OrdinalIgnoreCase);
        }

        static Member AccountLocale(Doc doc, out Obj inner)
        {
            inner = null;
            Member outer = doc.Find(doc.Root, AccountKey);
            if (outer == null || outer.Child == null) return null;
            inner = outer.Child;
            return doc.Find(inner, LocaleKey);
        }

        // Returns the canonical JSON token to remember, or null when the key is absent.
        static string Recordable(Doc doc, Member m)
        {
            if (m == null) return null;
            string raw = doc.Raw(m);
            if (raw[0] == '{' || raw[0] == '[')
                throw new ProfileGuardException(doc.Label + " 中的 locale 格式异常，已停止修改。");
            if (raw[0] == '"')
            {
                string value = doc.StringValue(m);
                if (value.Length > MaxRecordedLength)
                    throw new ProfileGuardException(doc.Label + " 中的 locale 过长，已停止修改。");
                return Quote(value);
            }
            if (raw.Length > MaxRecordedLength)
                throw new ProfileGuardException(doc.Label + " 中的 locale 格式异常，已停止修改。");
            return raw;
        }

        static string DecodeRecorded(string raw)
        {
            if (raw == null || raw[0] != '"') return null;
            return DecodeString(raw, 0, raw.Length);
        }

        static bool IsLocaleTag(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 40) return false;
            string[] parts = s.Split('-');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (p.Length < 2 || p.Length > (i == 0 ? 3 : 8)) return false;
                foreach (char c in p)
                {
                    bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                    bool digit = c >= '0' && c <= '9';
                    if (!letter && (i == 0 || !digit)) return false;
                }
            }
            return true;
        }

        // ------------------------------------------------------------------ state

        sealed class State
        {
            public bool DevExisted;
            public string DevValue;   // "true", "false" or null (absent)
            public string Locale;     // JSON token or null (absent)
            public SortedDictionary<string, string> Accounts =
                new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public string EffectivePrevious()
            {
                string v = DecodeRecorded(Locale);
                if (IsLocaleTag(v) && !IsTarget(v)) return v;
                foreach (string raw in Accounts.Values)
                {
                    v = DecodeRecorded(raw);
                    if (IsLocaleTag(v) && !IsTarget(v)) return v;
                }
                return FallbackLocale;
            }

            public string Serialize()
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("{\n  \"format\": 1,\n  \"devSettingsExisted\": ").Append(DevExisted ? "true" : "false");
                if (DevValue != null) sb.Append(",\n  \"allowDevTools\": ").Append(DevValue);
                if (Locale != null) sb.Append(",\n  \"locale\": ").Append(Locale);
                sb.Append(",\n  \"accountLocales\": {");
                bool first = true;
                foreach (KeyValuePair<string, string> kv in Accounts)
                {
                    sb.Append(first ? "\n    " : ",\n    ").Append(Quote(kv.Key)).Append(": ").Append(kv.Value);
                    first = false;
                }
                sb.Append(first ? "}\n}\n" : "\n  }\n}\n");
                return sb.ToString();
            }
        }

        static ProfileGuardException BadState(string path)
        {
            return new ProfileGuardException("还原记录已损坏，无法安全地继续：" + path);
        }

        static State LoadState(string path)
        {
            byte[] bytes = ReadFile(path);
            if (bytes == null) return null;
            try
            {
                Doc doc = Doc.Parse(bytes, path, StateFile, "accountLocales", true);
                Member format = doc.Find(doc.Root, "format");
                Member existed = doc.Find(doc.Root, "devSettingsExisted");
                Member accounts = doc.Find(doc.Root, "accountLocales");
                if (format == null || doc.Raw(format) != "1" || existed == null || accounts == null || accounts.Child == null)
                    throw BadState(path);
                string ex = doc.Raw(existed);
                if (ex != "true" && ex != "false") throw BadState(path);

                State s = new State();
                s.DevExisted = ex == "true";
                Member dev = doc.Find(doc.Root, DevKey);
                if (dev != null)
                {
                    s.DevValue = doc.Raw(dev);
                    if (!s.DevExisted || (s.DevValue != "true" && s.DevValue != "false")) throw BadState(path);
                }
                s.Locale = Recordable(doc, doc.Find(doc.Root, LocaleKey));
                foreach (Member m in accounts.Child.Members)
                {
                    if (s.Accounts.ContainsKey(m.Key)) throw BadState(path);
                    s.Accounts[m.Key] = Recordable(doc, m);
                }
                return s;
            }
            catch (ProfileGuardException)
            {
                throw BadState(path);
            }
        }

        // ------------------------------------------------------------------ files

        static string Guard(Func<string> body)
        {
            try { return body(); }
            catch (Exception e)
            {
                if (IsIoError(e))
                    throw new ProfileGuardException("读写 Claude 配置文件失败，请确认 Claude 已完全退出且文件可写。（" + e.Message + "）", e);
                throw;
            }
        }

        static bool IsIoError(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is SecurityException
                || e is ArgumentException || e is NotSupportedException;
        }

        static string NormalizeDir(string dir)
        {
            string full = Path.GetFullPath(dir);
            string root = Path.GetPathRoot(full);
            return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
        }

        static string RequireProfile(string profileDir)
        {
            if (string.IsNullOrEmpty(profileDir) || profileDir.Trim().Length == 0)
                throw new ProfileGuardException("未找到 Claude 配置目录。");
            string full = NormalizeDir(profileDir);
            if (!Directory.Exists(full))
                throw new ProfileGuardException("Claude 配置目录不存在：" + full);
            return full;
        }

        static string RequireStatePath(string stateDir)
        {
            if (string.IsNullOrEmpty(stateDir) || stateDir.Trim().Length == 0)
                throw new ProfileGuardException("未指定还原记录目录。");
            return Path.Combine(NormalizeDir(stateDir), StateFile);
        }

        static string AccountLabel(string id)
        {
            return SessionsDir + "/" + id + "/" + AccountFile;
        }

        static bool IsLink(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        // Only <profile>\local-agent-mode-sessions\<a>\<b>\cowork_account_settings.json is probed.
        static List<KeyValuePair<string, string>> FindAccounts(string profile)
        {
            List<KeyValuePair<string, string>> found = new List<KeyValuePair<string, string>>();
            string root = Path.Combine(profile, SessionsDir);
            if (!Directory.Exists(root) || IsLink(root)) return found;
            foreach (string a in Directory.GetDirectories(root))
            {
                string an = Path.GetFileName(a);
                if (Array.IndexOf(NonAccountDirs, an.ToLowerInvariant()) >= 0 || IsLink(a)) continue;
                foreach (string b in Directory.GetDirectories(a))
                {
                    string file = Path.Combine(b, AccountFile);
                    if (!File.Exists(file) || IsLink(b)) continue;
                    found.Add(new KeyValuePair<string, string>(an + "/" + Path.GetFileName(b), file));
                }
            }
            return found;
        }

        static byte[] ReadFile(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length > MaxFileBytes)
                            throw new ProfileGuardException("文件过大，已停止处理：" + Path.GetFileName(path));
                        byte[] buf = new byte[fs.Length];
                        int off = 0;
                        while (off < buf.Length)
                        {
                            int n = fs.Read(buf, off, buf.Length - off);
                            if (n <= 0) throw new IOException("unexpected end of file");
                            off += n;
                        }
                        return buf;
                    }
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                catch (IOException)
                {
                    if (attempt >= 4 || Directory.Exists(path)) throw;
                    Thread.Sleep(100 * (attempt + 1));
                }
            }
        }

        static void Retry(Action action)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { action(); return; }
                catch (Exception e)
                {
                    if (attempt >= 5 || !(e is IOException || e is UnauthorizedAccessException)) throw;
                    Thread.Sleep(80 * (attempt + 1));
                }
            }
        }

        static void DeleteFile(string path)
        {
            Retry(delegate { if (File.Exists(path)) File.Delete(path); });
        }

        static void WriteAtomic(string path, byte[] bytes, bool replace)
        {
            if (replace && IsLink(path))
                throw new ProfileGuardException("拒绝修改链接文件：" + Path.GetFileName(path));
            string tmp = Path.Combine(Path.GetDirectoryName(path),
                "." + Path.GetFileName(path) + ".claude-i18n-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp");
            try
            {
                using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (replace) Retry(delegate { File.Replace(tmp, path, null, true); });
                else Retry(delegate { File.Move(tmp, path); });
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        static Doc LoadDoc(string path, string label, string childKey, bool allowBom)
        {
            if (Directory.Exists(path))
                throw new ProfileGuardException(label + " 是一个目录而不是文件，已停止修改。");
            byte[] bytes = ReadFile(path);
            return bytes == null ? null : Doc.Parse(bytes, path, label, childKey, allowBom);
        }

        // Claude writes config.json through a write-ahead journal. A valid leftover journal is
        // what Claude will load on its next start, so it is the effective content.
        static Doc LoadConfig(string profile)
        {
            string path = Path.Combine(profile, ConfigFile);
            string journalPath = Path.Combine(profile, JournalFile);
            if (Directory.Exists(path))
                throw new ProfileGuardException(ConfigFile + " 是一个目录而不是文件，已停止修改。");
            byte[] bytes = ReadFile(path);
            byte[] journal = Directory.Exists(journalPath) ? null : ReadFile(journalPath);
            byte[] pending = journal == null ? null : PendingJournal(journal, bytes);
            if (pending != null)
            {
                Doc doc;
                try { doc = Doc.Parse(pending, path, ConfigFile, null, true); }
                catch (ProfileGuardException) { doc = null; } // Claude discards an unparsable journal.
                if (doc != null)
                {
                    doc.JournalPath = journalPath;
                    doc.JournalBody = pending;
                    doc.TargetExists = bytes != null;
                    return doc;
                }
            }
            return bytes == null ? null : Doc.Parse(bytes, path, ConfigFile, null, true);
        }

        // Format: "<sha256(body)> <base digest> <base digest>\n<body>"
        static byte[] PendingJournal(byte[] journal, byte[] current)
        {
            int nl = Array.IndexOf(journal, (byte)'\n');
            if (nl < 0) return null;
            string[] head = ToLatin1(journal, 0, nl).Split(' ');
            byte[] body = new byte[journal.Length - nl - 1];
            Buffer.BlockCopy(journal, nl + 1, body, 0, body.Length);
            if (head[0] != Sha256(body)) return null;
            string basis = current == null ? "-" : Sha256(current);
            return Array.IndexOf(head, basis, 1) >= 0 ? body : null;
        }

        static string Sha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                StringBuilder sb = new StringBuilder(64);
                foreach (byte b in sha.ComputeHash(data)) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ JSON

        // Documents are held one char per byte so untouched bytes round-trip exactly.
        static string ToLatin1(byte[] b, int off, int len)
        {
            char[] c = new char[len];
            for (int i = 0; i < len; i++) c[i] = (char)b[off + i];
            return new string(c);
        }

        static byte[] FromLatin1(string s)
        {
            byte[] b = new byte[s.Length];
            for (int i = 0; i < s.Length; i++) b[i] = (byte)s[i];
            return b;
        }

        static string Quote(string value)
        {
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20 || c > 0x7e) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        static string DecodeString(string s, int start, int end)
        {
            StringBuilder sb = new StringBuilder(end - start);
            List<byte> run = new List<byte>();
            int i = start + 1;
            while (i < end - 1)
            {
                char c = s[i];
                if (c != '\\') { run.Add((byte)c); i++; continue; }
                if (run.Count > 0) { sb.Append(Encoding.UTF8.GetString(run.ToArray())); run.Clear(); }
                char e = s[i + 1];
                i += 2;
                switch (e)
                {
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            if (run.Count > 0) sb.Append(Encoding.UTF8.GetString(run.ToArray()));
            return sb.ToString();
        }

        enum Tok { End, LBrace, RBrace, LBracket, RBracket, Colon, Comma, String, Scalar }

        sealed class JsonError : Exception
        {
            public readonly int Offset;
            public JsonError(int offset) { Offset = offset; }
        }

        sealed class Tokenizer
        {
            readonly string s;
            int pos;
            public Tok Kind;
            public int Start, End;

            public Tokenizer(string text, int offset) { s = text; pos = offset; Next(); }

            static bool IsDigit(char c) { return c >= '0' && c <= '9'; }
            static bool IsHex(char c) { return IsDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'); }

            public void Next()
            {
                while (pos < s.Length && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\n' || s[pos] == '\r')) pos++;
                Start = pos;
                if (pos >= s.Length) { Kind = Tok.End; End = pos; return; }
                char c = s[pos];
                switch (c)
                {
                    case '{': Single(Tok.LBrace); break;
                    case '}': Single(Tok.RBrace); break;
                    case '[': Single(Tok.LBracket); break;
                    case ']': Single(Tok.RBracket); break;
                    case ':': Single(Tok.Colon); break;
                    case ',': Single(Tok.Comma); break;
                    case '"': ScanString(); Kind = Tok.String; break;
                    case 't': Literal("true"); break;
                    case 'f': Literal("false"); break;
                    case 'n': Literal("null"); break;
                    default: ScanNumber(); Kind = Tok.Scalar; break;
                }
                End = pos;
            }

            void Single(Tok k) { Kind = k; pos++; }

            void Literal(string word)
            {
                if (pos + word.Length > s.Length || string.CompareOrdinal(s, pos, word, 0, word.Length) != 0)
                    throw new JsonError(pos);
                pos += word.Length;
                Kind = Tok.Scalar;
            }

            void ScanString()
            {
                pos++;
                while (true)
                {
                    if (pos >= s.Length) throw new JsonError(pos);
                    char c = s[pos];
                    if (c == '"') { pos++; return; }
                    if (c < 0x20) throw new JsonError(pos);
                    if (c == '\\')
                    {
                        pos++;
                        if (pos >= s.Length) throw new JsonError(pos);
                        char e = s[pos];
                        if (e == 'u')
                        {
                            for (int i = 1; i <= 4; i++)
                                if (pos + i >= s.Length || !IsHex(s[pos + i])) throw new JsonError(pos);
                            pos += 4;
                        }
                        else if ("\"\\/bfnrt".IndexOf(e) < 0) throw new JsonError(pos);
                    }
                    pos++;
                }
            }

            void Digits()
            {
                if (pos >= s.Length || !IsDigit(s[pos])) throw new JsonError(pos);
                while (pos < s.Length && IsDigit(s[pos])) pos++;
            }

            void ScanNumber()
            {
                if (s[pos] == '-') pos++;
                if (pos < s.Length && s[pos] == '0') pos++;
                else Digits();
                if (pos < s.Length && s[pos] == '.') { pos++; Digits(); }
                if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
                {
                    pos++;
                    if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                    Digits();
                }
            }
        }

        sealed class Member
        {
            public string Key;
            public int KeyStart, KeyEnd, ValueStart, ValueEnd;
            public Obj Child;
        }

        sealed class Obj
        {
            public int Open;
            public List<Member> Members = new List<Member>();
        }

        sealed class Doc
        {
            const int MaxDepth = 1100;
            public string Path, Label, Text;
            public Obj Root;
            public bool TargetExists = true;
            public string JournalPath;
            public byte[] JournalBody;
            bool allowBom;

            public static Doc Parse(byte[] bytes, string path, string label, string childKey, bool allowBom)
            {
                Doc d = new Doc();
                d.Path = path;
                d.Label = label;
                d.Text = ToLatin1(bytes, 0, bytes.Length);
                d.allowBom = allowBom;
                d.Root = d.ParseRoot(d.Text, childKey);
                return d;
            }

            Obj ParseRoot(string text, string childKey)
            {
                int offset = 0;
                if (text.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal))
                {
                    if (!allowBom)
                        throw new ProfileGuardException(Label + " 带有 UTF-8 BOM，Claude 无法读取该文件，已停止修改。请将其另存为无 BOM 的 UTF-8。");
                    offset = 3;
                }
                try
                {
                    Tokenizer t = new Tokenizer(text, offset);
                    if (t.Kind != Tok.LBrace)
                    {
                        if (t.Kind == Tok.End) throw new JsonError(t.Start);
                        SkipValue(t);
                        throw new ProfileGuardException(Label + " 的内容不是 JSON 对象，已停止修改。");
                    }
                    Obj root = ParseObject(t, text, childKey);
                    if (t.Kind != Tok.End) throw new JsonError(t.Start);
                    return root;
                }
                catch (JsonError e)
                {
                    throw new ProfileGuardException(Label + " 不是有效的 JSON（位置 " + e.Offset.ToString(CultureInfo.InvariantCulture) + "），已停止修改。请修复该文件后重试。");
                }
            }

            static void Expect(Tokenizer t, Tok k)
            {
                if (t.Kind != k) throw new JsonError(t.Start);
            }

            static Obj ParseObject(Tokenizer t, string text, string childKey)
            {
                Obj o = new Obj();
                o.Open = t.Start;
                t.Next();
                if (t.Kind == Tok.RBrace) { t.Next(); return o; }
                while (true)
                {
                    Expect(t, Tok.String);
                    Member m = new Member();
                    m.KeyStart = t.Start;
                    m.KeyEnd = t.End;
                    m.Key = DecodeString(text, t.Start, t.End);
                    t.Next();
                    Expect(t, Tok.Colon);
                    t.Next();
                    m.ValueStart = t.Start;
                    if (childKey != null && m.Key == childKey && t.Kind == Tok.LBrace)
                    {
                        m.Child = ParseObject(t, text, null);
                        m.ValueEnd = LastEnd(text, t.Start);
                    }
                    else m.ValueEnd = SkipValue(t);
                    o.Members.Add(m);
                    if (t.Kind == Tok.RBrace) { t.Next(); return o; }
                    Expect(t, Tok.Comma);
                    t.Next();
                }
            }

            static int LastEnd(string text, int nextStart)
            {
                int i = nextStart;
                while (i > 0 && (text[i - 1] == ' ' || text[i - 1] == '\t' || text[i - 1] == '\n' || text[i - 1] == '\r')) i--;
                return i;
            }

            // Validates one value without materializing it. Returns its end offset.
            static int SkipValue(Tokenizer t)
            {
                Stack<Tok> open = new Stack<Tok>();
                while (true)
                {
                    // value expected
                    int end = t.End;
                    switch (t.Kind)
                    {
                        case Tok.String:
                        case Tok.Scalar:
                            t.Next();
                            break;
                        case Tok.LBrace:
                        case Tok.LBracket:
                            if (open.Count >= MaxDepth) throw new JsonError(t.Start);
                            Tok kind = t.Kind;
                            t.Next();
                            if (t.Kind == (kind == Tok.LBrace ? Tok.RBrace : Tok.RBracket))
                            {
                                end = t.End;
                                t.Next();
                                break;
                            }
                            open.Push(kind);
                            if (kind == Tok.LBrace) SkipKey(t);
                            continue;
                        default:
                            throw new JsonError(t.Start);
                    }

                    // after a value
                    bool more = false;
                    while (open.Count > 0)
                    {
                        Tok kind = open.Peek();
                        if (t.Kind == Tok.Comma)
                        {
                            t.Next();
                            if (kind == Tok.LBrace) SkipKey(t);
                            more = true;
                            break;
                        }
                        Expect(t, kind == Tok.LBrace ? Tok.RBrace : Tok.RBracket);
                        open.Pop();
                        end = t.End;
                        t.Next();
                    }
                    if (!more) return end;
                }
            }

            static void SkipKey(Tokenizer t)
            {
                Expect(t, Tok.String);
                t.Next();
                Expect(t, Tok.Colon);
                t.Next();
            }

            public Member Find(Obj o, string key)
            {
                Member hit = null;
                foreach (Member m in o.Members)
                {
                    if (!string.Equals(m.Key, key, StringComparison.Ordinal)) continue;
                    if (hit != null)
                        throw new ProfileGuardException(Label + " 中存在重复的 " + key + " 字段，已停止修改。");
                    hit = m;
                }
                return hit;
            }

            public string Raw(Member m) { return Text.Substring(m.ValueStart, m.ValueEnd - m.ValueStart); }

            public string StringValue(Member m)
            {
                return Text[m.ValueStart] == '"' ? DecodeString(Text, m.ValueStart, m.ValueEnd) : null;
            }

            string Splice(int start, int end, string insert)
            {
                return string.Concat(Text.Substring(0, start), insert, Text.Substring(end));
            }

            public string Set(Obj o, string key, string raw)
            {
                Member m = Find(o, key);
                if (m != null) return Splice(m.ValueStart, m.ValueEnd, raw);
                if (o.Members.Count == 0)
                    // No added whitespace, so removing it again restores the original bytes.
                    return Splice(o.Open + 1, o.Open + 1, Quote(key) + ": " + raw);
                Member first = o.Members[0];
                Member last = o.Members[o.Members.Count - 1];
                string gap = Text.Substring(o.Open + 1, first.KeyStart - o.Open - 1);
                string colon = Text.Substring(last.KeyEnd, last.ValueStart - last.KeyEnd);
                return Splice(last.ValueEnd, last.ValueEnd, "," + gap + Quote(key) + colon + raw);
            }

            public string Remove(Obj o, Member m)
            {
                int i = o.Members.IndexOf(m);
                if (o.Members.Count == 1) return Splice(m.KeyStart, m.ValueEnd, "");
                if (i < o.Members.Count - 1) return Splice(m.KeyStart, o.Members[i + 1].KeyStart, "");
                return Splice(o.Members[i - 1].ValueEnd, m.ValueEnd, "");
            }

            public void Save(string edited)
            {
                ParseRoot(edited, null);
                if (JournalPath != null)
                {
                    // Land the pending journal first, exactly as Claude would, so the edit
                    // below cannot invalidate settings Claude has not committed yet.
                    WriteAtomic(Path, JournalBody, TargetExists);
                    DeleteFile(JournalPath);
                    TargetExists = true;
                }
                WriteAtomic(Path, FromLatin1(edited), TargetExists);
            }
        }
    }
}
