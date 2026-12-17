using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LmpCommon.Coop
{
    /// <summary>
    /// A light ConfigNode (KSP's text format) that LmpCommon and the server can read and write: values and child
    /// nodes, in order. Written as "name = value" lines and "NAME { ... }" blocks.
    /// </summary>
    public sealed class CfgNode
    {
        public string Name = string.Empty;
        public readonly List<KeyValuePair<string, string>> Values = new List<KeyValuePair<string, string>>();
        public readonly List<CfgNode> Nodes = new List<CfgNode>();

        public CfgNode() { }
        public CfgNode(string name) { Name = name ?? string.Empty; }

        public void AddValue(string name, string value) => Values.Add(new KeyValuePair<string, string>(name, value ?? string.Empty));

        public string GetValue(string name)
        {
            foreach (var v in Values)
                if (v.Key == name) return v.Value;
            return null;
        }

        public CfgNode AddNode(string name)
        {
            var n = new CfgNode(name);
            Nodes.Add(n);
            return n;
        }

        /// <summary>Values and child nodes, without this node's own name and braces.</summary>
        public string WriteBody()
        {
            var sb = new StringBuilder();
            WriteBody(sb, 0);
            return sb.ToString();
        }

        public string Write()
        {
            var sb = new StringBuilder();
            Write(sb, 0);
            return sb.ToString();
        }

        private void Write(StringBuilder sb, int indent)
        {
            sb.Append('\t', indent).Append(Name).Append('\n');
            sb.Append('\t', indent).Append("{\n");
            WriteBody(sb, indent + 1);
            sb.Append('\t', indent).Append("}\n");
        }

        private void WriteBody(StringBuilder sb, int indent)
        {
            foreach (var v in Values)
                sb.Append('\t', indent).Append(v.Key).Append(" = ").Append(v.Value).Append('\n');
            foreach (var n in Nodes)
                n.Write(sb, indent);
        }

        /// <summary>Parses the body of a node (what <see cref="WriteBody()"/> writes).</summary>
        public static CfgNode ParseBody(string text, string name = "")
        {
            var root = new CfgNode(name);
            var stack = new Stack<CfgNode>();
            stack.Push(root);
            string pendingName = null;
            var lines = (text ?? string.Empty).Split('\n');
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("//")) continue;
                if (line == "{")
                {
                    var n = stack.Peek().AddNode(pendingName ?? string.Empty);
                    pendingName = null;
                    stack.Push(n);
                    continue;
                }
                if (line == "}")
                {
                    pendingName = null;
                    if (stack.Count > 1) stack.Pop();
                    continue;
                }
                if (pendingName != null)
                {
                    // A bare word not followed by "{": keep it as an empty value rather than lose it.
                    stack.Peek().AddValue(pendingName, string.Empty);
                    pendingName = null;
                }
                var eq = line.IndexOf('=');
                if (eq < 0)
                {
                    pendingName = line;
                    continue;
                }
                stack.Peek().AddValue(line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim());
            }
            if (pendingName != null) stack.Peek().AddValue(pendingName, string.Empty);
            return root;
        }

        public CfgNode Clone()
        {
            var c = new CfgNode(Name);
            c.Values.AddRange(Values);
            foreach (var n in Nodes) c.Nodes.Add(n.Clone());
            return c;
        }
    }

    public enum EditorOpKind
    {
        /// <summary>A new part (or one that replaces the record): Text is the whole record.</summary>
        Create = 0,
        /// <summary>Entries of an existing part changed: Text is a patch (see <see cref="EditorRecord.MakePatch"/>).</summary>
        Patch = 1,
        /// <summary>The part is gone.</summary>
        Remove = 2,
    }

    public struct EditorOp
    {
        public int Kind;
        public uint Id;
        public string Text;

        public EditorOp(EditorOpKind kind, uint id, string text)
        {
            Kind = (int)kind;
            Id = id;
            Text = text ?? string.Empty;
        }

        public EditorOpKind OpKind => (EditorOpKind)Kind;
    }

    /// <summary>
    /// A part record: the body of the part's PART node in KSP's craft format, with every reference to another part
    /// written as name_persistentId. A record is split into entries with stable keys, so two players changing
    /// different entries of one part (e.g. each attaching something to a different node of a tank) both keep their
    /// change.
    /// </summary>
    public static class EditorRecord
    {
        public const string KeyMarker = "__key";
        public const string DeleteMarker = "__del";

        public struct Entry
        {
            public string Key;
            public bool IsNode;
            public string Name;
            public string Value;
            public CfgNode Node;

            public string Text => IsNode ? Node.Write() : Name + " = " + Value;
        }

        /// <summary>Entries of a record, values first, each with its merge key.</summary>
        public static List<Entry> Entries(CfgNode rec)
        {
            var list = new List<Entry>(rec.Values.Count + rec.Nodes.Count);
            var counts = new Dictionary<string, int>();
            foreach (var v in rec.Values)
                list.Add(new Entry { Key = ValueKey(v.Key, v.Value, counts), Name = v.Key, Value = v.Value });
            counts.Clear();
            foreach (var n in rec.Nodes)
                list.Add(new Entry { Key = NodeKey(n, counts), IsNode = true, Name = n.Name, Node = n });
            return list;
        }

        private static string Occurrence(string key, Dictionary<string, int> counts)
        {
            counts.TryGetValue(key, out var i);
            counts[key] = i + 1;
            return i == 0 ? key : key + "#" + i.ToString(CultureInfo.InvariantCulture);
        }

        private static string ValueKey(string name, string value, Dictionary<string, int> counts)
        {
            switch (name)
            {
                case "link":
                case "sym":
                    return Occurrence(name + ":" + IdText(value), counts);
                case "attN":
                    {
                        var comma = value.IndexOf(',');
                        return Occurrence("attN:" + (comma < 0 ? value : value.Substring(0, comma)), counts);
                    }
                default:
                    return Occurrence(name, counts);
            }
        }

        private static string NodeKey(CfgNode n, Dictionary<string, int> counts)
        {
            if (n.Name == "RESOURCE")
                return Occurrence("RESOURCE:" + (n.GetValue("name") ?? string.Empty), counts);
            // MODULE, EVENTS, ACTIONS, PARTDATA...: by position among nodes of that name (modules come from the part's config, in order).
            counts.TryGetValue(n.Name, out var i);
            counts[n.Name] = i + 1;
            return n.Name + "#" + i.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>The id part of "partName_123" (KSP part names never contain '_').</summary>
        public static string IdText(string partRef)
        {
            if (string.IsNullOrEmpty(partRef)) return string.Empty;
            var u = partRef.LastIndexOf('_');
            return u < 0 ? partRef : partRef.Substring(u + 1);
        }

        public static uint ParseId(string partRef)
        {
            uint.TryParse(IdText(partRef), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id);
            return id;
        }

        /// <summary>The persistent ids of this part's children (its "link" values).</summary>
        public static IEnumerable<uint> Links(CfgNode rec)
        {
            foreach (var v in rec.Values)
                if (v.Key == "link")
                {
                    var id = ParseId(v.Value);
                    if (id != 0) yield return id;
                }
        }

        /// <summary>
        /// A patch turning <paramref name="from"/> into <paramref name="to"/>: for each changed entry a
        /// "__key = K" value followed by the entry, and "__del = K" for removed ones. Null if nothing changed.
        /// </summary>
        public static CfgNode MakePatch(CfgNode from, CfgNode to) => MakePatch(from, to, null);

        /// <summary>As <see cref="MakePatch(CfgNode,CfgNode)"/>, only for the entries whose merge key <paramref name="include"/> accepts.</summary>
        public static CfgNode MakePatch(CfgNode from, CfgNode to, Func<string, bool> include)
        {
            var a = Entries(from);
            var b = Entries(to);
            var old = new Dictionary<string, Entry>();
            foreach (var e in a) old[e.Key] = e;
            var patch = new CfgNode();
            var seen = new HashSet<string>();
            foreach (var e in b)
            {
                seen.Add(e.Key);
                if (include != null && !include(e.Key)) continue;
                if (old.TryGetValue(e.Key, out var o) && o.IsNode == e.IsNode && (o.Text == e.Text || !e.IsNode && SamePose(e.Key, o.Value, e.Value))) continue;
                patch.AddValue(KeyMarker, e.Key);
                if (e.IsNode) patch.Nodes.Add(e.Node);
                else patch.AddValue(e.Name, e.Value);
            }
            foreach (var e in a)
                if (!seen.Contains(e.Key) && (include == null || include(e.Key)))
                    patch.AddValue(DeleteMarker, e.Key);
            return patch.Values.Count == 0 && patch.Nodes.Count == 0 ? null : patch;
        }

        /// <summary>Largest difference in a position (m) or rotation (quaternion component) that isn't a change.</summary>
        public const double PoseTolerance = 0.0005;

        /// <summary>
        /// Positions and rotations equal within <see cref="PoseTolerance"/>: rebuilding an assembly puts its parts back
        /// a few hundredths of a millimetre off, which must not count as moving them (each game would send the other's
        /// rounding back, forever).
        /// </summary>
        public static bool SamePose(string key, string a, string b)
        {
            if (key != "pos" && key != "rot" && key != "attRot" && key != "attRot0") return false;
            if (a == null || b == null) return false;
            var x = a.Split(',');
            var y = b.Split(',');
            if (x.Length != y.Length) return false;
            for (var i = 0; i < x.Length; i++)
            {
                if (!double.TryParse(x[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var u) ||
                    !double.TryParse(y[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ||
                    Math.Abs(u - v) > PoseTolerance)
                    return false;
            }
            return true;
        }

        /// <summary>Applies a patch: replaced entries keep their place, new ones go after the other values (or nodes).</summary>
        public static CfgNode ApplyPatch(CfgNode rec, CfgNode patch)
        {
            var entries = Entries(rec);
            var index = new Dictionary<string, int>();
            for (var i = 0; i < entries.Count; i++) index[entries[i].Key] = i;
            var removed = new HashSet<string>();

            // Values of a patch hold the markers and replaced values in order; nodes follow their marker by position.
            var nodeQueue = new Queue<CfgNode>(patch.Nodes);
            string pendingKey = null;
            var pendingIsNode = new List<string>();
            foreach (var v in patch.Values)
            {
                if (v.Key == KeyMarker)
                {
                    if (pendingKey != null) pendingIsNode.Add(pendingKey); // previous marker had no value: its entry is a node
                    pendingKey = v.Value;
                    continue;
                }
                if (v.Key == DeleteMarker)
                {
                    if (pendingKey != null) { pendingIsNode.Add(pendingKey); pendingKey = null; }
                    removed.Add(v.Value);
                    continue;
                }
                if (pendingKey == null) continue; // stray value: ignore
                Set(entries, index, new Entry { Key = pendingKey, Name = v.Key, Value = v.Value });
                pendingKey = null;
            }
            if (pendingKey != null) pendingIsNode.Add(pendingKey);
            foreach (var key in pendingIsNode)
            {
                if (nodeQueue.Count == 0) break;
                var n = nodeQueue.Dequeue();
                Set(entries, index, new Entry { Key = key, IsNode = true, Name = n.Name, Node = n });
            }

            var result = new CfgNode(rec.Name);
            foreach (var e in entries)
            {
                if (removed.Contains(e.Key)) continue;
                if (e.IsNode) result.Nodes.Add(e.Node);
                else result.AddValue(e.Name, e.Value);
            }
            return result;
        }

        private static void Set(List<Entry> entries, Dictionary<string, int> index, Entry e)
        {
            if (index.TryGetValue(e.Key, out var i) && entries[i].IsNode == e.IsNode)
            {
                entries[i] = e;
                return;
            }
            // New entry: values go after the last value, nodes at the end.
            var at = entries.Count;
            if (!e.IsNode)
            {
                at = 0;
                while (at < entries.Count && !entries[at].IsNode) at++;
            }
            entries.Insert(at, e);
            index.Clear();
            for (var j = 0; j < entries.Count; j++) index[entries[j].Key] = j;
        }
    }

    /// <summary>A change sent by one player.</summary>
    public sealed class EditorCommit
    {
        public int CommitId;
        public readonly List<EditorOp> Ops = new List<EditorOp>();
        /// <summary>Subtrees this player picks up (their root ids, after the ops).</summary>
        public readonly List<uint> Hold = new List<uint>();
        /// <summary>Subtrees this player puts down.</summary>
        public readonly List<uint> Release = new List<uint>();
        /// <summary>The craft's root changes from OldMain to NewMain (load, new, re-root of the craft).</summary>
        public bool SetMain;
        public uint OldMain;
        public uint NewMain;
        /// <summary>New ship name, or null to keep it.</summary>
        public string ShipName;
        /// <summary>New seats for some parts (see <see cref="EditorCrew"/>), merged into the build's crew; null for none.</summary>
        public string Crew;
        /// <summary>New names of assemblies other than the craft (root id -> one-element list), merged; null for none.</summary>
        public string Names;
    }

    public sealed class EditorApplyResult
    {
        public bool Accepted;
        public string Reason = string.Empty;
        /// <summary>The ops that changed the build, in order (patches to parts that are gone are dropped).</summary>
        public readonly List<EditorOp> Applied = new List<EditorOp>();
        /// <summary>Parts the commit named.</summary>
        public readonly List<uint> Touched = new List<uint>();
    }

    /// <summary>
    /// The shared build of one editor building: part records keyed by persistent id, which player holds which
    /// subtree, and which tree is the craft. Used by the server (authoritative, validates commits) and by each game
    /// (a mirror of the server's build).
    /// </summary>
    public sealed class EditorDoc
    {
        public readonly Dictionary<uint, CfgNode> Parts = new Dictionary<uint, CfgNode>();
        /// <summary>Held subtrees: part id → player. Holding a part holds everything below it.</summary>
        public readonly Dictionary<uint, string> Holds = new Dictionary<uint, string>();
        public uint MainRoot;
        public string ShipName = string.Empty;
        /// <summary>Who sits where, by part (see <see cref="EditorCrew"/>).</summary>
        public string Crew = string.Empty;
        /// <summary>
        /// Names of the other assemblies, by root part (same format as <see cref="Crew"/>, one "seat" each). The craft's
        /// name is <see cref="ShipName"/>.
        /// </summary>
        public string Names = string.Empty;
        public long Rev;

        private Dictionary<uint, uint> _parent;

        public void Clear()
        {
            Parts.Clear();
            Holds.Clear();
            MainRoot = 0;
            ShipName = string.Empty;
            Crew = string.Empty;
            Names = string.Empty;
            _parent = null;
        }

        public void Invalidate() => _parent = null;

        private Dictionary<uint, uint> ParentMap
        {
            get
            {
                if (_parent != null) return _parent;
                _parent = new Dictionary<uint, uint>();
                // Ascending ids, so a part claimed by two parents always gets the same one everywhere.
                var ids = new List<uint>(Parts.Keys);
                ids.Sort();
                foreach (var id in ids)
                    foreach (var child in EditorRecord.Links(Parts[id]))
                        if (child != id && Parts.ContainsKey(child) && !_parent.ContainsKey(child))
                            _parent[child] = id;
                // Break cycles (a merge could in theory make one): the smallest id of a loop becomes a root.
                foreach (var id in ids)
                {
                    var seen = new HashSet<uint>();
                    var cur = id;
                    while (_parent.TryGetValue(cur, out var p))
                    {
                        if (!seen.Add(cur))
                        {
                            var min = cur;
                            foreach (var s in seen) if (s < min) min = s;
                            _parent.Remove(min);
                            break;
                        }
                        cur = p;
                    }
                }
                return _parent;
            }
        }

        public uint ParentOf(uint id) => ParentMap.TryGetValue(id, out var p) ? p : 0;

        public uint RootOf(uint id)
        {
            var map = ParentMap;
            var cur = id;
            var guard = 0;
            while (map.TryGetValue(cur, out var p) && guard++ < 100000) cur = p;
            return cur;
        }

        public List<uint> Roots()
        {
            var map = ParentMap;
            var list = new List<uint>();
            foreach (var id in Parts.Keys)
                if (!map.ContainsKey(id)) list.Add(id);
            list.Sort();
            return list;
        }

        /// <summary>The parts of the tree under <paramref name="root"/>, parents before children.</summary>
        public List<uint> Tree(uint root)
        {
            var map = ParentMap;
            var list = new List<uint>();
            if (!Parts.ContainsKey(root)) return list;
            list.Add(root);
            for (var i = 0; i < list.Count; i++)
                foreach (var child in EditorRecord.Links(Parts[list[i]]))
                    if (map.TryGetValue(child, out var p) && p == list[i])
                        list.Add(child);
            return list;
        }

        /// <summary>The player holding this part (or a part above it), or null.</summary>
        public string HolderOf(uint id)
        {
            var map = ParentMap;
            var cur = id;
            var guard = 0;
            while (guard++ < 100000)
            {
                if (Holds.TryGetValue(cur, out var player)) return player;
                if (!map.TryGetValue(cur, out var p)) return null;
                cur = p;
            }
            return null;
        }

        /// <summary>Server: checks and applies a player's commit.</summary>
        public EditorApplyResult Apply(EditorCommit commit, string player)
        {
            var result = new EditorApplyResult();
            foreach (var op in commit.Ops) result.Touched.Add(op.Id);

            foreach (var op in commit.Ops)
            {
                if (!Parts.ContainsKey(op.Id)) continue;
                var holder = HolderOf(op.Id);
                if (holder != null && holder != player)
                {
                    result.Reason = $"{holder} is holding that part";
                    return result;
                }
            }
            foreach (var h in commit.Hold)
            {
                if (!Parts.ContainsKey(h)) continue;
                var holder = HolderOf(h);
                if (holder != null && holder != player)
                {
                    result.Reason = $"{holder} picked it up first";
                    return result;
                }
            }

            result.Accepted = true;
            foreach (var op in commit.Ops)
                if (ApplyOp(op))
                    result.Applied.Add(op);

            foreach (var r in commit.Release)
                if (Holds.TryGetValue(r, out var p) && p == player)
                    Holds.Remove(r);
            foreach (var h in commit.Hold)
                if (Parts.ContainsKey(h))
                    Holds[h] = player;

            if (commit.SetMain && (MainRoot == commit.OldMain || !Parts.ContainsKey(MainRoot)))
                MainRoot = commit.NewMain;
            if (commit.ShipName != null) ShipName = commit.ShipName;
            if (commit.Crew != null) Crew = EditorCrew.Merge(Crew, EditorCrew.Parse(commit.Crew), Parts.ContainsKey);
            if (commit.Names != null) Names = EditorCrew.Merge(Names, EditorCrew.Parse(commit.Names), Parts.ContainsKey, unique: false);
            Tidy();
            Rev++;
            return result;
        }

        /// <summary>A copy sharing the records with this one (records are replaced, never changed in place).</summary>
        public EditorDoc Fork()
        {
            var d = new EditorDoc { MainRoot = MainRoot, ShipName = ShipName, Crew = Crew, Names = Names, Rev = Rev };
            foreach (var kv in Parts) d.Parts[kv.Key] = kv.Value;
            foreach (var kv in Holds) d.Holds[kv.Key] = kv.Value;
            return d;
        }

        /// <summary>
        /// Applies a commit without the server's checks: a game's view of the build with its own changes the
        /// server hasn't confirmed yet laid over the confirmed build.
        /// </summary>
        public void ApplyUnchecked(EditorCommit commit, string player)
        {
            foreach (var op in commit.Ops) ApplyOp(op);
            foreach (var r in commit.Release)
                if (Holds.TryGetValue(r, out var p) && p == player)
                    Holds.Remove(r);
            foreach (var h in commit.Hold)
                if (Parts.ContainsKey(h))
                    Holds[h] = player;
            if (commit.SetMain && (MainRoot == commit.OldMain || !Parts.ContainsKey(MainRoot)))
                MainRoot = commit.NewMain;
            if (commit.ShipName != null) ShipName = commit.ShipName;
            if (commit.Crew != null) Crew = EditorCrew.Merge(Crew, EditorCrew.Parse(commit.Crew), Parts.ContainsKey);
            if (commit.Names != null) Names = EditorCrew.Merge(Names, EditorCrew.Parse(commit.Names), Parts.ContainsKey, unique: false);
            Tidy();
        }

        /// <summary>Applies one op without any checks (the games' mirror of the server's build). True if it changed something.</summary>
        public bool ApplyOp(EditorOp op)
        {
            switch (op.OpKind)
            {
                case EditorOpKind.Create:
                    Parts[op.Id] = CfgNode.ParseBody(op.Text, "PART");
                    break;
                case EditorOpKind.Patch:
                    if (!Parts.TryGetValue(op.Id, out var rec)) return false; // the part is gone: the change has nothing to apply to
                    Parts[op.Id] = EditorRecord.ApplyPatch(rec, CfgNode.ParseBody(op.Text));
                    break;
                case EditorOpKind.Remove:
                    if (!Parts.Remove(op.Id)) return false;
                    break;
                default:
                    return false;
            }
            _parent = null;
            return true;
        }

        /// <summary>Drops holds on parts that are gone, and moves the craft root up if its tree got attached under another.</summary>
        public void Tidy()
        {
            var stale = new List<uint>();
            foreach (var kv in Holds)
                if (!Parts.ContainsKey(kv.Key)) stale.Add(kv.Key);
            foreach (var id in stale) Holds.Remove(id);
            if (MainRoot != 0)
                MainRoot = Parts.ContainsKey(MainRoot) ? RootOf(MainRoot) : 0;
            TidyNames();
        }

        /// <summary>
        /// A name follows its assembly to its current root (an assembly re-rooted, or attached under another: then the
        /// other's name wins), and goes with it.
        /// </summary>
        private void TidyNames()
        {
            if (string.IsNullOrEmpty(Names)) return;
            var names = EditorCrew.Parse(Names);
            var tidy = new Dictionary<uint, string[]>();
            foreach (var kv in names)
            {
                if (!Parts.ContainsKey(kv.Key) || kv.Value.Length == 0 || string.IsNullOrEmpty(kv.Value[0])) continue;
                var root = RootOf(kv.Key);
                if (root == MainRoot) continue; // the craft's name is ShipName
                if (root == kv.Key || !tidy.ContainsKey(root) && !names.ContainsKey(root)) tidy[root] = kv.Value;
            }
            var text = EditorCrew.Format(tidy);
            if (text != Names) Names = text;
        }

        /// <summary>The name of the assembly with this root: the craft's name for the craft; null if it has none.</summary>
        public string NameOf(uint root)
        {
            if (root != 0 && root == MainRoot) return string.IsNullOrEmpty(ShipName) ? null : ShipName;
            if (string.IsNullOrEmpty(Names)) return null;
            return EditorCrew.Parse(Names).TryGetValue(root, out var n) && n.Length > 0 && !string.IsNullOrEmpty(n[0]) ? n[0] : null;
        }

        /// <summary>A player left: whatever they held stays where it was. True if they held something.</summary>
        public bool ReleaseAll(string player)
        {
            var mine = new List<uint>();
            foreach (var kv in Holds)
                if (kv.Value == player) mine.Add(kv.Key);
            foreach (var id in mine) Holds.Remove(id);
            return mine.Count > 0;
        }

        public string RecordText(uint id) => Parts.TryGetValue(id, out var rec) ? rec.WriteBody() : null;

        #region Saving (server)

        public string Save()
        {
            var sb = new StringBuilder();
            sb.Append("MAIN ").Append(MainRoot.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("NAME ").Append((ShipName ?? string.Empty).Replace('\n', ' ')).Append('\n');
            sb.Append("CREW ").Append((Crew ?? string.Empty).Replace('\n', ' ')).Append('\n');
            sb.Append("NAMES ").Append((Names ?? string.Empty).Replace('\n', ' ')).Append('\n');
            foreach (var kv in Parts)
            {
                var body = kv.Value.WriteBody();
                var lines = body.Split('\n');
                var count = body.EndsWith("\n") ? lines.Length - 1 : lines.Length;
                sb.Append("PART ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ')
                    .Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                for (var i = 0; i < count; i++) sb.Append(lines[i]).Append('\n');
            }
            return sb.ToString();
        }

        public static EditorDoc Load(string text)
        {
            var doc = new EditorDoc();
            var lines = (text ?? string.Empty).Replace("\r", string.Empty).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.StartsWith("MAIN "))
                    uint.TryParse(line.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out doc.MainRoot);
                else if (line.StartsWith("NAME "))
                    doc.ShipName = line.Substring(5);
                else if (line.StartsWith("CREW "))
                    doc.Crew = line.Substring(5);
                else if (line.StartsWith("NAMES "))
                    doc.Names = line.Substring(6);
                else if (line.StartsWith("PART "))
                {
                    var f = line.Split(' ');
                    if (f.Length < 3) continue;
                    uint.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id);
                    int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count);
                    var sb = new StringBuilder();
                    for (var j = 0; j < count && i + 1 < lines.Length; j++) sb.Append(lines[++i]).Append('\n');
                    if (id != 0) doc.Parts[id] = CfgNode.ParseBody(sb.ToString(), "PART");
                }
            }
            doc.Tidy();
            return doc;
        }

        #endregion
    }
}
