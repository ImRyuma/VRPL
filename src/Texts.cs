using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace VRPerformanceLogger
{
    /// <summary>
    /// Interface texts of the window and the tray menu, from the same locales\*.json files as the viewer ("app.*" keys).
    /// A missing key falls back to English, then to the key itself.
    /// </summary>
    internal static class Texts
    {
        public static readonly string[] Languages = { "auto", "en", "fr", "de", "es", "it", "pt-BR", "ru", "ja", "ko", "zh-CN" };
        /// <summary>Windows' display language, captured before Main sets the invariant culture.</summary>
        public static CultureInfo SystemUi = CultureInfo.CurrentUICulture;
        static Dictionary<string, string> current = new Dictionary<string, string>(), english = new Dictionary<string, string>();
        public static string Lang = "en";

        /// <summary>"auto" picks Windows' display language when it is one of ours, else English.</summary>
        public static string Resolve(string setting)
        {
            if (setting != null && setting != "auto" && Languages.Contains(setting)) return setting;
            string n = SystemUi.Name.ToLowerInvariant();
            if (n.StartsWith("zh")) return "zh-CN";
            if (n.StartsWith("pt")) return "pt-BR";
            string two = SystemUi.TwoLetterISOLanguageName;
            return Languages.Contains(two) && two != "auto" ? two : "en";
        }

        public static void Load(string setting)
        {
            Lang = Resolve(setting);
            english = Read("en");
            current = Lang == "en" ? english : Read(Lang);
        }

        /// <summary>The language's own name ("Français"), for the language list.</summary>
        public static string NameOf(string lang)
        {
            string v;
            lock (names)
            {
                if (!names.TryGetValue(lang, out v)) names[lang] = v = Read(lang).TryGetValue("language.name", out v) ? v : lang;   // one file read per language
                return v;
            }
        }

        static readonly Dictionary<string, string> names = new Dictionary<string, string>();

        static Dictionary<string, string> Read(string lang)
        {
            try
            {
                string f = Path.Combine(ViewerServer.FindDir("locales"), lang + ".json");
                if (!File.Exists(f)) return new Dictionary<string, string>();
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                return d.Where(kv => kv.Value is string).ToDictionary(kv => kv.Key, kv => (string)kv.Value);
            }
            catch (Exception ex) { Log.ErrorOnce("locale:" + lang, "locale " + lang + " unreadable", ex); return new Dictionary<string, string>(); }
        }

        /// <summary>The text for key, with {name} placeholders replaced by the given pairs.</summary>
        public static string T(string key, params object[] kv)
        {
            string s;
            if (!current.TryGetValue(key, out s) && !english.TryGetValue(key, out s)) s = key;
            for (int i = 0; i + 1 < kv.Length; i += 2) s = s.Replace("{" + kv[i] + "}", Convert.ToString(kv[i + 1], CultureInfo.InvariantCulture));
            return s;
        }
    }
}
