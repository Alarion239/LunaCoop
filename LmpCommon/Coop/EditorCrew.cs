using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LmpCommon.Coop
{
    /// <summary>
    /// Who sits where in the shared build: for each crewed part (by persistent id) the kerbal in each seat, "" for an
    /// empty seat. A part that isn't listed hasn't been decided yet. Written on one line with control characters as
    /// separators, which no kerbal name contains: part ids in ascending order, so equal crews give equal text.
    /// </summary>
    public static class EditorCrew
    {
        private const char PartSep = '\u001e';
        private const char IdSep = '\u001d';
        private const char SeatSep = '\u001f';

        public static Dictionary<uint, string[]> Parse(string text)
        {
            var crew = new Dictionary<uint, string[]>();
            if (string.IsNullOrEmpty(text)) return crew;
            foreach (var entry in text.Split(PartSep))
            {
                var at = entry.IndexOf(IdSep);
                if (at <= 0) continue;
                if (!uint.TryParse(entry.Substring(0, at), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id == 0) continue;
                crew[id] = entry.Substring(at + 1).Split(SeatSep);
            }
            return crew;
        }

        public static string Format(Dictionary<uint, string[]> crew)
        {
            var ids = new List<uint>(crew.Keys);
            ids.Sort();
            var sb = new StringBuilder();
            foreach (var id in ids)
            {
                var seats = crew[id] ?? new string[0];
                if (sb.Length > 0) sb.Append(PartSep);
                sb.Append(id.ToString(CultureInfo.InvariantCulture)).Append(IdSep);
                for (var i = 0; i < seats.Length; i++)
                {
                    if (i > 0) sb.Append(SeatSep);
                    sb.Append(Clean(seats[i]));
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// The build's crew with the given parts' seats replaced (an empty seat list is kept: "decided, nobody aboard")
        /// and parts that no longer exist dropped.
        /// </summary>
        public static string Merge(string current, Dictionary<uint, string[]> changed, Func<uint, bool> exists, bool unique = true)
        {
            var crew = Parse(current);
            if (!unique)
            {
                foreach (var kv in changed) crew[kv.Key] = kv.Value;
                return Drop(crew, exists);
            }
            // A kerbal seated by this change leaves any other seat it had (two players dragging the same kerbal into
            // different pods at once: the later one gets them).
            var seated = new HashSet<string>();
            foreach (var kv in changed)
                foreach (var name in kv.Value ?? new string[0])
                    if (!string.IsNullOrEmpty(name)) seated.Add(name);
            foreach (var id in new List<uint>(crew.Keys))
            {
                if (changed.ContainsKey(id)) continue;
                var seats = crew[id];
                for (var i = 0; i < seats.Length; i++)
                    if (seated.Contains(seats[i] ?? string.Empty)) seats[i] = string.Empty;
            }
            foreach (var kv in changed) crew[kv.Key] = kv.Value;
            return Drop(crew, exists);
        }

        private static string Drop(Dictionary<uint, string[]> crew, Func<uint, bool> exists)
        {
            var gone = new List<uint>();
            foreach (var id in crew.Keys)
                if (!exists(id)) gone.Add(id);
            foreach (var id in gone) crew.Remove(id);
            return Format(crew);
        }

        public static bool SameSeats(string[] a, string[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
                if ((a[i] ?? string.Empty) != (b[i] ?? string.Empty)) return false;
            return true;
        }

        private static string Clean(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return name.IndexOf(PartSep) < 0 && name.IndexOf(IdSep) < 0 && name.IndexOf(SeatSep) < 0 && name.IndexOf('\n') < 0
                ? name
                : name.Replace(PartSep, ' ').Replace(IdSep, ' ').Replace(SeatSep, ' ').Replace('\n', ' ');
        }
    }
}
