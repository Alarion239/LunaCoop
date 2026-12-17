using LmpClient.Systems.CoopDev;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop test harness commands for building together (see CoopDevSystem). Each does what a player's click
    /// would: the editor fires its usual events and the sync picks the change up like any other.
    /// </summary>
    internal static class CoopEditorCommands
    {
        private static bool _registered;

        public static void Register()
        {
            if (_registered) return;
            _registered = true;
            CoopDevCommands.Handlers += Handle;
        }

        private static Part Find(string idText)
        {
            if (idText == "root") return CoopEditorParts.RootPart;
            if (idText == "held") return CoopEditorParts.SelectedPart;
            if (!uint.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null;
            return Part.allParts.FirstOrDefault(p => p != null && p.persistentId == id);
        }

        private static bool Handle(string verb, string arg, out string result)
        {
            result = null;
            var a = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var inv = CultureInfo.InvariantCulture;
            var sys = CoopEditorSystem.Singleton;
            switch (verb)
            {
                case "editor":
                    switch (arg)
                    {
                        case "vab": EditorDriver.StartEditor(EditorFacility.VAB); break;
                        case "sph": EditorDriver.StartEditor(EditorFacility.SPH); break;
                        case "exit": HighLogic.LoadScene(GameScenes.SPACECENTER); break;
                        default: result = "editor vab|sph|exit"; return true;
                    }
                    result = "editor " + arg;
                    return true;
            }
            if (!verb.StartsWith("ed.")) return false;
            if (!HighLogic.LoadedSceneIsEditor || EditorLogic.fetch == null)
            {
                result = "not in an editor";
                return true;
            }

            switch (verb)
            {
                case "ed.status":
                    result = sys.Status();
                    return true;
                case "ed.ids":
                    {
                        // Every part here: id name parent [ship|loose|held|ghost].
                        var sb = new StringBuilder();
                        var ship = EditorLogic.fetch.ship;
                        foreach (var p in Part.allParts.Where(p => p != null).OrderBy(p => p.persistentId))
                        {
                            var where = ship != null && ship.Contains(p) ? "ship" : p == CoopEditorParts.SelectedPart || p.localRoot == CoopEditorParts.SelectedPart ? "held"
                                : sys.HeldByOther(p) != null ? "ghost" : p.frozen ? "loose" : "other";
                            sb.Append($"{p.persistentId}:{p.partInfo.name}:{(p.parent != null ? p.parent.persistentId : 0)}:{where} ");
                        }
                        result = sb.ToString();
                        return true;
                    }
                case "ed.add":
                    {
                        // ed.add <part> <parent id|root> [parent node=bottom] [own node=top]
                        var parent = Find(a[1]);
                        if (parent == null) { result = "no parent " + a[1]; return true; }
                        var part = CoopEditorParts.NewPart(a[0]);
                        if (part == null) { result = "no part " + a[0]; return true; }
                        var ok = CoopEditorParts.AttachStack(part, parent, a.Length > 2 ? a[2] : "bottom", a.Length > 3 ? a[3] : "top");
                        if (!ok)
                        {
                            UnityEngine.Object.DestroyImmediate(part.gameObject);
                            result = "can't attach there";
                            return true;
                        }
                        result = $"added {part.persistentId}";
                        return true;
                    }
                case "ed.loose":
                    {
                        // ed.loose <part> x y z: a new part dropped in empty space.
                        var part = CoopEditorParts.NewPart(a[0]);
                        if (part == null) { result = "no part " + a[0]; return true; }
                        part.transform.position = new Vector3(float.Parse(a[1], inv), float.Parse(a[2], inv), float.Parse(a[3], inv));
                        part.transform.rotation = Quaternion.identity;
                        part.gameObject.SetLayerRecursive(CoopEditorParts.LayerLoose, true, CoopEditorParts.IgnoreMask);
                        part.freeze();
                        GameEvents.onEditorPartEvent.Fire(ConstructionEventType.PartDropped, part);
                        result = $"loose {part.persistentId}";
                        return true;
                    }
                case "ed.join":
                    {
                        // ed.join <loose root id> <target id|root> [target node=bottom] [own node=top]: attach a loose assembly to the ship.
                        var loose = Find(a[0]);
                        var target = Find(a[1]);
                        if (loose == null || target == null) { result = "no such part"; return true; }
                        // As with the mouse: nothing attaches to a part someone else holds, and only to the craft worked on.
                        if (sys.HeldByOther(target) != null) { result = "held by " + sys.HeldByOther(target); return true; }
                        if (!EditorLogic.fetch.ship.Contains(target)) { result = "target is not on the craft"; return true; }
                        var ok = CoopEditorParts.AttachStack(loose, target, a.Length > 2 ? a[2] : "bottom", a.Length > 3 ? a[3] : "top");
                        result = ok ? "joined" : "can't attach there";
                        return true;
                    }
                case "ed.delete":
                    {
                        var part = Find(a[0]);
                        if (part == null) { result = "no such part"; return true; }
                        if (EditorLogic.fetch.ship.Contains(part) && part != CoopEditorParts.RootPart)
                        {
                            // What a player does: pick it up (it comes off the craft), then drop it on the parts list.
                            CoopEditorParts.SelectedPart = part;
                            CoopEditorParts.Fsm.RunEvent(CoopEditorParts.FsmEvent("on_partPicked"));
                            CoopEditorParts.Fsm.RunEvent(CoopEditorParts.FsmEvent("on_partDeleted"));
                            result = $"deleted state={CoopEditorParts.Fsm.currentStateName}";
                            return true;
                        }
                        else
                        {
                            sys.MarkDeleted(CoopEditorParts.Subtree(part).Select(p => p.persistentId));
                            UnityEngine.Object.DestroyImmediate(part.gameObject);
                            sys.RequestPublish();
                        }
                        result = "deleted";
                        return true;
                    }
                case "ed.fuel":
                    {
                        // ed.fuel <id> <resource> <amount>
                        var part = Find(a[0]);
                        var res = part?.Resources[a[1]];
                        if (res == null) { result = "no such part or resource"; return true; }
                        res.amount = Math.Min(res.maxAmount, double.Parse(a[2], inv));
                        GameEvents.onEditorShipModified.Fire(EditorLogic.fetch.ship);
                        result = $"{a[1]}={res.amount}";
                        return true;
                    }
                case "ed.crew":
                    {
                        // ed.crew <id> <seat> <First_Kerman|auto|->: what dragging a kerbal in the crew tab does.
                        var part = Find(a[0]);
                        if (part == null) { result = "no such part"; return true; }
                        var seat = int.Parse(a[1], inv);
                        var dialog = KSP.UI.CrewAssignmentDialog.Instance;
                        var manifest = (dialog != null ? dialog.GetManifest() : null) ?? ShipConstruction.ShipManifest;
                        var pcm = manifest?.GetCrewableParts().FirstOrDefault(p => p.PartID == part.craftID || p.PartID == part.persistentId);
                        if (pcm == null) { result = "no crew seats in that part"; return true; }
                        var roster = HighLogic.CurrentGame.CrewRoster;
                        var name = "empty";
                        var k = a[2] == "-" ? null : a[2] == "auto"
                            ? roster.Crew.FirstOrDefault(c => c.rosterStatus == ProtoCrewMember.RosterStatus.Available && !manifest.Contains(c))
                            : roster[a[2].Replace('_', ' ')];
                        if (a[2] != "-" && k == null) { result = "no such kerbal available"; return true; }
                        pcm.RemoveCrewFromSeat(seat);
                        if (k != null)
                        {
                            manifest.RemoveCrewMember(k.name);
                            pcm.AddCrewToSeat(k, seat);
                            name = k.name;
                        }
                        ShipConstruction.ShipManifest = manifest;
                        dialog?.RefreshCrewLists(manifest, false, EditorLogic.fetch.editorScreen == EditorScreen.Crew);
                        GameEvents.onEditorShipCrewModified.Fire(manifest);
                        result = $"seat {seat} of {part.persistentId}: {name.Replace(' ', '_')}";
                        return true;
                    }
                case "ed.screen":
                    // The editor's tabs, as the buttons at the top left: "crew" or "parts".
                    if (a.Length > 0 && a[0] == "crew") EditorLogic.fetch.SelectPanelCrew();
                    else EditorLogic.fetch.SelectPanelParts();
                    result = "screen " + EditorLogic.fetch.editorScreen;
                    return true;
                case "ed.manifest":
                    {
                        // The crew Launch takes (ShipConstruction.ShipManifest), by persistent id.
                        var manifest = ShipConstruction.ShipManifest;
                        if (manifest == null) { result = "no manifest"; return true; }
                        var sb = new StringBuilder();
                        foreach (var pcm in manifest.GetCrewableParts())
                        {
                            var part = EditorLogic.fetch.ship.parts.Find(p => p.craftID == pcm.PartID) ?? EditorLogic.fetch.ship.parts.Find(p => p.persistentId == pcm.PartID);
                            if (part == null) continue;
                            sb.Append(part.persistentId).Append(":[")
                                .Append(string.Join(",", pcm.GetPartCrew().Select(k => k != null ? k.name.Replace(' ', '_') : "-").ToArray())).Append("] ");
                        }
                        result = sb.ToString().TrimEnd();
                        return true;
                    }
                case "ed.workon":
                    {
                        var part = Find(a[0]);
                        result = part == null ? "no such part" : sys.WorkOn(part.persistentId);
                        return true;
                    }
                case "ed.pick":
                    {
                        // What clicking a part does (it then follows the mouse).
                        var part = Find(a[0]);
                        if (part == null) { result = "no such part"; return true; }
                        if (CoopEditorSystem.Singleton.HeldByOther(part) != null) { result = "held by " + CoopEditorSystem.Singleton.HeldByOther(part); return true; }
                        if (part.frozen && !Input.GetKey(KeyCode.LeftShift)) part = part.localRoot;
                        CoopEditorParts.SelectedPart = part;
                        CoopEditorParts.Fsm.RunEvent(CoopEditorParts.FsmEvent("on_partPicked"));
                        result = $"picked {part.persistentId} state={CoopEditorParts.Fsm.currentStateName}";
                        return true;
                    }
                case "ed.drop":
                    {
                        // What clicking in empty space with a part in hand does: it stays there, loose.
                        if (CoopEditorParts.SelectedPart == null) { result = "nothing in hand"; return true; }
                        CoopEditorParts.Fsm.RunEvent(CoopEditorParts.FsmEvent("on_partDropped"));
                        result = $"dropped state={CoopEditorParts.Fsm.currentStateName}";
                        return true;
                    }
                case "ed.move":
                    {
                        // ed.move <id> x y z: move the part in hand (or a loose root) to a point, as the mouse would.
                        var part = Find(a[0]);
                        if (part == null) { result = "no such part"; return true; }
                        part.transform.position = new Vector3(float.Parse(a[1], inv), float.Parse(a[2], inv), float.Parse(a[3], inv));
                        result = "moved";
                        return true;
                    }
                case "ed.undo":
                    CoopEditorParts.RestoreState(-1);
                    result = "undo";
                    return true;
                case "ed.redo":
                    CoopEditorParts.RestoreState(1);
                    result = "redo";
                    return true;
                case "ed.load":
                    {
                        var path = Path.Combine(MainSystem.KspPath, arg);
                        if (!File.Exists(path)) { result = "no craft at " + path; return true; }
                        EditorLogic.LoadShipFromFile(path);
                        result = "loading " + arg;
                        return true;
                    }
                case "ed.dump":
                    {
                        // Writes the ship as KSP saves it, then one line per part with its mass and cost, to compare games.
                        var e = EditorLogic.fetch;
                        if (e == null || e.ship == null) { result = "not in an editor"; return true; }
                        var file = Path.Combine(MainSystem.KspPath, "GameData/LunaMultiplayer/Data", string.IsNullOrEmpty(arg) ? "ship-dump.txt" : arg);
                        var sb = new StringBuilder();
                        foreach (var p in e.ship.parts.OrderBy(p => p.persistentId))
                        {
                            var cost = p.partInfo.cost + p.GetModuleCosts(p.partInfo.cost);
                            var target = (p as CompoundPart)?.target;
                            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0} {1} mass={2:0.0000} res={3:0.0000} cost={4:0.00} tgt={5} parent={6}",
                                p.persistentId, p.partInfo.name, p.mass, p.GetResourceMass(), cost,
                                target != null ? target.persistentId.ToString(CultureInfo.InvariantCulture) : "-",
                                p.parent != null ? p.parent.persistentId.ToString(CultureInfo.InvariantCulture) : "-"));
                        }
                        e.ship.GetShipCosts(out var dry, out var fuel);
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "total parts={0} mass={1:0.0000} cost={2:0.00}+{3:0.00}", e.ship.parts.Count, e.ship.GetTotalMass(), dry, fuel));
                        File.WriteAllText(file, sb.ToString());
                        result = "dumped " + e.ship.parts.Count + " parts";
                        return true;
                    }
                case "ed.name":
                    EditorLogic.fetch.shipNameField.text = arg;
                    EditorLogic.fetch.ship.shipName = arg;
                    sys.RequestPublish();
                    result = "named " + arg;
                    return true;
                case "ed.launch":
                    // "force" skips KSP's pre-flight checks (a test career may have no funds).
                    if (arg == "force")
                    {
                        // What launchVessel does once its checks pass: save the craft as "Auto-Saved Ship"
                        // (never over the player's own craft file), then go.
                        // Skipping the checks also skips "launch site not clear", so recover what's left on the pad.
                        CoopDevSystem.RecoverLeftovers("LaunchPad");
                        var e = EditorLogic.fetch;
                        e.ship.shipName = e.shipNameField.text;
                        var path = ShipConstruction.SaveShip(KSPUtil.SanitizeString(EditorLogic.autoShipName, '_', true));
                        HarmonyLib.AccessTools.Field(typeof(EditorLogic), "savedCraftPath").SetValue(e, path);
                        HarmonyLib.AccessTools.Field(typeof(EditorLogic), "launchSiteName").SetValue(e, "LaunchPad");
                        HarmonyLib.AccessTools.Method(typeof(EditorLogic), "goForLaunch").Invoke(e, null);
                    }
                    else EditorLogic.fetch.launchVessel();
                    result = "launching";
                    return true;
            }
            result = "unknown ed. command";
            return true;
        }
    }
}
