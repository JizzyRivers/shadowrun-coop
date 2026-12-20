using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ShadowrunCoop
{
    /// <summary>
    /// Rewrites dialogue text for a party of several players. Pure string logic (no Unity), so it can be unit tested on its own.
    /// The game writes lines like "Hey $(l.name), $(l.he) looks like $(l.guy) who ..." for one player;
    /// with two or more players that becomes "Hey Rook and Vex, they look like chummers who ...".
    /// Token syntax: $(l.x) as written, $++(l.x) ALL UPPER, $+(l.x) Upper first, $-(l.x) lower. l = listener, s = speaker.
    /// </summary>
    public static class MultiText
    {
        static readonly Regex Token = new Regex(@"\$(\+\+|\+|-)?\((l|s)\.([a-z_]+)\)", RegexOptions.IgnoreCase);
        static readonly Regex NextWord = new Regex(@"^(\s+)([A-Za-z']+)");

        public static string JoinNames(IList<string> names)
        {
            if (names.Count == 0) return "";
            if (names.Count == 1) return names[0];
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < names.Count; i++)
            {
                if (i > 0) sb.Append(i == names.Count - 1 ? " and " : ", ");
                sb.Append(names[i]);
            }
            return sb.ToString();
        }

        /// <param name="names">street names of every player in the party; fewer than 2 leaves the text alone</param>
        public static string Rewrite(string text, IList<string> names, bool listenerIsPlayer, bool speakerIsPlayer)
        {
            if (string.IsNullOrEmpty(text) || names == null || names.Count < 2 || text.IndexOf('$') < 0) return text;
            StringBuilder sb = new StringBuilder();
            int pos = 0;
            Match m = Token.Match(text);
            while (m.Success)
            {
                bool listener = string.Equals(m.Groups[2].Value, "l", StringComparison.OrdinalIgnoreCase);
                bool applies = listener ? listenerIsPlayer : speakerIsPlayer;
                string key = m.Groups[3].Value.ToLowerInvariant();
                string mode = m.Groups[1].Value;
                string rep = applies ? Replacement(key, names) : null;
                if (rep == null) { m = m.NextMatch(); continue; }       // untouched, copied later with the surrounding text
                sb.Append(text, pos, m.Index - pos);
                rep = Case(rep, mode);
                if (key == "guy" || key == "man")
                {   // "a guy" -> "chummers", not "a chummers"
                    Match art = Regex.Match(sb.ToString(), @"\b([Aa]n?)\s+$");
                    if (art.Success) { sb.Length = art.Index; if (char.IsUpper(art.Groups[1].Value[0])) rep = char.ToUpperInvariant(rep[0]) + rep.Substring(1); }
                }
                pos = m.Index + m.Length;
                // grammar: "he looks" -> "they look", "A is" -> "A and B are", "he's" -> "they're"
                bool pronounSubject = key == "he";
                bool subject = pronounSubject || key == "name" || key == "fullname" || key == "firstname" || key == "lastname";
                if (subject)
                {
                    string rest = text.Substring(pos);
                    if (pronounSubject && rest.StartsWith("'s"))
                    {   // "he's been" = he has -> they've, "he's sharp" = he is -> they're
                        Match nw = NextWord.Match(rest.Substring(2));
                        string after = nw.Success ? nw.Groups[2].Value.ToLowerInvariant() : "";
                        bool have = after == "been" || after == "got" || after == "gotten" || after == "had" || after == "done" || after == "seen" || after == "always";
                        rep += Case(have ? "'ve" : "'re", mode == "++" ? "++" : ""); pos += 2;
                    }
                    else
                    {
                        Match w = NextWord.Match(rest);
                        if (w.Success)
                        {
                            string agreed = Agree(w.Groups[2].Value, char.IsLower(w.Groups[2].Value[0]));
                            if (agreed != null) { sb.Append(rep); sb.Append(w.Groups[1].Value); sb.Append(agreed); pos += w.Length; m = Token.Match(text, pos); continue; }
                        }
                    }
                }
                sb.Append(rep);
                m = Token.Match(text, pos);
            }
            sb.Append(text, pos, text.Length - pos);
            return sb.ToString();
        }

        static string Replacement(string key, IList<string> names)
        {
            switch (key)
            {
                case "name": case "firstname": case "lastname": case "fullname": return JoinNames(names);
                case "he": return "they";
                case "his": case "hisher": return "their";
                case "him": return "them";
                case "guy": case "man": case "sir": return "chummers";
                case "honorific": return "";
                default: return null;      // race, sex, ... stay as the game writes them
            }
        }

        static string Case(string s, string mode)
        {
            if (mode == "++") return s.ToUpperInvariant();
            if (mode == "+") return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
            if (mode == "-") return s.ToLowerInvariant();
            return s;
        }

        static readonly Dictionary<string, string> Irregular = new Dictionary<string, string>
        {
            { "is", "are" }, { "was", "were" }, { "has", "have" }, { "does", "do" },
            { "isn't", "aren't" }, { "wasn't", "weren't" }, { "hasn't", "haven't" }, { "doesn't", "don't" }
        };
        static readonly HashSet<string> NotVerbs = new HashSet<string> { "this", "his", "as", "us", "yes", "plus", "always", "perhaps", "its", "thus", "us" };

        /// <summary>The verb that follows a plural subject, or null to leave the word alone.</summary>
        static string Agree(string word, bool allowRegular)
        {
            string lower = word.ToLowerInvariant(); string outp;
            if (Irregular.TryGetValue(lower, out outp)) return Keep(word, outp);
            if (!allowRegular || lower.Length < 4 || !lower.EndsWith("s") || lower.EndsWith("ss") || lower.EndsWith("us") || lower.EndsWith("'s") || NotVerbs.Contains(lower)) return null;
            if (lower.EndsWith("ies")) return Keep(word, lower.Substring(0, lower.Length - 3) + "y");
            if (lower.EndsWith("ches") || lower.EndsWith("shes") || lower.EndsWith("xes") || lower.EndsWith("zes") || lower.EndsWith("oes")) return Keep(word, lower.Substring(0, lower.Length - 2));
            return Keep(word, lower.Substring(0, lower.Length - 1));
        }

        static string Keep(string original, string replacement)
        {
            if (original.Length > 0 && char.IsUpper(original[0]) && replacement.Length > 0) return char.ToUpperInvariant(replacement[0]) + replacement.Substring(1);
            return replacement;
        }
    }
}
