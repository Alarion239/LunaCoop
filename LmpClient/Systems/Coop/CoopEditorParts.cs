using System.Linq;
using HarmonyLib;
using LmpCommon.Coop;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop building together, KSP side: writes parts as records (KSP's craft format, parts referenced by
    /// persistentId) and builds them back, either as the ship being worked on (the way Undo does it) or as loose
    /// parts (the way a dropped part is left).
    /// </summary>
    internal static class CoopEditorParts
    {
        private static readonly FieldInfo SelectedPartField = AccessTools.Field(typeof(EditorLogicBase), "selectedPart");
        private static readonly FieldInfo RootPartField = AccessTools.Field(typeof(EditorLogic), "rootPart");
        private static readonly FieldInfo UndoLevelField = AccessTools.Field(typeof(EditorLogic), "undoLevel");
        private static readonly FieldInfo UndoLimitField = AccessTools.Field(typeof(EditorLogic), "undoLimit");
        private static readonly FieldInfo FsmField = AccessTools.Field(typeof(EditorLogicBase), "fsm");
        private static readonly MethodInfo RestoreStateMethod = AccessTools.Method(typeof(EditorLogic), "RestoreState");
        private static readonly MethodInfo AttachPartMethod = AccessTools.Method(typeof(EditorLogic), "attachPart");
        private static readonly Type AttachmentType = AccessTools.TypeByName("Attachment");

        public const int LayerShip = 0;
        public const int LayerLoose = 1;
        public const int IgnoreMask = 2097152;

        public static EditorLogic Editor => EditorLogic.fetch;

        public static Part SelectedPart
        {
            get => Editor != null ? SelectedPartField.GetValue(Editor) as Part : null;
            set => SelectedPartField.SetValue(Editor, value);
        }

        public static Part RootPart
        {
            get => Editor != null ? RootPartField.GetValue(Editor) as Part : null;
            set => RootPartField.SetValue(Editor, value);
        }

        public static int UndoLevel => Editor != null ? (int)UndoLevelField.GetValue(Editor) : 0;

        public static KerbalFSM Fsm => Editor != null ? FsmField.GetValue(Editor) as KerbalFSM : null;

        public static KFSMEvent FsmEvent(string name) => AccessTools.Field(typeof(EditorLogic), name)?.GetValue(Editor) as KFSMEvent;

        public static void RestoreState(int offset) => RestoreStateMethod.Invoke(Editor, new object[] { offset });

        #region Writing

        /// <summary>
        /// Struts and fuel lines name their target by craftID ("tgt"). Rebuilt parts take their persistentId as
        /// craftID, so write the target's persistentId there: the other games find the same part.
        /// </summary>
        private static CfgNode TargetById(CfgNode data, Part part)
        {
            if (!(part is CompoundPart)) return data;
            for (var i = 0; i < data.Values.Count; i++)
            {
                if (data.Values[i].Key != "tgt" || !uint.TryParse(data.Values[i].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var craftId)) continue;
                var target = EditorLogic.fetch?.ship?.parts.Find(p => p != null && p.craftID == craftId) ?? Part.allParts.FirstOrDefault(p => p != null && p.craftID == craftId);
                uint persistentId = 0;
                if (target != null) persistentId = target.persistentId;
                else uint.TryParse(data.GetValue("tpersID"), NumberStyles.Integer, CultureInfo.InvariantCulture, out persistentId);
                if (persistentId != 0)
                    data.Values[i] = new KeyValuePair<string, string>("tgt", persistentId.ToString(CultureInfo.InvariantCulture));
            }
            return data;
        }

        private static string Ref(Part p) => p.partInfo.name + "_" + p.persistentId.ToString(CultureInfo.InvariantCulture);

        /// <summary>The record of a part: what ShipConstruct.SaveShip writes for it, with persistentIds as references.</summary>
        public static CfgNode Record(Part part)
        {
            part.onBackup();
            var n = new CfgNode("PART");
            n.AddValue("part", Ref(part));
            n.AddValue("partName", part.partName);
            n.AddValue("persistentId", part.persistentId.ToString(CultureInfo.InvariantCulture));
            n.AddValue("pos", KSPUtil.WriteVector(part.transform.position));
            n.AddValue("attPos", KSPUtil.WriteVector(part.attPos));
            n.AddValue("attPos0", KSPUtil.WriteVector(part.attPos0));
            n.AddValue("rot", KSPUtil.WriteQuaternion(part.transform.rotation));
            n.AddValue("attRot", KSPUtil.WriteQuaternion(part.attRotation));
            n.AddValue("attRot0", KSPUtil.WriteQuaternion(part.attRotation0));
            n.AddValue("mir", KSPUtil.WriteVector(part.mirrorVector));
            n.AddValue("symMethod", part.symMethod.ToString());
            n.AddValue("autostrutMode", part.autoStrutMode.ToString());
            n.AddValue("rigidAttachment", part.rigidAttachment.ToString());
            n.AddValue("istg", I(part.inverseStage));
            n.AddValue("resPri", I(part.resourcePriorityOffset));
            n.AddValue("dstg", I(part.defaultInverseStage));
            n.AddValue("sidx", I(part.inStageIndex));
            n.AddValue("sqor", I(part.manualStageOffset));
            n.AddValue("sepI", I(part.separationIndex));
            n.AddValue("attm", I((int)part.attachMode));
            n.AddValue("sameVesselCollision", part.sameVesselCollision.ToString());
            n.AddValue("modCost", part.GetModuleCosts(part.partInfo.cost).ToString(CultureInfo.InvariantCulture));
            n.AddValue("modMass", part.GetModuleMass(part.partInfo.partPrefab.mass).ToString(CultureInfo.InvariantCulture));
            n.AddValue("modSize", KSPUtil.WriteVector(part.GetModuleSize(part.prefabSize)));
            if (!string.IsNullOrEmpty(part.customPartData)) n.AddValue("cData", part.customPartData);
            foreach (var child in part.children)
                if (child != null) n.AddValue("link", Ref(child));
            foreach (var sym in part.symmetryCounterparts)
                if (sym != null) n.AddValue("sym", Ref(sym));
            var srf = part.srfAttachNode;
            if (srf != null && srf.attachedPart != null)
            {
                n.AddValue("srfN", srf.id + "," + Ref(srf.attachedPart) + "," + (srf.srfAttachMeshName ?? string.Empty) + "," +
                                   KSPUtil.WriteVector(srf.position, "|") + "," + KSPUtil.WriteVector(srf.orientation, "|") + "," +
                                   KSPUtil.WriteVector(srf.position, "|"));
            }
            foreach (var node in part.attachNodes)
            {
                var partner = node.attachedPart != null ? Ref(node.attachedPart) : "Null_0";
                n.AddValue("attN", node.id + "," + partner + "_" + KSPUtil.WriteVector(node.originalPosition, "|") + "_" +
                                   KSPUtil.WriteVector(node.originalOrientation, "|") + "_" + KSPUtil.WriteVector(node.position, "|") + "_" +
                                   KSPUtil.WriteVector(node.orientation, "|"));
            }
            var cn = new ConfigNode("EVENTS");
            part.Events.OnSave(cn);
            n.Nodes.Add(FromKsp(cn));
            cn = new ConfigNode("ACTIONS");
            part.Actions.OnSave(cn);
            n.Nodes.Add(FromKsp(cn));
            cn = new ConfigNode("PARTDATA");
            part.OnSave(cn);
            n.Nodes.Add(TargetById(FromKsp(cn), part));
            foreach (var m in part.Modules)
            {
                cn = new ConfigNode("MODULE");
                m.Save(cn);
                n.Nodes.Add(FromKsp(cn));
            }
            foreach (var r in part.Resources)
            {
                cn = new ConfigNode("RESOURCE");
                r.Save(cn);
                n.Nodes.Add(FromKsp(cn));
            }
            if (part.vesselNaming != null)
            {
                cn = new ConfigNode("VESSELNAMING");
                part.vesselNaming.Save(cn);
                n.Nodes.Add(FromKsp(cn));
            }
            return n;
        }

        private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

        public static CfgNode FromKsp(ConfigNode node)
        {
            var c = new CfgNode(node.name);
            foreach (ConfigNode.Value v in node.values)
                c.AddValue(v.name, v.value);
            foreach (ConfigNode child in node.nodes)
                c.Nodes.Add(FromKsp(child));
            return c;
        }

        public static ConfigNode ToKsp(CfgNode node)
        {
            var c = new ConfigNode(node.Name);
            foreach (var v in node.Values)
                c.AddValue(v.Key, v.Value);
            foreach (var child in node.Nodes)
                c.AddNode(ToKsp(child));
            return c;
        }

        #endregion

        #region Building

        /// <summary>
        /// A craft file for one tree of the shared build. References to parts outside the tree (a parent or
        /// partner that is gone, or in another assembly) are cut, so KSP never refuses to load it.
        /// </summary>
        public static ConfigNode Craft(EditorDoc doc, uint root, string shipName)
        {
            var ids = doc.Tree(root);
            var inTree = new HashSet<uint>(ids);
            var craft = new ConfigNode("SHIP");
            craft.AddValue("ship", string.IsNullOrEmpty(shipName) ? "Untitled Space Craft" : shipName);
            craft.AddValue("version", Versioning.version_major + "." + Versioning.version_minor + "." + Versioning.Revision);
            craft.AddValue("description", string.Empty);
            craft.AddValue("type", (EditorDriver.editorFacility == EditorFacility.SPH ? EditorFacility.SPH : EditorFacility.VAB).ToString());
            craft.AddValue("size", "0,0,0");
            if (Editor != null && Editor.ship != null) craft.AddValue("persistentId", Editor.ship.persistentId);
            craft.AddValue("rot", "0,0,0,1");
            craft.AddValue("missionFlag", EditorLogic.FlagURL ?? string.Empty);
            craft.AddValue("vesselType", "Ship");

            foreach (var id in ids)
            {
                var rec = doc.Parts[id];
                var part = new ConfigNode("PART");
                foreach (var v in rec.Values)
                {
                    switch (v.Key)
                    {
                        case "link":
                            {
                                var child = EditorRecord.ParseId(v.Value);
                                if (!inTree.Contains(child) || doc.ParentOf(child) != id) continue;
                                break;
                            }
                        case "sym":
                            if (!inTree.Contains(EditorRecord.ParseId(v.Value))) continue;
                            break;
                        case "srfN":
                            {
                                var f = v.Value.Split(',');
                                if (f.Length < 2 || !inTree.Contains(EditorRecord.ParseId(f[1]))) continue;
                                break;
                            }
                        case "attN":
                            {
                                var value = CutAttN(v.Value, inTree);
                                part.AddValue(v.Key, value);
                                continue;
                            }
                    }
                    part.AddValue(v.Key, v.Value);
                }
                foreach (var child in rec.Nodes)
                    part.AddNode(ToKsp(child));
                craft.AddNode(part);
            }
            return craft;
        }

        /// <summary>"top,name_123_pos..." becomes "top,Null_0_pos..." when part 123 is not in the tree.</summary>
        private static string CutAttN(string value, HashSet<uint> inTree)
        {
            var comma = value.IndexOf(',');
            if (comma < 0) return value;
            var rest = value.Substring(comma + 1);
            var u1 = rest.IndexOf('_');
            if (u1 < 0) return value;
            var u2 = rest.IndexOf('_', u1 + 1);
            var idText = u2 < 0 ? rest.Substring(u1 + 1) : rest.Substring(u1 + 1, u2 - u1 - 1);
            uint.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id);
            if (id == 0 || inTree.Contains(id)) return value;
            return value.Substring(0, comma + 1) + "Null_0" + (u2 < 0 ? string.Empty : rest.Substring(u2));
        }

        /// <summary>Makes a craft the ship being worked on, the way Undo/Redo does (it becomes an undo step).</summary>
        public static void LoadAsShip(ConfigNode craft, bool freshHistory)
        {
            var e = Editor;
            var backups = ShipConstruction.backups;
            if (freshHistory)
            {
                backups.Clear();
                UndoLevelField.SetValue(e, 0);
            }
            var level = (int)UndoLevelField.GetValue(e);
            if (level < backups.Count) backups.RemoveRange(level, backups.Count - level);
            var limit = UndoLimitField != null ? (int)UndoLimitField.GetValue(e) : 64;
            if (limit > 1 && backups.Count >= limit)
            {
                backups.RemoveAt(0);
                level--;
                UndoLevelField.SetValue(e, level);
            }
            backups.Add(craft);
            // An editor opened empty has no crew manifest yet, and RestoreState would trip over it.
            if (ShipConstruction.ShipManifest == null) ShipConstruction.ShipManifest = VesselCrewManifest.FromConfigNode(craft);
            RestoreState(1);
            if (e.ship != null)
                foreach (var p in e.ship.parts)
                    p.unfreeze();
        }

        /// <summary>Empties the ship being worked on, as deleting its root part does.</summary>
        public static void ClearShip()
        {
            var e = Editor;
            var root = RootPart;
            if (root != null) UnityEngine.Object.DestroyImmediate(root.gameObject);
            e.ship?.Clear();
            RootPart = null;
            var ev = FsmEvent("on_podDeleted");
            if (ev != null) Fsm?.RunEvent(ev);
        }

        /// <summary>Builds a tree as loose parts (frozen, like a part dropped in empty space). Returns its root.</summary>
        public static Part SpawnLoose(ConfigNode craft)
        {
            var construct = new ShipConstruct();
            if (!construct.LoadShip(craft) || construct.parts.Count == 0) return null;
            var root = construct.parts[0].localRoot;
            foreach (var p in construct.parts)
                p.gameObject.SetLayerRecursive(LayerLoose, true, IgnoreMask);
            root.freeze();
            return root;
        }

        /// <summary>The parts LoadShip created, in record order, have the ids of their records (force them back if KSP changed one).</summary>
        public static void KeepIds(IList<Part> parts, IList<uint> ids)
        {
            for (var i = 0; i < parts.Count && i < ids.Count; i++)
                KeepId(parts[i], ids[i]);
        }

        /// <summary>
        /// Gives a part back its id. KSP hands out a new one when the old is still registered (the part it came
        /// from is destroyed at the end of the frame), on every load, undo and redo; the shared build knows parts
        /// by id, so a new id would look like a new part.
        /// </summary>
        public static void KeepId(Part part, uint id)
        {
            if (part == null || id == 0 || part.persistentId == id) return;
            if (FlightGlobals.fetch != null)
            {
                var registry = FlightGlobals.PersistentLoadedPartIds;
                if (registry.TryGetValue(id, out var other) && other != null && other != part && other.gameObject != null)
                {
                    LunaLog.LogWarning($"[Coop] Editor: part {part.partInfo?.name} got id {part.persistentId}; {id} belongs to a live {other.partInfo?.name}");
                    return;
                }
                if (registry.TryGetValue(part.persistentId, out var self) && self == part) registry.Remove(part.persistentId);
                registry.Remove(id);
                registry.Add(id, part);
            }
            part.persistentId = id;
        }

        /// <summary>The persistentIds a craft node lists, in the order of its PART nodes (the order LoadShip builds them).</summary>
        public static List<uint> CraftIds(ConfigNode craft)
        {
            var ids = new List<uint>();
            if (craft == null) return ids;
            foreach (var n in craft.GetNodes("PART"))
            {
                uint.TryParse(n.GetValue("persistentId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id);
                ids.Add(id);
            }
            return ids;
        }

        public static void Tint(Part root, Color color, bool on)
        {
            foreach (var p in Subtree(root))
            {
                if (on)
                {
                    p.SetHighlightType(Part.HighlightType.AlwaysOn);
                    p.SetHighlightColor(color);
                    p.SetHighlight(true, false);
                    p.SetOpacity(0.55f);
                }
                else
                {
                    p.SetOpacity(1f);
                    p.SetHighlightType(Part.HighlightType.OnMouseOver);
                    p.SetHighlightColor();
                    p.SetHighlight(p.frozen, false);
                }
            }
        }

        public static List<Part> Subtree(Part root)
        {
            var list = new List<Part>();
            if (root == null) return list;
            list.Add(root);
            for (var i = 0; i < list.Count; i++)
                foreach (var c in list[i].children)
                    if (c != null) list.Add(c);
            return list;
        }

        #endregion

        #region Scripted edits (test harness)

        public static Part NewPart(string name)
        {
            var info = PartLoader.getPartInfoByName(name);
            if (info == null) return null;
            var p = UnityEngine.Object.Instantiate(info.partPrefab);
            p.gameObject.SetActive(true);
            p.name = info.name;
            p.persistentId = FlightGlobals.GetUniquepersistentId();
            p.InitializeModules();
            return p;
        }

        /// <summary>What dropping a part on a stack node does: attach <paramref name="part"/> (and its subtree) by its node to the parent's node.</summary>
        public static bool AttachStack(Part part, Part parent, string parentNodeId, string ownNodeId)
        {
            var parentNode = parent.FindAttachNode(parentNodeId);
            var ownNode = part.FindAttachNode(ownNodeId);
            if (parentNode == null || ownNode == null || parentNode.attachedPart != null) return false;
            part.unfreeze();
            part.transform.rotation = parent.transform.rotation;
            part.transform.position = parent.transform.TransformPoint(parentNode.position) - part.transform.TransformVector(ownNode.position);
            part.attachMode = AttachModes.STACK;
            var attach = Activator.CreateInstance(AttachmentType, true);
            var t = Traverse.Create(attach);
            t.Field("possible").SetValue(true);
            t.Field("mode").SetValue(AttachModes.STACK);
            t.Field("potentialParent").SetValue(parent);
            t.Field("caller").SetValue(part);
            t.Field("callerPartNode").SetValue(ownNode);
            t.Field("otherPartNode").SetValue(parentNode);
            t.Field("position").SetValue(part.transform.position);
            t.Field("rotation").SetValue(part.transform.rotation);
            if (part == SelectedPart && Fsm?.currentStateName == "st_place")
            {
                // The part in hand: what a click does, through the editor's own attach event.
                AccessTools.Field(typeof(EditorLogic), "attachment").SetValue(Editor, attach);
                Fsm.RunEvent(FsmEvent("on_partAttached"));
                part.gameObject.SetLayerRecursive(LayerShip, true, IgnoreMask);
                GameEvents.onEditorPartEvent.Fire(ConstructionEventType.PartAttached, part);
                return part.parent == parent;
            }
            AttachPartMethod.Invoke(Editor, new[] { part, attach });
            part.gameObject.SetLayerRecursive(LayerShip, true, IgnoreMask);
            Editor.SetBackup();
            GameEvents.onEditorPartEvent.Fire(ConstructionEventType.PartAttached, part);
            return true;
        }

        #endregion
    }
}
