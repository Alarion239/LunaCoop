using LmpClient.Systems.VesselRemoveSys;
using System.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using KSP.UI.Screens;
using LmpClient.Base;
using LmpClient.Network;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.VesselSwitcherSys;
using LmpClient.Systems.Warp;
using LmpClient.Utilities;
using LmpClient.VesselUtilities;
using LmpCommon.Coop;
using LmpCommon.Enums;
using UnityEngine;

namespace LmpClient.Systems.CoopDev
{
    /// <summary>
    /// LunaCoop developer test harness. Completely inert unless the file
    /// GameData/LunaMultiplayer/Data/coop-dev.txt exists (it is never shipped).
    /// Reads commands from Data/coop-cmd.txt (one per line, file is deleted after reading),
    /// logs results to Data/coop-dev.log and writes the game state to Data/coop-status.txt twice a second.
    /// </summary>
    public class CoopDevSystem : System<CoopDevSystem>
    {
        public CoopDevSystem()
        {
            SetupRoutine(new RoutineDefinition(250, RoutineExecution.Update, Tick));
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.LateUpdate, Track));
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.FixedUpdate, Watch));
            SetupRoutine(new RoutineDefinition(250, RoutineExecution.Update, Coop.CoopSessionLog.SessionTick));
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.LateUpdate, Coop.CoopSessionLog.SessionTrack));
        }

        internal const string TrackHeader = "ut,vessel,body,x,y,z,qx,qy,qz,qw,driving,packed,realtime,kind,delayMs,newestAgeMs,count,lateInsertThisFrame,frame,appliedGap,eva,apA,peA,asleep,kinematic,otherContacts";

        /// <summary>
        /// Harness "stepcheck": checks <see cref="Coop.CoopFrames.BeforePhysicsStep(CelestialBody,Snapshot,double)"/>
        /// against KSP's own physics. For a coasting vessel this game flies: where its root is when the replay places
        /// drawn ships (just before the simulation), and where the simulation then takes it. Working back from the
        /// second must give the first.
        /// </summary>
        private static System.Collections.IEnumerator StepCheck(int steps)
        {
            var captured = false;
            var pre = default(Snapshot);
            TimingManager.UpdateAction before = () =>
            {
                var a = FlightGlobals.ActiveVessel;
                if (a == null || a.packed || a.rootPart?.rb == null) return;
                pre = Coop.CoopFrames.Capture(a, Planetarium.GetUniversalTime());
                pre.Pos = Coop.CoopFrames.FromD(Coop.CoopFrames.WorldToBodyPos(a.mainBody, a.rootPart.rb.position));
                captured = true;
            };
            TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, before);
            double worst = 0, sum = 0, rot = 0;
            var n = 0;
            var last = Vec3d.Zero;
            var wait = new WaitForFixedUpdate();
            for (var i = 0; i < steps; i++)
            {
                captured = false;
                yield return wait;
                var v = FlightGlobals.ActiveVessel;
                if (!captured || v == null || v.packed || v.rootPart?.rb == null) continue;
                var post = Coop.CoopFrames.Capture(v, pre.Ut);
                post.Pos = Coop.CoopFrames.FromD(Coop.CoopFrames.WorldToBodyPos(v.mainBody, v.rootPart.rb.position));
                var back = Coop.CoopFrames.BeforePhysicsStep(v.mainBody, post, TimeWarp.fixedDeltaTime);
                last = back.Pos - pre.Pos;
                worst = Math.Max(worst, last.Length);
                sum += last.Length;
                var dq = (back.Rot * pre.Rot.Conjugate).Normalized;
                rot = Math.Max(rot, 2 * Math.Sqrt(dq.X * dq.X + dq.Y * dq.Y + dq.Z * dq.Z));
                n++;
            }
            TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, before);
            var av = FlightGlobals.ActiveVessel;
            var b = av.mainBody;
            Log($"stepcheck {b.bodyName} alt={av.altitude:F0} inverseRotation={b.inverseRotation}: {n} steps, placed off by mean {sum / Math.Max(1, n) * 100:F2} cm, " +
                $"worst {worst * 100:F2} cm, last ({last.X:F3}, {last.Y:F3}, {last.Z:F3}) m, turned off by up to {rot * 57.2958:F5} deg; " +
                $"frame velocity {Coop.CoopFrames.FrameVelocity(b, av.CoMD).magnitude:F1} m/s, krakensbane {Krakensbane.GetFrameVelocity().magnitude:F1} m/s");
        }

        /// <summary>
        /// Harness "dockingline": closes in along the target port's axis as a pilot does with RCS, up to where the
        /// ports' magnets take over (0.4 m); from there KSP docks the ships, or not.
        /// </summary>
        private static System.Collections.IEnumerator SteerToPort(Vessel ship, Vessel target, Transform ours, Transform theirs, float speed)
        {
            var wait = new WaitForFixedUpdate();
            var last = Vector3.zero;
            for (var i = 0; i < 3000; i++)
            {
                yield return wait;
                if (ship == null || target == null || ours == null || theirs == null || ship.packed || target.packed) break;
                var offset = ours.position - theirs.position;
                if (offset.magnitude < 0.4f)
                {
                    Log($"dockingline: ports {offset.magnitude:F2} m apart, facing {Vector3.Dot(ours.forward, -theirs.forward):F4}, left to the magnets");
                    yield break;
                }
                if (i > 0)
                {
                    var axis = theirs.forward;
                    var aside = Vector3.ProjectOnPlane(offset, axis);
                    var change = Vector3.ClampMagnitude(-axis * speed - aside - (offset - last) / TimeWarp.fixedDeltaTime, 0.05f);
                    foreach (var part in ship.parts)
                        if (part.rb != null) part.rb.AddForce(change, ForceMode.VelocityChange);
                }
                last = offset;
            }
            Log("dockingline: never got there");
        }

        private static int _watchSteps;
        private static Vessel _watchVessel;
        private static double[] _watchBase;
        private static double _watchGround;
        private static Vector3d _watchOrigin, _watchBody;

        /// <summary>
        /// Harness "watch": every physics step, the heights (along local up, cm from the first step) of the active
        /// vessel's control part, root part, centre of mass and lowest part, and the root's vertical speed.
        /// </summary>
        public static bool WatchActive(Vessel v) => _watchSteps > 0 && ReferenceEquals(v, _watchVessel);

        private static void Watch()
        {
            if (_watchSteps <= 0) return;
            _watchSteps--;
            var v = _watchVessel;
            if (v == null || !v.loaded || v.rootPart == null) { _watchSteps = 0; return; }
            var body = v.mainBody.position;
            // In double: "up" in single precision, dotted with a vector 600 km long, is only good to some 4 cm, and the
            // rounding flips as the ship moves by millimetres (it showed as jumps of 3 cm that never happened).
            var up = ((Vector3d)v.rootPart.partTransform.position - body).normalized;
            double H(Vector3 world) => Vector3d.Dot((Vector3d)world - body, up);
            var low = v.parts.OrderBy(p => H(p.partTransform.position)).First();
            var now = new[] { H(v.vesselTransform.position), H(v.rootPart.partTransform.position), H(v.CoM), H(low.partTransform.position) };
            var groundR = Coop.CoopFrames.GroundBelow(v.mainBody, v.rootPart.partTransform.position);
            if (_watchBase == null) { _watchBase = now; _watchGround = groundR; _watchOrigin = FloatingOrigin.Offset; _watchBody = body; }
            var rb = v.rootPart.Rigidbody;
            var cap = Coop.CoopFrames.Capture(v, Planetarium.GetUniversalTime());
            var rep = "";
            if (Coop.CoopReplicaSystem.Singleton.Replicas.TryGetValue(v.id, out var r) && r.Buffer.Count > 0)
            {
                var nw = r.Buffer.Newest;
                var older = r.Buffer.AtOrBefore(nw.Ut - 0.1);
                Coop.CoopReplicaSystem.Singleton.TryGetPresentPose(r, out var pp, out var kind);
                var bodyD = v.mainBody;
                var poseH = (Coop.CoopFrames.BodyToWorldPos(bodyD, Coop.CoopFrames.ToD(pp.Pos)) - body).magnitude;
                var newestH = (Coop.CoopFrames.BodyToWorldPos(bodyD, Coop.CoopFrames.ToD(nw.Pos)) - body).magnitude;
                var rootR = ((Vector3d)v.rootPart.partTransform.position - body).magnitude;
                rep = $"poseVsRoot={(poseH - rootR) * 100:F2} newestVsRoot={(newestH - rootR) * 100:F2} gOff={r.GroundOffset * 100:F2} n={r.Buffer.Count} " + $"rep ahead={Planetarium.GetUniversalTime() - nw.Ut:F3} kind={kind} newestV={nw.Vel.Length:F3} olderV={older.Vel.Length:F3} olderDt={nw.Ut - older.Ut:F3} extra={r.Extra.Length:F2} poseV={pp.Vel.Length:F3} ";
            }
            var parts = "";
            {
                var bodyW = v.mainBody;
                Part worst = null; var worstV = Vector3d.zero; var n = 0; var sum = Vector3d.zero; var m = 0.0;
                foreach (var p in v.parts)
                {
                    if (p.rb == null || p.rb.isKinematic) continue;
                    var srf = (Vector3d)p.rb.velocity + Krakensbane.GetFrameVelocity() - Coop.CoopFrames.FrameVelocity(bodyW, p.rb.worldCenterOfMass);
                    sum += srf * p.rb.mass; m += p.rb.mass; n++;
                    if (worst == null || srf.magnitude > worstV.magnitude) { worst = p; worstV = srf; }
                }
                var rootSrf = rb != null ? (Vector3d)rb.velocity + Krakensbane.GetFrameVelocity() - Coop.CoopFrames.FrameVelocity(bodyW, rb.worldCenterOfMass) : Vector3d.zero;
                var mean = m > 0 ? sum / m : Vector3d.zero;
                parts = $"rootSrf={rootSrf.magnitude:F3} massMean={mean.magnitude:F3} (up {Vector3d.Dot(mean, up):F3}) worst={worst?.partInfo.title}:{worstV.magnitude:F3} rbParts={n}/{v.parts.Count} inv={bodyW.inverseRotation} kb={Krakensbane.GetFrameVelocity().magnitude:F2} ";
            }
            LunaLog.Log($"[CoopDev] watch {rep}{parts}cap v={cap.Vel.Length:F3} m/s spin={cap.AngVel.Length * 57.3:F2} deg/s packed={v.packed} ut={Planetarium.GetUniversalTime():F3} driving={(Coop.CoopReplicaSystem.Singleton.IsDriving(v.id) ? 1 : 0)} " +
                        $"control({v.GetReferenceTransformPart()?.partInfo.title})={(now[0] - _watchBase[0]) * 100:F2} root({v.rootPart.partInfo.title})={(now[1] - _watchBase[1]) * 100:F2} " +
                        $"ground={(groundR - _watchGround) * 100:F2} originMoved={(FloatingOrigin.Offset - _watchOrigin).magnitude:F3} bodyMoved={(body - _watchBody).magnitude:F3} " +
                        $"com={(now[2] - _watchBase[2]) * 100:F2} lowest({low.partInfo.title})={(now[3] - _watchBase[3]) * 100:F2} cm " +
                        $"rootVup={(rb != null ? Vector3d.Dot((Vector3d)rb.velocity, up) : 0):F3} kinematic={(rb != null && rb.isKinematic)} mass={v.GetTotalMass():F3}");
        }

        /// <summary>One track.csv row: the body-fixed pose of a loaded vessel (see <see cref="TrackHeader"/>).</summary>
        internal static string TrackRow(Vessel v, double ut)
        {
            var inv = CultureInfo.InvariantCulture;
            var p = Coop.CoopFrames.WorldToBodyPos(v.mainBody, v.vesselTransform.position);
            var r = Coop.CoopFrames.WorldToBodyRot(v.mainBody, v.vesselTransform.rotation);
            return string.Join(",", ut.ToString("F4", inv), v.id.ToString(), v.mainBody.flightGlobalsIndex.ToString(inv),
                p.x.ToString("F4", inv), p.y.ToString("F4", inv), p.z.ToString("F4", inv),
                r.x.ToString("F6", inv), r.y.ToString("F6", inv), r.z.ToString("F6", inv), r.w.ToString("F6", inv),
                Coop.CoopReplicaSystem.Singleton.IsDriving(v.id) ? "1" : "0", v.packed ? "1" : "0",
                Time.realtimeSinceStartup.ToString("F4", inv), ReplicaDiag(v.id, ut), AppliedGap(v, p), EvaState(v),
                v.orbit != null ? v.orbit.ApA.ToString("F1", inv) : "", v.orbit != null ? v.orbit.PeA.ToString("F1", inv) : "",
                Bodies(v, true).ToString(inv), Bodies(v, false).ToString(inv), OtherContacts(v).ToString(inv));
        }

        /// <summary>How many of the vessel's part rigidbodies are asleep (or kinematic).</summary>
        /// <summary>How many colliders of other vessels the vessel's parts are touching (KSP's own collision record).</summary>
        private static int OtherContacts(Vessel v)
        {
            var n = 0;
            foreach (var part in v.parts)
            {
                if (part == null || part.currentCollisions == null) continue;
                for (var i = 0; i < part.currentCollisions.Count; i++)
                {
                    var c = part.currentCollisions.KeyAt(i);
                    if (c == null) continue;
                    var other = FlightGlobals.GetPartUpwardsCached(c.gameObject);
                    if (other != null && other.vessel != v) n++;
                }
            }
            return n;
        }

        private static int Bodies(Vessel v, bool asleep)
        {
            var n = 0;
            foreach (var part in v.parts)
            {
                var rb = part != null ? part.rb : null;
                if (rb == null) continue;
                if (asleep ? rb.IsSleeping() : rb.isKinematic) n++;
            }
            return n;
        }

        /// <summary>The status snapshot (also written to the harness's coop-status.txt).</summary>
        internal static string StatusText() => BuildStatus();

        private static float _trackUntil;
        private static double _lastTrackUt;
        private static StreamWriter _trackWriter;

        private static string ReplicaDiag(Guid id, double ut)
        {
            var inv = CultureInfo.InvariantCulture;
            var r = Coop.CoopReplicaSystem.Singleton.GetReplica(id);
            if (r == null || r.Buffer.Count == 0) return $",,,,,{Time.frameCount}";
            return string.Join(",", r.LastKind.ToString(), (r.Delay.Delay * 1000).ToString("F0", inv),
                ((ut - r.Buffer.Newest.Ut) * 1000).ToString("F0", inv), r.Buffer.Count.ToString(inv),
                r.LastInsertFrame == Time.frameCount ? "1" : "0", Time.frameCount.ToString(inv));
        }

        private static string AppliedGap(Vessel v, Vector3d bodyPos)
        {
            var r = Coop.CoopReplicaSystem.Singleton.GetReplica(v.id);
            if (r == null || !Coop.CoopReplicaSystem.Singleton.IsDriving(v.id)) return "";
            var a = r.LastAppliedPos;
            return (bodyPos - new Vector3d(a.X, a.Y, a.Z)).magnitude.ToString("F3", CultureInfo.InvariantCulture);
        }

        private static string EvaState(Vessel v)
        {
            if (!v.isEVA || v.evaController == null) return "";
            var fsm = v.evaController.fsm;
            return (fsm?.currentStateName ?? "?").Replace(",", " ") + (v.evaController.isRagdoll ? "/ragdoll" : "");
        }

        /// <summary>Logs the body-fixed position of every loaded vessel at each new game time (for sync error measurement).</summary>
        private void Track()
        {
            if (_trackWriter == null) return;
            if (Time.realtimeSinceStartup > _trackUntil || !HighLogic.LoadedSceneIsFlight)
            {
                _trackWriter.Close();
                _trackWriter = null;
                Log("tracking finished");
                return;
            }
            var ut = Planetarium.GetUniversalTime();
            if (ut <= _lastTrackUt) return;
            _lastTrackUt = ut;
            foreach (var v in FlightGlobals.VesselsLoaded)
            {
                if (v == null || v.mainBody == null) continue;
                _trackWriter.WriteLine(TrackRow(v, ut));
            }
        }

        protected override bool AlwaysEnabled => true;
        public override string SystemName { get; } = nameof(CoopDevSystem);

        private static string DataDir => CommonUtil.CombinePaths(MainSystem.KspPath, "GameData", "LunaMultiplayer", "Data");
        private static string FlagFile => Path.Combine(DataDir, "coop-dev.txt");
        private static string CmdFile => Path.Combine(DataDir, "coop-cmd.txt");
        private static string LogFile => Path.Combine(DataDir, "coop-dev.log");
        private static string StatusFile => Path.Combine(DataDir, "coop-status.txt");

        private bool? _active;
        private float _lastStatus;
        private bool _autoConnectDone;

        /// <summary>Extra lines other co-op systems can publish into the status file.</summary>
        public static readonly Dictionary<string, string> Extra = new Dictionary<string, string>();

        /// <summary>True when the harness flag file exists (other co-op systems publish extra status only then).</summary>
        public static bool HarnessOn => Singleton.Active;

        private bool Active
        {
            get
            {
                if (!_active.HasValue)
                    _active = File.Exists(FlagFile);
                return _active.Value;
            }
        }

        private void Tick()
        {
            if (string.IsNullOrEmpty(MainSystem.KspPath) || !Active) return;

            try
            {
                if (!_autoConnectDone && HighLogic.LoadedScene == GameScenes.MAINMENU && MainSystem.NetworkState <= ClientState.Disconnected)
                {
                    var flag = File.ReadAllText(FlagFile);
                    if (flag.Contains("autoconnect"))
                    {
                        _autoConnectDone = true;
                        Log("autoconnect");
                        Connect();
                    }
                }

                if (File.Exists(CmdFile))
                {
                    var lines = File.ReadAllLines(CmdFile);
                    File.Delete(CmdFile);
                    foreach (var line in lines)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length == 0 || trimmed.StartsWith("#")) continue;
                        try
                        {
                            Log("> " + trimmed + " => " + Execute(trimmed));
                        }
                        catch (Exception e)
                        {
                            Log("> " + trimmed + " => ERROR " + e.Message);
                        }
                    }
                }

                if (Time.realtimeSinceStartup - _lastStatus > 0.5f)
                {
                    _lastStatus = Time.realtimeSinceStartup;
                    File.WriteAllText(StatusFile, BuildStatus());
                }
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[CoopDev] {e}");
            }
        }

        private static void Log(string text)
        {
            File.AppendAllText(LogFile, $"[{DateTime.Now:HH:mm:ss.fff}] {text}\n");
        }

        private static void Connect()
        {
            var server = SettingsSystem.CurrentSettings.Servers[0];
            NetworkConnection.ConnectToServer(server.Address, server.Port, server.Password);
        }

        private static string Execute(string command)
        {
            var parts = command.Split(new[] { ' ' }, 2);
            var verb = parts[0].ToLowerInvariant();
            var arg = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            var vessel = FlightGlobals.ActiveVessel;

            switch (verb)
            {
                case "connect":
                    Connect();
                    return "connecting";
                case "disconnect":
                    NetworkConnection.Disconnect("coop-dev disconnect");
                    return "ok";
                case "scene":
                    // "scene <name>" leaves as the pause menu does (saving first); "scene <name> nosave" as KSP's crash
                    // results dialog and "exit without saving" do.
                    var sceneArgs = arg.Split(' ');
                    if (HighLogic.LoadedSceneIsFlight && !(sceneArgs.Length > 1 && sceneArgs[1] == "nosave"))
                        GamePersistence.SaveGame("persistent", HighLogic.SaveFolder, SaveMode.OVERWRITE);
                    arg = sceneArgs[0];
                    switch (arg)
                    {
                        case "spacecenter": HighLogic.LoadScene(GameScenes.SPACECENTER); break;
                        case "tracking": HighLogic.LoadScene(GameScenes.TRACKSTATION); break;
                        case "mainmenu": HighLogic.LoadScene(GameScenes.MAINMENU); break;
                        default: return "unknown scene";
                    }
                    return "loading " + arg;
                case "launch":
                    {
                        var path = Path.Combine(MainSystem.KspPath, arg);
                        if (!File.Exists(path)) return "no craft at " + path;
                        var craftNode = ConfigNode.Load(path);
                        RecoverLeftovers("LaunchPad");
                        // Pick the crew after recovering leftovers, so their kerbals are free again.
                        var manifest = VesselCrewManifest.FromConfigNode(craftNode);
                        manifest = HighLogic.CurrentGame.CrewRoster.DefaultCrewForVessel(craftNode, manifest);
                        Coop.CoopEditorSystem.LaunchingCraftFile = HighLogic.LoadedSceneIsEditor;
                        FlightDriver.StartWithNewLaunch(path, "Squad/Flags/default", "LaunchPad", manifest);
                        var refusal = LmpClient.Harmony.FlightDriver_StartWithNewLaunch.LastRefusal;
                        return refusal != null ? "launch refused: " + refusal : "launching " + arg;
                    }
                case "throttle":
                    FlightInputHandler.state.mainThrottle = Mathf.Clamp01(float.Parse(arg, CultureInfo.InvariantCulture));
                    return "throttle " + FlightInputHandler.state.mainThrottle;
                case "stage":
                    StageManager.ActivateNextStage();
                    return "staged";
                case "sas":
                    vessel.ActionGroups.SetGroup(KSPActionGroup.SAS, arg == "on");
                    return "sas " + arg;
                case "eva":
                    {
                        // eva: the first kerbal aboard the active vessel steps out, and becomes the active vessel.
                        foreach (var part in vessel.parts)
                        {
                            if (part.protoModuleCrew.Count == 0) continue;
                            var eva = FlightEVA.fetch.spawnEVA(part.protoModuleCrew[0], part, part.airlock, true);
                            if (eva == null) return "eva failed";
                            FlightGlobals.ForceSetActiveVessel(eva.vessel);
                            return $"eva {eva.vessel.vesselName} id={eva.vessel.id}";
                        }
                        return "no crew";
                    }
                case "replicacontacts":
                    Coop.CoopReplicaContacts.Enabled = arg != "off";
                    return "lighter drawn vessels pass through heavier local ones: " + Coop.CoopReplicaContacts.Enabled;
                case "contacts":
                    {
                        // contacts <vesselId> <vesselId>: how many of the two vessels' solid collider pairs the physics
                        // engine currently lets touch.
                        var ids = arg.Split(' ');
                        var va = FlightGlobals.FindVessel(new Guid(ids[0]));
                        var vb = FlightGlobals.FindVessel(new Guid(ids[1]));
                        if (va == null || vb == null || !va.loaded || !vb.loaded) return "vessel not loaded";
                        var ca = va.parts.SelectMany(p => p.GetComponentsInChildren<Collider>(true)).Where(c => c != null && !c.isTrigger).ToList();
                        var cb = vb.parts.SelectMany(p => p.GetComponentsInChildren<Collider>(true)).Where(c => c != null && !c.isTrigger).ToList();
                        var total = 0;
                        var touching = 0;
                        foreach (var a in ca)
                        foreach (var b in cb)
                        {
                            total++;
                            if (!Physics.GetIgnoreCollision(a, b)) touching++;
                        }
                        // The gap between the two vessels' boxes of active colliders (0 when they overlap).
                        Bounds Box(List<Collider> cs)
                        {
                            var box = new Bounds(); var first = true;
                            foreach (var c in cs)
                            {
                                if (!c.enabled || !c.gameObject.activeInHierarchy) continue;
                                if (first) box = c.bounds; else box.Encapsulate(c.bounds);
                                first = false;
                            }
                            return box;
                        }
                        var ba = Box(ca); var bb = Box(cb);
                        float Axis(float aMin, float aMax, float bMin, float bMax) => Mathf.Max(0f, Mathf.Max(aMin - bMax, bMin - aMax));
                        var gap = new Vector3(Axis(ba.min.x, ba.max.x, bb.min.x, bb.max.x), Axis(ba.min.y, ba.max.y, bb.min.y, bb.max.y),
                            Axis(ba.min.z, ba.max.z, bb.min.z, bb.max.z)).magnitude;
                        return $"touching {touching} of {total} collider pairs, gap {gap:F2} m ({va.vesselName} / {vb.vesselName})";
                    }
                case "experiment":
                    {
                        // experiment run|collect|reset|state: the active vessel's science experiments. run gathers
                        // data without the results dialog, collect moves it into the pod (KSP's "Collect all"), reset
                        // runs the reset (a goo cleaned by a scientist ends the same way).
                        var exps = vessel.FindPartModulesImplementing<ModuleScienceExperiment>();
                        switch (arg)
                        {
                            case "run":
                                var gather = typeof(ModuleScienceExperiment).GetMethod("gatherData",
                                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                                var started = 0;
                                foreach (var e in exps)
                                {
                                    if (e.Deployed || e.Inoperable) continue;
                                    e.StartCoroutine((System.Collections.IEnumerator)gather.Invoke(e, new object[] { false }));
                                    started++;
                                }
                                return $"running {started} of {exps.Count}";
                            case "collect":
                                var containers = vessel.FindPartModulesImplementing<ModuleScienceContainer>();
                                if (containers.Count == 0) return "no container";
                                containers[0].CollectAllEvent();
                                return $"collected into {containers[0].part.partInfo.title}";
                            case "reset":
                                foreach (var e in exps) e.ResetExperiment();
                                return $"reset {exps.Count}";
                            case "transmit":
                                {
                                    // transmit: every result aboard (experiments and containers) is handed to R&D as a
                                    // transmission would, one after another in the same frame.
                                    if (ResearchAndDevelopment.Instance == null) return "no R&D in this game";
                                    var sent = new List<string>();
                                    foreach (var holder in vessel.FindPartModulesImplementing<IScienceDataContainer>())
                                    foreach (var d in holder.GetData())
                                    {
                                        var subject = ResearchAndDevelopment.GetSubjectByID(d.subjectID);
                                        if (subject == null) continue;
                                        ResearchAndDevelopment.Instance.SubmitScienceData(d.dataAmount * d.baseTransmitValue, subject, 1f, vessel.protoVessel);
                                        holder.DumpData(d);
                                        sent.Add(d.subjectID);
                                    }
                                    return $"transmitted {sent.Count}: {string.Join(", ", sent)}";
                                }
                            default:
                                var stored = vessel.FindPartModulesImplementing<ModuleScienceContainer>().Sum(c => c.GetScienceCount());
                                return $"experiments={exps.Count} deployed={exps.Count(e => e.Deployed)} inoperable={exps.Count(e => e.Inoperable)} " +
                                       $"withData={exps.Count(e => e.GetScienceCount() > 0)} inContainers={stored}";
                        }
                    }
                case "evaevent":
                    {
                        // evaevent [text]: list the active kerbal's current FSM events, or run the first one whose
                        // name contains text (e.g. "let go" to drop from a ladder).
                        var eva = FlightGlobals.ActiveVessel?.evaController;
                        if (eva == null || eva.fsm?.CurrentState == null) return "not a kerbal";
                        var events = eva.fsm.CurrentState.StateEvents;
                        if (string.IsNullOrEmpty(arg))
                            return $"{eva.fsm.currentStateName}: " + string.Join(" | ", events.Select(e => e.name).ToArray());
                        var match = events.FirstOrDefault(e => e.name.IndexOf(arg, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (match == null) return $"no event like '{arg}' in {eva.fsm.currentStateName}";
                        eva.fsm.RunEvent(match);
                        return $"ran {match.name} -> {eva.fsm.currentStateName}";
                    }
                case "inplace":
                    Coop.CoopInPlaceUpdate.Enabled = arg != "off";
                    return "in-place updates " + (Coop.CoopInPlaceUpdate.Enabled ? "on" : "off");
                case "resend":
                    {
                        // resend <count> [seconds]: send the active vessel <count> times with forceReload over [seconds]
                        // (what LMP did on a burst of crew/science changes).
                        var a = arg.Split(' ');
                        var count = int.Parse(a[0], CultureInfo.InvariantCulture);
                        var over = a.Length > 1 ? float.Parse(a[1], CultureInfo.InvariantCulture) : 3f;
                        var target = vessel;
                        for (var i = 0; i < count; i++)
                            CoroutineUtil.StartDelayedRoutine("CoopDevResend", () =>
                                VesselProtoSys.VesselProtoSystem.Singleton.MessageSender.SendVesselMessage(target, true, "harness resend"),
                                i * over / count);
                        return $"resending {target.vesselName} {count} times over {over:F1} s";
                    }
                case "discoveryload":
                    {
                        // discoveryload: does stock DiscoveryInfo.Load read "Infinity" here, on the main thread and in
                        // one of LMP's tasks?
                        string Load()
                        {
                            var node = new ConfigNode("DISCOVERY");
                            node.AddValue("state", "29");
                            node.AddValue("lastObservedTime", "12.5");
                            node.AddValue("lifetime", "Infinity");
                            node.AddValue("refTime", "Infinity");
                            node.AddValue("size", "2");
                            try
                            {
                                var info = new DiscoveryInfo(vessel);
                                info.Load(node);
                                return $"{System.Threading.Thread.CurrentThread.CurrentCulture.Name}: ok, lifetime={info.unobservedLifetime}";
                            }
                            catch (Exception e) { return $"{System.Threading.Thread.CurrentThread.CurrentCulture.Name}: {e.GetType().Name} {e.Message}"; }
                        }
                        string inTask = null;
                        SystemBase.TaskFactory.StartNew(() => inTask = Load()).Wait(10000);
                        return $"main {Load()} | task {inTask ?? "?"}";
                    }
                case "parseinf":
                    {
                        // parseinf: how this KSP parses the tokens KSP writes for an infinite double.
                        string Try(string text)
                        {
                            try { return double.Parse(text).ToString(CultureInfo.InvariantCulture); }
                            catch (Exception e) { return e.GetType().Name; }
                        }
                        var thread = System.Threading.Thread.CurrentThread;
                        var own = thread.CurrentCulture;
                        var sb = new System.Text.StringBuilder($"own={own.Name}");
                        try
                        {
                            foreach (var name in new[] { "", "en-US", "ru-RU", "de-DE", "fr-FR", "sv-SE" })
                            {
                                thread.CurrentCulture = new CultureInfo(name);
                                var written = double.PositiveInfinity.ToString();
                                sb.Append($" | {(name == "" ? "invariant" : name)} writes '{written}', parse('Infinity')={Try("Infinity")}, " +
                                          $"parse('{written}')={Try(written)}, 0.5 as '{0.5}'");
                            }
                        }
                        finally { thread.CurrentCulture = own; }
                        return sb.ToString();
                    }
                case "push":
                    {
                        // push <east> <north> <up>: instant velocity change (m/s) of the active vessel, e.g. to move a kerbal.
                        var a = arg.Split(' ');
                        var inv = CultureInfo.InvariantCulture;
                        var up = (Vector3)(vessel.CoMD - vessel.mainBody.position).normalized;
                        var north = Vector3.ProjectOnPlane((Vector3)vessel.mainBody.transform.up, up).normalized;
                        var east = Vector3.Cross(up, north);
                        var dv = east * float.Parse(a[0], inv) + north * float.Parse(a[1], inv) + up * float.Parse(a[2], inv);
                        foreach (var part in vessel.parts)
                            if (part.rb != null) part.rb.AddForce(dv, ForceMode.VelocityChange);
                        return "pushed " + dv.magnitude.ToString("F1", inv) + " m/s";
                    }
                case "pushaway":
                    {
                        // pushaway <m/s> <up m/s>: push the active vessel level away from the nearest other loaded vessel.
                        var a = arg.Split(' ');
                        var inv = CultureInfo.InvariantCulture;
                        Vessel nearest = null;
                        foreach (var other in FlightGlobals.VesselsLoaded)
                            if (other != null && other != vessel && (nearest == null || (other.CoMD - vessel.CoMD).sqrMagnitude < (nearest.CoMD - vessel.CoMD).sqrMagnitude))
                                nearest = other;
                        if (nearest == null) return "nothing near";
                        var up = (Vector3)(vessel.CoMD - vessel.mainBody.position).normalized;
                        var away = Vector3.ProjectOnPlane((Vector3)(vessel.CoMD - nearest.CoMD), up).normalized;
                        var dv = away * float.Parse(a[0], inv) + up * float.Parse(a.Length > 1 ? a[1] : "0", inv);
                        foreach (var part in vessel.parts)
                            if (part.rb != null) part.rb.AddForce(dv, ForceMode.VelocityChange);
                        return $"pushed {dv.magnitude.ToString("F1", inv)} m/s away from {nearest.vesselName}";
                    }
                case "sasmode":
                    vessel.Autopilot.SetMode((VesselAutopilot.AutopilotMode)Enum.Parse(typeof(VesselAutopilot.AutopilotMode), arg, true));
                    return "sas mode " + vessel.Autopilot.Mode;
                case "rcs":
                    vessel.ActionGroups.SetGroup(KSPActionGroup.RCS, arg == "on");
                    return "rcs " + arg;
                case "stepcheck":
                    MainSystem.Singleton.StartCoroutine(StepCheck(string.IsNullOrEmpty(arg) ? 100 : int.Parse(arg, CultureInfo.InvariantCulture)));
                    return "checking";
                case "rendezvous":
                    {
                        // rendezvous <vesselId> <metres>: put the active vessel that far from the target, same orbit
                        // and velocity, offset away from the planet (stays put relative to it for a while).
                        var a = arg.Split(' ');
                        var target = FlightGlobals.FindVessel(new Guid(a[0]));
                        if (target == null) return "no such vessel";
                        var up = (target.CoMD - target.mainBody.position).normalized;
                        FlightGlobals.fetch.SetShipOrbitRendezvous(target, up * double.Parse(a[1], CultureInfo.InvariantCulture), Vector3d.zero);
                        return "placed by " + target.vesselName;
                    }
                case "dockingline":
                    {
                        // dockingline <vesselId> <metres> <m/s>: turn and move the active vessel so that its docking port
                        // faces the target's from that distance, closing in at that speed.
                        var a = arg.Split(' ');
                        var inv = CultureInfo.InvariantCulture;
                        var target = FlightGlobals.FindVessel(new Guid(a[0]));
                        if (target == null || !target.loaded || target.packed || vessel.packed) return "target not in physics";
                        var ours = vessel.FindPartModuleImplementing<ModuleDockingNode>()?.nodeTransform;
                        var theirs = target.FindPartModuleImplementing<ModuleDockingNode>()?.nodeTransform;
                        if (ours == null || theirs == null) return "no docking ports";
                        var turn = Quaternion.FromToRotation(ours.forward, -theirs.forward);
                        var pivot = ours.position;
                        var goal = theirs.position + theirs.forward * float.Parse(a[1], inv);
                        var vel = target.rootPart.rb.velocity;
                        foreach (var part in vessel.parts)
                        {
                            if (part.rb == null || part.physicalSignificance != Part.PhysicalSignificance.FULL) continue;
                            part.partTransform.SetPositionAndRotation(goal + turn * (part.partTransform.position - pivot), turn * part.partTransform.rotation);
                            part.rb.position = part.partTransform.position;
                            part.rb.rotation = part.partTransform.rotation;
                            part.rb.velocity = vel;
                            part.rb.angularVelocity = Vector3.zero;
                        }
                        MainSystem.Singleton.StartCoroutine(SteerToPort(vessel, target, ours, theirs, float.Parse(a[2], inv)));
                        return $"lined up with {target.vesselName}'s docking port";
                    }
                case "undock":
                    {
                        // undock: the port's own "Undock" button, on the first docked port of the active vessel.
                        var docked = vessel.FindPartModulesImplementing<ModuleDockingNode>().Find(p => p.state != null && p.state.StartsWith("Docked") && p.Events["Undock"].active);
                        if (docked == null) return "nothing docked";
                        docked.Undock();
                        return "undocked";
                    }
                case "ports":
                    {
                        // ports: the docking ports in physics range, as KSP has them.
                        var lines = new List<string>();
                        foreach (var v in FlightGlobals.VesselsLoaded)
                            foreach (var port in v.FindPartModulesImplementing<ModuleDockingNode>())
                                lines.Add($"{v.vesselName}: state '{port.state}' fsm {(port.fsm == null ? "none" : port.fsm.Started ? port.fsm.currentStateName : "not started")} " +
                                          $"listed {v.dockingPorts.Contains(port)} enabled {port.isEnabled}/{port.enabled} other {port.otherNode?.vessel?.vesselName ?? "-"} packed {v.packed} " +
                                          $"types [{string.Join(",", new List<string>(port.nodeTypes).ToArray())}] gendered {port.gendered} snap {port.snapRotation}/{port.snapOffset} " +
                                          $"range {port.acquireRange} fwd {port.acquireMinFwdDot} roll {port.acquireMinRollDot} physicsless {HarmonyLib.Traverse.Create(port).Field("physicsLessMode").GetValue()} found {port.FindNodeApproaches()?.vessel?.vesselName ?? "-"}");
                        return lines.Count == 0 ? "no ports" : string.Join(" | ", lines.ToArray());
                    }
                case "approach":
                    {
                        // approach <vesselId> <m/s>: instant velocity change of the active vessel toward the target.
                        var a = arg.Split(' ');
                        var target = FlightGlobals.FindVessel(new Guid(a[0]));
                        if (target == null || vessel == null) return "no such vessel";
                        var dir = ((Vector3)(target.CoMD - vessel.CoMD)).normalized;
                        var dv = dir * float.Parse(a[1], CultureInfo.InvariantCulture);
                        foreach (var part in vessel.parts)
                            if (part.rb != null) part.rb.AddForce(dv, ForceMode.VelocityChange);
                        return $"approaching {target.vesselName} from {(target.CoMD - vessel.CoMD).magnitude:F1} m";
                    }
                case "setorbit":
                    {
                        // setorbit <body> <altitude km>
                        var a = arg.Split(' ');
                        var body = FlightGlobals.Bodies.Find(b => b.bodyName.Equals(a[0], StringComparison.OrdinalIgnoreCase));
                        var sma = body.Radius + double.Parse(a[1], CultureInfo.InvariantCulture) * 1000;
                        FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, 0, sma, 0, 0, 0, 0, 0);
                        return $"orbit {body.bodyName} sma {sma}";
                    }
                case "warp":
                    TimeWarp.fetch.Mode = TimeWarp.Modes.HIGH;
                    TimeWarp.SetRate(int.Parse(arg), false);
                    return "requested rails " + arg;
                case "warpphys":
                    TimeWarp.fetch.Mode = TimeWarp.Modes.LOW;
                    TimeWarp.SetRate(int.Parse(arg), false);
                    return "requested physics " + arg;
                case "warpkey":
                    {
                        // What the warp keys do: TimeWarp's private setRate, one step up or down.
                        var index = TimeWarp.CurrentRateIndex + (arg == "down" ? -1 : 1);
                        HarmonyLib.AccessTools.Method(typeof(TimeWarp), "setRate", new[] { typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })
                            .Invoke(TimeWarp.fetch, new object[] { Math.Max(0, index), false, false, true, true });
                        return "warp key " + (arg == "down" ? "down" : "up");
                    }
                case "warpto":
                    // What "warp to next morning" does, N seconds ahead (or to the next morning with no number).
                    {
                        var ahead = string.IsNullOrEmpty(arg) ? 0 : double.Parse(arg, CultureInfo.InvariantCulture);
                        if (ahead <= 0)
                        {
                            var ui = UnityEngine.Object.FindObjectOfType<KSP.UI.UIWarpToNextMorning>();
                            if (ui == null) return "no warp-to-morning button here";
                            ui.WarpToMorning();
                            return "warp to morning pressed";
                        }
                        TimeWarp.fetch.WarpTo(Planetarium.GetUniversalTime() + ahead, 8, 1);
                        return "warping " + arg + " s ahead";
                    }
                case "cancelwarpto":
                    return "cancel " + TimeWarp.fetch.CancelAutoWarp(0);
                case "latedecouples":
                    VesselDecoupleSys.VesselDecoupleSystem.TestLateSeconds = double.Parse(arg, CultureInfo.InvariantCulture);
                    return "replaying decouples " + arg + " s late";
                case "stopwarp":
                    TimeWarp.SetRate(0, false);
                    return "requested stop";
                case "quicksave":
                    QuickSaveLoad.QuickSave();
                    return "quicksave (F5)";
                case "namedsave":
                    Coop.CoopSaveSystem.Singleton.NamedSave();
                    return "named save";
                case "quickload":
                    Coop.CoopSaveSystem.Singleton.Quickload();
                    return "quickload requested";
                case "revert":
                    FlightDriver.RevertToLaunch();
                    return "revert to launch requested";
                case "flex":
                    {
                        // flex [vesselId]: how far the parts are from the vessel's as-built layout (what a drawn vessel
                        // is forced into), measured from the root part.
                        var v = string.IsNullOrEmpty(arg) ? FlightGlobals.ActiveVessel : FlightGlobals.FindVessel(new Guid(arg));
                        if (v == null || !v.loaded || v.rootPart == null) return "vessel not loaded";
                        var root = v.rootPart;
                        var rootRot = root.partTransform.rotation;
                        var rootOrgRotInv = Quaternion.Inverse(root.orgRot);
                        double maxMove = 0, maxTurn = 0;
                        string worst = "";
                        foreach (var p in v.parts)
                        {
                            var built = root.partTransform.position + rootRot * (rootOrgRotInv * (p.orgPos - root.orgPos));
                            var builtRot = rootRot * (rootOrgRotInv * p.orgRot);
                            var move = (p.partTransform.position - built).magnitude;
                            var turn = Quaternion.Angle(p.partTransform.rotation, builtRot);
                            if (move > maxMove) { maxMove = move; worst = p.partInfo.title; }
                            if (turn > maxTurn) maxTurn = turn;
                        }
                        var up = (v.CoMD - v.mainBody.position).normalized;
                        Part low = null; var lowH = double.MaxValue;
                        foreach (var p in v.parts)
                        {
                            var h = Vector3d.Dot((Vector3d)p.partTransform.position - v.mainBody.position, up);
                            if (h < lowH) { lowH = h; low = p; }
                        }
                        var lowBuilt = root.partTransform.position + rootRot * (rootOrgRotInv * (low.orgPos - root.orgPos));
                        var lowUp = Vector3d.Dot((Vector3d)(low.partTransform.position - lowBuilt), up);
                        var contacts = v.parts.Count(p => p.GroundContact);
                        return $"{v.vesselName} parts={v.parts.Count} packed={v.packed} sit={v.situation} maxMove={maxMove:F3} m ({worst}) maxTurn={maxTurn:F2} deg " +
                               $"lowest={low.partInfo.title} {lowUp * 100:F2} cm above its as-built place; parts touching ground={contacts}";
                    }
                case "watch":
                    _watchVessel = vessel;
                    _watchBase = null;
                    _watchSteps = arg.Length > 0 ? int.Parse(arg, CultureInfo.InvariantCulture) : 100;
                    return $"watching {vessel.vesselName} for {_watchSteps} physics steps";
                case "ground":
                    {
                        // ground [vesselId]: the vessel's lowest collider point, the surface below it (which collider, how
                        // high above sea level) and the gap, plus the launch pad's level.
                        var v = string.IsNullOrEmpty(arg) ? FlightGlobals.ActiveVessel : FlightGlobals.FindVessel(new Guid(arg));
                        if (v == null || !v.loaded) return "vessel not loaded";
                        var body = v.mainBody;
                        var up = (Vector3)(v.CoMD - body.position).normalized;
                        double lowAlt = double.MaxValue; Vector3 lowPoint = Vector3.zero; string lowName = "";
                        foreach (var p in v.parts)
                        foreach (var c in p.GetComponentsInChildren<Collider>())
                        {
                            if (!c.enabled || c.isTrigger || !c.gameObject.activeInHierarchy) continue;
                            var q = c is MeshCollider mc && !mc.convex ? c.bounds.center - up * c.bounds.extents.magnitude : c.ClosestPoint(c.bounds.center - up * 100f);
                            var alt = ((Vector3d)q - body.position).magnitude - body.Radius;
                            if (alt < lowAlt) { lowAlt = alt; lowPoint = q; lowName = $"{p.partInfo.title}/{c.name}"; }
                        }
                        var hits = Physics.RaycastAll(lowPoint + up * 2f, -up, 20f, ~0, QueryTriggerInteraction.Ignore)
                            .Where(h => FlightGlobals.GetPartUpwardsCached(h.collider.gameObject)?.vessel != v)
                            .OrderBy(h => h.distance).ToArray();
                        var ground = hits.Length == 0 ? "nothing below" :
                            $"{hits[0].collider.name} ({hits[0].collider.transform.root.name}, layer {hits[0].collider.gameObject.layer}) at " +
                            $"{(((Vector3d)hits[0].point - body.position).magnitude - body.Radius):F3} m";
                        var gap = hits.Length == 0 ? double.NaN : lowAlt - (((Vector3d)hits[0].point - body.position).magnitude - body.Radius);
                        var pad = ScenarioUpgradeableFacilities.GetFacilityLevel("SpaceCenter/LaunchPad");
                        return $"{v.vesselName} packed={v.packed} lowest {lowName} at {lowAlt:F3} m; below: {ground}; gap {gap * 100:F1} cm; " +
                               $"pad level {pad:F2}; contacts={v.parts.Count(p => p.GroundContact)}";
                    }
                case "contracts":
                    {
                        var cs = Contracts.ContractSystem.Instance;
                        if (cs == null) return $"no contract system (loaded={Contracts.ContractSystem.loaded})";
                        return $"loaded={Contracts.ContractSystem.loaded} contracts={cs.Contracts.Count} finished={cs.ContractsFinished.Count} " +
                               $"active={cs.Contracts.Count(c => c.ContractState == Contracts.Contract.State.Active)}";
                    }
                case "map":
                    if (arg == "off") MapView.ExitMapView(); else MapView.EnterMapView();
                    return "map " + (arg == "off" ? "off" : "on");
                case "node":
                    {
                        // node add <seconds ahead> <prograde m/s> | node clear  (active vessel)
                        // node list [vesselId]: the maneuver nodes KSP holds for that vessel (default: active)
                        var a = arg.Split(' ');
                        var v = FlightGlobals.ActiveVessel;
                        if (a[0] == "list" && a.Length > 1) v = FlightGlobals.FindVessel(new Guid(a[1]));
                        var solver = v?.patchedConicSolver;
                        var stored = v?.flightPlanNode?.GetNodes("MANEUVER").Length ?? -1;
                        if (solver == null) return v == null ? "no vessel" : $"{v.vesselName} active={v == FlightGlobals.ActiveVessel} no solver, stored plan={stored} node(s)";
                        if (a[0] == "add")
                        {
                            var node = solver.AddManeuverNode(Planetarium.GetUniversalTime() + double.Parse(a[1], CultureInfo.InvariantCulture));
                            node.DeltaV = new Vector3d(0, 0, double.Parse(a[2], CultureInfo.InvariantCulture));
                            solver.UpdateFlightPlan();
                        }
                        else if (a[0] == "clear")
                        {
                            for (var i = solver.maneuverNodes.Count - 1; i >= 0; i--) solver.RemoveManeuverNode(solver.maneuverNodes[i]);
                        }
                        var gizmos = 0;
                        foreach (var n in solver.maneuverNodes) if (n.attachedGizmo != null || n.scaledSpaceTarget != null) gizmos++;
                        return $"{v.vesselName} active={v == FlightGlobals.ActiveVessel} nodes={solver.maneuverNodes.Count} withMapObjects={gizmos} stored={stored} " +
                               string.Join(" ", solver.maneuverNodes.Select(n => $"[T{n.UT - Planetarium.GetUniversalTime():F0} {n.DeltaV.magnitude:F1}]"));
                    }
                case "shot":
                    {
                        var file = Path.Combine(MainSystem.KspPath, "GameData", "LunaMultiplayer", "Data", string.IsNullOrEmpty(arg) ? "coop-shot.png" : arg);
                        ScreenCapture.CaptureScreenshot(file);
                        return "screenshot " + file;
                    }
                case "options":
                    // Open or close LMP's Options window (for screenshots).
                    Windows.Options.OptionsWindow.Singleton.Display = arg != "off";
                    Windows.Options.OptionsWindow._showGeneralSettings = arg == "general";
                    Windows.Options.OptionsWindow._scrollPos = new Vector2(0, arg == "general" ? 10000 : 0);
                    return "options " + (arg != "off" ? "open" : "closed");
                case "reverteditor":
                    FlightDriver.RevertToPrelaunch(arg == "SPH" ? EditorFacility.SPH : EditorFacility.VAB);
                    return "revert to editor requested";
                case "vote":
                    {
                        var id = Coop.CoopSaveSystem.PendingVoteSaveId;
                        if (id == null) return "no vote pending";
                        Coop.CoopSaveSystem.Singleton.Vote(id, arg != "no");
                        return "voted " + (arg != "no" ? "yes" : "no");
                    }
                case "join":
                    {
                        // What the co-op window's Join button does: hop onto the ship a player flies.
                        var l = LockSystem.LockQuery.GetAllControlLocks(arg).FirstOrDefault();
                        if (l == null) return arg + " flies nothing";
                        Windows.Coop.CoopWindow.Join(l.VesselId);
                        return "joining " + arg;
                    }
                case "where":
                    {
                        // where <id>: this game's own idea of a vessel, in any scene: the live vessel and the saved state.
                        var w = FlightGlobals.Vessels.Find(v => v != null && v.id.ToString().StartsWith(arg));
                        var proto = HighLogic.CurrentGame?.flightState?.protoVessels?.Find(p => p != null && p.vesselID.ToString().StartsWith(arg));
                        var live = w == null ? "no vessel" : $"vessel sit={w.situation} alt={w.altitude.ToString("F0", CultureInfo.InvariantCulture)} sma={w.orbit?.semiMajorAxis.ToString("F0", CultureInfo.InvariantCulture)} loaded={w.loaded}";
                        var saved = proto == null ? "no saved state" : $"saved sit={proto.situation} sma={proto.orbitSnapShot?.semiMajorAxis.ToString("F0", CultureInfo.InvariantCulture)}";
                        return live + " | " + saved;
                    }
                case "switch":
                    {
                        var target = FlightGlobals.Vessels.Find(v => v.vesselName.IndexOf(arg, StringComparison.OrdinalIgnoreCase) >= 0 || v.id.ToString().StartsWith(arg));
                        if (target == null) return "no vessel matching " + arg;
                        if (HighLogic.LoadedSceneIsFlight)
                        {
                            VesselSwitcherSystem.Singleton.SwitchToVessel(target);
                            return "switching to " + target.vesselName;
                        }
                        // From KSC / tracking station / editor: as the window's Join does.
                        Windows.Coop.CoopWindow.Join(target.id);
                        return "flying to " + target.vesselName;
                    }
                case "track":
                    {
                        var seconds = arg.Length > 0 ? float.Parse(arg, CultureInfo.InvariantCulture) : 20f;
                        _trackWriter?.Close();
                        _trackWriter = new StreamWriter(Path.Combine(DataDir, "coop-track.csv"), false);
                        _trackWriter.WriteLine(TrackHeader);
                        _trackUntil = Time.realtimeSinceStartup + seconds;
                        _lastTrackUt = 0;
                        return $"tracking for {seconds}s";
                    }
                case "quit":
                    Application.Quit();
                    return "quitting";
                default:
                    return CoopDevCommands.TryExecute(verb, arg, out var result) ? result : "unknown command";
            }
        }

        private static string BuildStatus()
        {
            var sb = new StringBuilder();
            var inv = CultureInfo.InvariantCulture;
            sb.AppendLine($"realtime={Time.realtimeSinceStartup.ToString("F2", inv)}");
            sb.AppendLine($"clock={DateTime.UtcNow:HH:mm:ss.fff}");
            sb.AppendLine($"scene={HighLogic.LoadedScene}");
            sb.AppendLine($"network={MainSystem.NetworkState}");
            sb.AppendLine($"uplink={Coop.CoopLinkWatch.State} mtu={Coop.CoopLinkWatch.Mtu}");
            sb.AppendLine($"fps={(1f / Time.smoothDeltaTime).ToString("F0", inv)}");
            if (HighLogic.LoadedSceneIsGame || HighLogic.LoadedScene == GameScenes.TRACKSTATION)
            {
                sb.AppendLine($"ut={Planetarium.GetUniversalTime().ToString("F3", inv)}");
                if (TimeWarp.fetch != null)
                    sb.AppendLine($"warp=index:{TimeWarp.CurrentRateIndex} mode:{TimeWarp.WarpMode} rate:{TimeWarp.CurrentRate.ToString("F1", inv)}");
                if (MainSystem.NetworkState >= ClientState.Running)
                {
                    sb.AppendLine($"shared={WarpSystem.Singleton.Shared.StatusText}");
                    sb.AppendLine($"sharedTarget={WarpSystem.Singleton.CurrentSubspaceTime.ToString("F3", inv)} subspace={WarpSystem.Singleton.CurrentSubspace}");
                    sb.AppendLine($"limits=rails:{WarpSystem.Singleton.Shared.LocalMaxRails} physics:{WarpSystem.Singleton.Shared.LocalMaxPhysics} reason:{WarpSystem.Singleton.Shared.LocalLimitReason}");
                    sb.AppendLine($"spectating={VesselCommon.IsSpectating}");
                    sb.AppendLine($"editor={(HighLogic.LoadedScene == GameScenes.EDITOR ? EditorLogic.fetch?.ship?.shipName ?? "-" : "-")} saves={Coop.CoopSaveSystem.Saves.Count} vote={Coop.CoopSaveSystem.PendingVoteSaveId ?? "-"} reload={Coop.CoopSaveSystem.ReloadStatus ?? "-"} " +
                                  string.Join(" ", Coop.CoopSaveSystem.Saves.Take(6).Select(e => $"[{(LmpCommon.Message.Data.Vessel.CoopSaveKind)e.Kind}:{e.Name}:{e.Player}:{e.VesselId.ToString().Substring(0, 8)}]")));
                    sb.AppendLine($"window=shown:{Windows.Coop.CoopWindow.Singleton.Display} role:{Windows.Coop.CoopWindow.CurrentRole} banner:{Windows.Coop.CoopWindow.BannerText} sections:{Windows.Coop.CoopWindow.DrawnSections} lmp:{Windows.Status.StatusWindow.Singleton.Display}");
                }
            }

            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null)
            {
                var v = FlightGlobals.ActiveVessel;
                var owner = MainSystem.NetworkState >= ClientState.Running ? LockSystem.LockQuery.GetControlLockOwner(v.id) : "";
                sb.AppendLine($"active={v.vesselName} id={v.id} sit={v.situation} alt={v.altitude.ToString("F1", inv)} srfSpeed={v.srfSpeed.ToString("F2", inv)} throttle={v.ctrlState.mainThrottle.ToString("F2", inv)} stage={v.currentStage} controlOwner={owner}");
                sb.AppendLine($"physics rbVel={v.rb_velocityD.magnitude.ToString("F2", inv)} kraken={Krakensbane.GetFrameVelocity().magnitude.ToString("F2", inv)} obtSpeed={v.obt_speed.ToString("F2", inv)} invRot={v.mainBody.inverseRotation} orbitMode={v.orbitDriver?.updateMode} rootRb={(v.rootPart != null && v.rootPart.rb != null ? v.rootPart.rb.velocity.magnitude.ToString("F2", inv) : "-")} kinematic={(v.rootPart != null && v.rootPart.rb != null && v.rootPart.rb.isKinematic)}");
                sb.AppendLine($"inputThrottle={FlightInputHandler.state.mainThrottle.ToString("F2", inv)} sas={v.ActionGroups[KSPActionGroup.SAS]} rcs={v.ActionGroups[KSPActionGroup.RCS]}");
            }

            if (HighLogic.LoadedSceneIsFlight)
            {
                foreach (var v in FlightGlobals.VesselsLoaded)
                {
                    if (v == null || v.mainBody == null) continue;
                    var flames = 0;
                    foreach (var p in v.parts)
                        foreach (var e in p.FindModulesImplementing<ModuleEngines>())
                            if (e.EngineIgnited && e.finalThrust > 0) flames++;
                    sb.AppendLine($"vessel id={v.id} name={v.vesselName} packed={v.packed} lat={v.latitude.ToString("F6", inv)} lon={v.longitude.ToString("F6", inv)} alt={v.altitude.ToString("F2", inv)} srfVel={v.srf_velocity.magnitude.ToString("F2", inv)} thrustingEngines={flames} parts={v.parts.Count}");
                }
                // Vessels close by that are not loaded (should normally be none).
                var active = FlightGlobals.ActiveVessel;
                if (active != null)
                {
                    foreach (var v in FlightGlobals.Vessels)
                    {
                        if (v == null || v.loaded || v.mainBody != active.mainBody) continue;
                        var dist = Vector3d.Distance(v.GetWorldPos3D(), active.GetWorldPos3D());
                        if (dist < 3000)
                            sb.AppendLine($"near-unloaded id={v.id} name={v.vesselName} dist={dist.ToString("F0", inv)} sit={v.situation} type={v.vesselType} lat={v.latitude.ToString("F6", inv)} lon={v.longitude.ToString("F6", inv)} alt={v.altitude.ToString("F1", inv)}");
                    }
                }
            }

            lock (Extra)
            {
                foreach (var kv in Extra)
                    sb.AppendLine($"{kv.Key}={kv.Value}");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Like KSP's "launch site not clear" recovery: removes the vessels nobody controls from a launch site,
        /// and their crew goes home (Available), not Missing.
        /// </summary>
        internal static void RecoverLeftovers(string site)
        {
            foreach (var left in Coop.CoopLaunchSite.VesselsAt(site))
            {
                // Locks of our own are left over too: launching, this player is at the Space Center or in the editor.
                if (!string.IsNullOrEmpty(left.Owner) && left.Owner != SettingsSys.SettingsSystem.CurrentSettings.PlayerName)
                {
                    Log($"launch: {left.Name} stays on the site, {left.Owner} has it");
                    continue;
                }
                Log($"launch: recovering leftover {left.Name}");
                var leftover = FlightGlobals.FindVessel(left.Id);
                var crew = leftover != null ? (leftover.loaded ? leftover.GetVesselCrew() : leftover.protoVessel.GetVesselCrew()) : new List<ProtoCrewMember>();
                foreach (var k in crew)
                {
                    k.rosterStatus = ProtoCrewMember.RosterStatus.Available;
                    KerbalSys.KerbalSystem.Singleton.MessageSender.SendKerbal(k);
                }
                VesselRemoveSystem.Singleton.MessageSender.SendVesselRemove(left.Id, true, "launch site clear");
                VesselRemoveSystem.Singleton.KillVessel(left.Id, true, "launch site clear");
            }
        }
    }

    /// <summary>Hook for later co-op systems to add harness commands without touching the switch above.</summary>
    public static class CoopDevCommands
    {
        public delegate bool Handler(string verb, string arg, out string result);
        public static event Handler Handlers;

        public static bool TryExecute(string verb, string arg, out string result)
        {
            result = null;
            if (Handlers == null) return false;
            foreach (Handler h in Handlers.GetInvocationList())
                if (h(verb, arg, out result)) return true;
            return false;
        }
    }
}
