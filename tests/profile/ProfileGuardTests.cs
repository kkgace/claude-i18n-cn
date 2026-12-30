using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using ClaudeI18n;

static class ProfileGuardTests
{
    static string fixtures, work, profile, state;
    static int passed, failed, counter;
    static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

    static int Main(string[] args)
    {
        fixtures = args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures");
        work = Path.Combine(Path.GetTempPath(), "pg-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string oldOverride = Environment.GetEnvironmentVariable("CLAUDE_I18N_PROFILE");
        string oldLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        try
        {
            Run("find profile", TestFind);
            Run("fresh profile round trip", TestFresh);
            Run("existing dev settings exact", TestDevExact);
            Run("created dev file keeps foreign keys", TestDevForeign);
            Run("idempotent begin and end", TestIdempotent);
            Run("locale restore surgical", TestLocaleRestore);
            Run("absent locale removed", TestLocaleRemoved);
            Run("user choice respected", TestUserChoice);
            Run("previous locale fallback", TestPrevious);
            Run("state holds only needed values", TestStateMinimal);
            Run("malformed refused", TestMalformed);
            Run("escapes, bom, odd bytes", TestEncoding);
            Run("config journal", TestJournal);
            Run("failed write leaves no temp files", TestWriteFailure);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_I18N_PROFILE", oldOverride);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", oldLocal);
            if (Directory.Exists(work)) Directory.Delete(work, true);
        }
        Console.WriteLine("{0} passed, {1} failed", passed, failed);
        return failed == 0 ? 0 : 1;
    }

    static void Run(string name, Action test)
    {
        string root = Path.Combine(work, (++counter).ToString());
        profile = Path.Combine(root, "Claude-3p");
        state = Path.Combine(root, "state");
        Directory.CreateDirectory(profile);
        try { test(); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e); }
    }

    // ---- helpers
    static void Ok(bool c, string what) { if (!c) throw new Exception("assert failed: " + what); }
    static void Eq(string expected, string actual, string what)
    {
        if (expected != actual) throw new Exception(what + ": expected <" + expected + "> got <" + actual + ">");
    }
    static void Throws(Action a, string what)
    {
        try { a(); }
        catch (ProfileGuardException e)
        {
            bool chinese = false;
            foreach (char c in e.Message) if (c >= 0x4e00 && c <= 0x9fff) chinese = true;
            Ok(chinese, what + ": message is Chinese");
            return;
        }
        throw new Exception("expected ProfileGuardException: " + what);
    }
    static string Fix(string n) { return Latin1.GetString(File.ReadAllBytes(Path.Combine(fixtures, n))); }
    // Git may rewrite fixture line endings on checkout, so pin them here.
    static string Fix(string n, string eol) { return Fix(n).Replace("\r\n", "\n").Replace("\n", eol); }
    static string Eol(string s) { return s.Contains("\r\n") ? "\r\n" : "\n"; }
    static string Swap(string s, string from, string to)
    {
        Ok(s.Contains(from), "fixture contains " + from);
        return s.Replace(from, to);
    }
    static string Dev { get { return Path.Combine(profile, "developer_settings.json"); } }
    static string Cfg { get { return Path.Combine(profile, "config.json"); } }
    static string Acct(string a, string b)
    {
        string d = Path.Combine(profile, "local-agent-mode-sessions", a, b);
        Directory.CreateDirectory(d);
        return Path.Combine(d, "cowork_account_settings.json");
    }
    static void Put(string p, string s) { File.WriteAllBytes(p, Latin1.GetBytes(s)); }
    static string Get(string p) { return Latin1.GetString(File.ReadAllBytes(p)); }
    static string Begin() { return ProfileGuard.Begin(profile, state); }
    static void End() { ProfileGuard.End(profile, state); }
    static Dictionary<string, object> Json(string p)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(p));
    }
    static string Sha(string s)
    {
        using (SHA256 h = SHA256.Create())
            return BitConverter.ToString(h.ComputeHash(Latin1.GetBytes(s))).Replace("-", "").ToLowerInvariant();
    }

    // ---- tests
    static void TestFind()
    {
        Environment.SetEnvironmentVariable("CLAUDE_I18N_PROFILE", profile);
        Eq(profile, ProfileGuard.FindProfileDir(), "override");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_PROFILE", profile + "-missing");
        Eq(null, ProfileGuard.FindProfileDir(), "missing override does not fall back");

        Environment.SetEnvironmentVariable("CLAUDE_I18N_PROFILE", null);
        string local = Path.Combine(Path.GetDirectoryName(profile), "local");
        Directory.CreateDirectory(local);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", local);
        Eq(null, ProfileGuard.FindProfileDir(), "absent");
        string virt = Path.Combine(local, "Packages", "Claude_pzs8sxrjxfjjc", "LocalCache", "Local", "Claude-3p");
        Directory.CreateDirectory(virt);
        Eq(virt, ProfileGuard.FindProfileDir(), "virtualized");
        string direct = Path.Combine(local, "Claude-3p");
        Directory.CreateDirectory(direct);
        Eq(direct, ProfileGuard.FindProfileDir(), "direct wins");
        Environment.SetEnvironmentVariable("CLAUDE_I18N_PROFILE", profile);
    }

    static void TestFresh()
    {
        Ok(!ProfileGuard.IsDevToolsEnabled(profile), "dev off");
        Eq(null, ProfileGuard.ReadLocale(profile), "no locale");
        Ok(!ProfileGuard.HasPendingRestore(state), "nothing pending");
        Eq(null, ProfileGuard.PreviousLocale(state), "no previous");
        End();
        Eq("en-US", Begin(), "fallback");
        Ok(ProfileGuard.IsDevToolsEnabled(profile), "dev on");
        Ok((bool)Json(Dev)["allowDevTools"], "valid json");
        Ok(ProfileGuard.HasPendingRestore(state), "pending");
        Ok(!File.Exists(Cfg), "config not created");
        End();
        Ok(!File.Exists(Dev), "dev deleted");
        Ok(!ProfileGuard.HasPendingRestore(state), "state deleted");
        Eq("0", Directory.GetFileSystemEntries(profile).Length.ToString(), "profile clean");
        Eq("0", Directory.GetFileSystemEntries(state).Length.ToString(), "state clean");
    }

    static void TestDevExact()
    {
        string[] cases = {
            Fix("dev-false.json", "\r\n"), Fix("dev-nokey.json", "\n"), Fix("dev-nokey.json", "\r\n"), "{}", "{ }", "{\n}\n", "{\"a\":1}",
            "{ \"a\" : 1 , \"b\":2 }", "{\"allowDevTools\":true}", "{\"allowDevTools\":false,\"x\":[]}",
            "{\"x\":\"}\\\"{\"}"
        };
        foreach (string c in cases)
        {
            Put(Dev, c);
            Begin();
            Ok(ProfileGuard.IsDevToolsEnabled(profile), "enabled for " + c);
            Ok((bool)Json(Dev)["allowDevTools"], "parses for " + c);
            if (c == Fix("dev-false.json", "\r\n"))
                Eq(Swap(c, "\"allowDevTools\" :  false", "\"allowDevTools\" :  true"), Get(Dev), "only value changed");
            if (c == Fix("dev-nokey.json", Eol(c)))
            {
                string nl = Eol(c);
                Eq(Swap(c, "\"allowDevTools\"" + nl + "}", "\"allowDevTools\"," + nl + "  \"allowDevTools\": true" + nl + "}"), Get(Dev), "insert matches style");
            }
            End();
            Eq(c, Get(Dev), "exact restore");
        }
        // Claude rewrote the file meanwhile: foreign key survives, ours goes.
        Put(Dev, "{\"a\":1}");
        Begin();
        Put(Dev, "{\n  \"allowDevTools\": true,\n  \"a\": 1,\n  \"b\": 2\n}");
        End();
        Eq("{\n  \"a\": 1,\n  \"b\": 2\n}", Get(Dev), "first member removed");
    }

    static void TestDevForeign()
    {
        Begin();
        Put(Dev, "{\"allowDevTools\":true,\"other\":1}");
        End();
        Eq("{\"other\":1}", Get(Dev), "foreign key kept");
    }

    static void TestIdempotent()
    {
        Put(Dev, "{\"allowDevTools\":false}");
        Put(Cfg, "{\"locale\":\"fr-FR\"}");
        Eq("fr-FR", Begin(), "first");
        Put(Cfg, "{\"locale\":\"zh-Hans\"}");
        Eq("fr-FR", Begin(), "second keeps original");
        Put(Dev, "{\"allowDevTools\":false}");
        Eq("fr-FR", Begin(), "third");
        Ok(ProfileGuard.IsDevToolsEnabled(profile), "re-enabled");
        Eq("fr-FR", ProfileGuard.PreviousLocale(state), "previous");
        End();
        End();
        Eq("{\"allowDevTools\":false}", Get(Dev), "dev restored");
        Eq("{\"locale\":\"fr-FR\"}", Get(Cfg), "locale restored");
    }

    static void TestLocaleRestore()
    {
        string cfg = Fix("config.json"), acct = Fix("account.json"), nul = Fix("account-null.json");
        string a1 = Acct("aaaaaaaa", "00000000"), a2 = Acct("bbbbbbbb", "11111111");
        Put(Cfg, cfg); Put(a1, acct); Put(a2, nul);
        Eq("ja-JP", ProfileGuard.ReadLocale(profile), "read");
        Eq("ja-JP", Begin(), "begin");
        Eq(cfg, Get(Cfg), "begin leaves config");
        Eq(acct, Get(a1), "begin leaves account");
        Put(Cfg, cfg.Replace("ja-JP", "zh-Hans"));
        Put(a1, acct.Replace("de-DE", "zh-Hans"));
        Put(a2, nul.Replace("null", "\"zh-Hans\""));
        End();
        Eq(cfg, Get(Cfg), "config restored");
        Eq(acct, Get(a1), "account restored");
        Eq(nul, Get(a2), "null restored");
    }

    static void TestLocaleRemoved()
    {
        string cfg = Fix("config-no-locale.json");
        string a1 = Acct("aaaaaaaa", "00000000"), a2 = Acct("cccccccc", "22222222");
        Put(Cfg, cfg);
        Put(a1, "{\"__account_profile\":{\"x\":1},\"y\":2}");
        Put(a2, "{\"y\":2}");
        Begin();
        string nl = Eol(cfg);
        Put(Cfg, Swap(cfg, "false" + nl + "}", "false," + nl + "\t\"locale\": \"zh-Hans\"" + nl + "}"));
        Put(a1, "{\"__account_profile\":{\"x\":1,\"locale\":\"zh-Hans\"},\"y\":2}");
        Put(a2, "{\"y\":2,\"__account_profile\":{\"locale\":\"zh-Hans\"}}");
        string a3 = Acct("dddddddd", "33333333");
        Put(a3, "{\n  \"__account_profile\": {\n    \"locale\": \"zh-Hans\",\n    \"z\": 3\n  }\n}");
        End();
        Eq(cfg, Get(Cfg), "config key removed");
        Eq("{\"__account_profile\":{\"x\":1},\"y\":2}", Get(a1), "account key removed");
        Eq("{\"y\":2,\"__account_profile\":{}}", Get(a2), "only key removed");
        Eq("{\n  \"__account_profile\": {\n    \"z\": 3\n  }\n}", Get(a3), "new account key removed");
    }

    static void TestUserChoice()
    {
        string a1 = Acct("aaaaaaaa", "00000000");
        Put(Cfg, "{\"locale\":\"en-US\"}");
        Put(a1, "{\"__account_profile\":{\"locale\":\"en-US\"}}");
        Begin();
        Put(Cfg, "{\"locale\":\"ko-KR\"}");
        Put(a1, "{\"__account_profile\":{\"locale\":\"zh-Hant\"}}");
        End();
        Eq("{\"locale\":\"ko-KR\"}", Get(Cfg), "config kept");
        Eq("{\"__account_profile\":{\"locale\":\"zh-Hant\"}}", Get(a1), "account kept");
    }

    static void TestPrevious()
    {
        Put(Cfg, "{\"locale\":\"zh-Hans\"}");
        Eq("en-US", Begin(), "never zh-Hans");
        Eq("en-US", ProfileGuard.PreviousLocale(state), "previous never zh-Hans");
        End();
        Eq("{\"locale\":\"zh-Hans\"}", Get(Cfg), "original zh-Hans kept");

        Put(Cfg, "{}");
        Put(Acct("aaaaaaaa", "00000000"), "{\"__account_profile\":{\"locale\":\"it-IT\"}}");
        Eq("it-IT", Begin(), "account fallback");
        End();
    }

    static void TestStateMinimal()
    {
        Put(Dev, "{\"secretish\":\"DEVSECRET\"}");
        Put(Cfg, "{\"token\":\"CFGSECRET\",\"locale\":\"en-US\"}");
        Put(Acct("aaaaaaaa", "00000000"), "{\"__account_profile\":{\"conversation_preferences\":\"ACCTSECRET\",\"locale\":\"en-US\"}}");
        Begin();
        string[] files = Directory.GetFiles(state);
        Ok(files.Length == 1, "one state file");
        Ok(!Get(files[0]).Contains("SECRET"), "no unrelated content");
        End();
    }

    static void TestMalformed()
    {
        string[] bad = {
            Fix("malformed.json"), "", "   ", "[]", "null", "{", "{\"a\":}", "{\"a\":01}", "{\"a\":1.}",
            "{\"a\":'x'}", "{a:1}", "{\"a\":\"\\x\"}", "{\"a\":\"\\u12G4\"}", "{\"a\":tru}", "{\"a\":[1,]}",
            "{} {}", "{\"a\":\"\n\"}", "// c\n{}", "{\"a\":[1}", "{\"a\" 1}", "{\"a\":1 \"b\":2}", "{\"a\":NaN}"
        };
        string a1 = Acct("aaaaaaaa", "00000000");
        foreach (string b in bad)
            foreach (string target in new[] { Dev, Cfg, a1 })
            {
                Put(target, b);
                Throws(delegate { Begin(); }, "begin " + b);
                Eq(b, Get(target), "untouched");
                Ok(!ProfileGuard.HasPendingRestore(state), "no state");
                if (target != Dev) Ok(!File.Exists(Dev), "dev not created");
                File.Delete(target);
            }

        Put(Dev, "{\"allowDevTools\":\"yes\"}");
        Throws(delegate { Begin(); }, "non-bool");
        Put(Dev, "{\"allowDevTools\":false,\"allowDevTools\":true}");
        Throws(delegate { Begin(); }, "duplicate");
        File.Delete(Dev);

        Put(Cfg, "{\"locale\":\"en-US\"}");
        Begin();
        string dev = Get(Dev);
        Put(Cfg, "{\"locale\":\"zh-Hans\"");
        Eq(null, ProfileGuard.ReadLocale(profile), "read malformed");
        Throws(End, "end malformed");
        Eq(dev, Get(Dev), "nothing written on end failure");
        Ok(ProfileGuard.HasPendingRestore(state), "state kept");
        Put(Cfg, "{\"locale\":\"zh-Hans\"}");
        End();
        Eq("{\"locale\":\"en-US\"}", Get(Cfg), "retry works");

        Begin();
        Put(Directory.GetFiles(state)[0], "{\"format\":1}");
        Ok(ProfileGuard.HasPendingRestore(state), "corrupt state still pending");
        Throws(End, "corrupt state");
        Throws(delegate { Begin(); }, "corrupt state begin");
    }

    static void TestEncoding()
    {
        string bom = "\u00EF\u00BB\u00BF";
        Put(Cfg, bom + "{\"\\u006cocale\":\"\\u0065n-US\",\"odd\":\"\u00FF\u00FE\"}");
        Eq("en-US", Begin(), "escaped key and value");
        Put(Cfg, bom + "{\"\\u006cocale\":\"zh-\\u0048ans\",\"odd\":\"\u00FF\u00FE\"}");
        End();
        Eq(bom + "{\"\\u006cocale\":\"en-US\",\"odd\":\"\u00FF\u00FE\"}", Get(Cfg), "bom and bytes preserved");

        Put(Dev, bom + "{}");
        Throws(delegate { Begin(); }, "bom in dev settings");
    }

    static void TestJournal()
    {
        string j = Cfg + ".journal";
        string disk = "{\"locale\":\"en-US\",\"n\":1}", pending = "{\"locale\":\"fr-FR\",\"n\":2}";
        Put(Cfg, disk);
        Put(j, Sha(pending) + " " + Sha(disk) + " .\n" + pending);
        Eq("fr-FR", Begin(), "journal content is effective");
        Ok(File.Exists(j), "begin leaves journal");

        string later = "{\"locale\":\"zh-Hans\",\"n\":3}";
        Put(j, Sha(later) + " " + Sha(disk) + " .\n" + later);
        End();
        Eq("{\"locale\":\"fr-FR\",\"n\":3}", Get(Cfg), "pending settings preserved");
        Ok(!File.Exists(j), "journal consumed");

        Put(j, Sha(later) + " " + Sha("stale") + " .\n" + later);
        Eq("fr-FR", ProfileGuard.ReadLocale(profile), "stale journal ignored");
    }

    static void TestWriteFailure()
    {
        Put(Dev, "{\"allowDevTools\":false}");
        File.SetAttributes(Dev, FileAttributes.ReadOnly);
        try { Throws(delegate { Begin(); }, "read-only"); }
        finally { File.SetAttributes(Dev, FileAttributes.Normal); }
        Eq("{\"allowDevTools\":false}", Get(Dev), "unchanged");
        Ok(Directory.GetFiles(profile).Length == 1, "no temp file");
        Begin();
        End();
        Eq("{\"allowDevTools\":false}", Get(Dev), "recovered");
    }
}
