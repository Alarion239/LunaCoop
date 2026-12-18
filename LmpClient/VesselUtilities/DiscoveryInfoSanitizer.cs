using System;
using System.Globalization;

namespace LmpClient.VesselUtilities
{
    /// <summary>
    /// Keeps stock KSP's <c>DiscoveryInfo.Load</c> from throwing on a vessel's <c>DISCOVERY</c> values, which would
    /// leave <c>ProtoVessel.Load</c> half done and the vessel dead on this client every time the server resends it.
    ///
    /// <c>DiscoveryInfo.Load</c> reads <c>lastObservedTime</c> / <c>lifetime</c> / <c>refTime</c> with
    /// <see cref="double.Parse(string)"/>, which throws exactly when <see cref="double.TryParse(string, NumberStyles, IFormatProvider, out double)"/>
    /// with <see cref="NumberStyles.Float"/> | <see cref="NumberStyles.AllowThousands"/> in the current culture fails.
    /// A value is rewritten only then (an empty value has been seen from a peer), so every rewrite logged is a value
    /// that would really have broken the load. "Infinity", which KSP writes for a vessel that never stops being
    /// tracked, is read fine: KSP sets its main thread to English and LMP's tasks inherit it (checked in the game with
    /// the harness's "discoveryload", on the main thread and in an LMP task).
    ///
    /// Two points where values are checked: the received node before <c>new ProtoVessel(...)</c>
    /// (<see cref="VesselSerializer.CreateSafeProtoVesselFromConfigNode"/>), and <c>protoVessel.discoveryInfo</c>
    /// right before <c>vesselProto.Load(...)</c> (<see cref="VesselLoader"/>), where missing keys are also added.
    /// </summary>
    public static class DiscoveryInfoSanitizer
    {
        // Written in place of a value this game cannot read: 1e20 s (~3e12 Kerbin years) means "never expires" for
        // lifetime/refTime, and its invariant "R" form (1E+20) is read by every culture.
        public const double FiniteSentinelSeconds = 1e20;

        // Default `state` we write when DISCOVERY/state is missing. -1 (all bits set) is
        // the value stock KSP uses for "fully discovered / owned" vessels (the vast
        // majority of what flies in LMP -- stations, ships, probes, relays, EVAs, flags --
        // none of which the player needs to "discover" the way they discover an asteroid).
        // We preserve any pre-existing `state` value untouched; this default is only used
        // when the key is entirely absent, which is the case the synthesized-default code
        // path on the originating peer ends up producing.
        private const string DefaultStateValue = "-1";

        // Default `size` we write when DISCOVERY/size is missing. UntrackedObjectClass.A
        // (==0) is a safe Enum.Parse target on every KSP version we run against; the value
        // is meaningless for non-asteroid vessels (which is what we're defending here) and
        // is preserved untouched when the originating data already has it.
        private const string DefaultSizeValue = "0";

        /// <summary>
        /// Sanitises the <c>DISCOVERY</c> sub-node of <paramref name="vesselNode"/> in place.
        /// No-ops cleanly when the node is missing or has no offending values, so it is
        /// safe to call unconditionally on every wire-side vessel <see cref="ConfigNode"/>.
        /// </summary>
        /// <param name="vesselNode">Top-level vessel <see cref="ConfigNode"/> (the same node
        /// that gets handed to <c>new ProtoVessel(node, game)</c>).</param>
        /// <param name="vesselId">Used only for diagnostic log lines.</param>
        /// <param name="origin">Short tag distinguishing which ingress point invoked the
        /// sanitiser, so a single log line tells you whether the bad values arrived over
        /// the wire or were synthesised by stock KSP after construction.</param>
        /// <returns>Number of values rewritten (0 when nothing needed fixing).</returns>
        public static int SanitizeVesselNode(ConfigNode vesselNode, Guid vesselId, string origin, bool quiet = false)
        {
            return SanitizeDiscoveryNode(vesselNode?.GetNode("DISCOVERY"), vesselId, origin, quiet);
        }

        /// <summary>
        /// Sanitises a <c>DISCOVERY</c> <see cref="ConfigNode"/> directly. Used by the
        /// pre-Load pass in <see cref="VesselLoader"/> as part of
        /// <see cref="EnsureSafeDiscoveryInfo"/>, and also exposed for any future caller
        /// that already holds the inner node and just wants the sanitisation step.
        /// </summary>
        public static int SanitizeDiscoveryNode(ConfigNode discoveryNode, Guid vesselId, string origin, bool quiet = false)
        {
            if (discoveryNode == null) return 0;

            var rewrites = 0;
            rewrites += RewriteUnreadableDouble(discoveryNode, "lifetime", vesselId, origin, quiet);
            rewrites += RewriteUnreadableDouble(discoveryNode, "refTime", vesselId, origin, quiet);
            rewrites += RewriteUnreadableDouble(discoveryNode, "lastObservedTime", vesselId, origin, quiet);

            if (rewrites > 0 && !quiet)
            {
                LunaLog.Log($"[LMP]: Sanitised {rewrites} unreadable DiscoveryInfo value(s) " +
                            $"on vessel {vesselId} ({origin}) to keep ProtoVessel.Load from " +
                            $"throwing FormatException in DiscoveryInfo.Load.");
            }
            return rewrites;
        }

        /// <summary>
        /// Pass over <see cref="ProtoVessel.discoveryInfo"/> right before <c>vesselProto.Load(...)</c>: makes it a
        /// node whose <c>state</c> / <c>lastObservedTime</c> / <c>lifetime</c> / <c>refTime</c> / <c>size</c> are all
        /// present, and whose three doubles <c>DiscoveryInfo.Load</c> can read. Values already there and readable are
        /// kept as they are; missing keys are added, unreadable doubles replaced.
        /// </summary>
        /// <returns>True if any field was added or rewritten; false if the proto already
        /// satisfied the post-condition. Used purely so the caller can decide whether to
        /// emit a single summary log line.</returns>
        public static bool EnsureSafeDiscoveryInfo(ProtoVessel vesselProto)
        {
            if (vesselProto == null) return false;

            var changed = false;
            if (vesselProto.discoveryInfo == null)
            {
                vesselProto.discoveryInfo = new ConfigNode("DISCOVERY");
                changed = true;
            }

            var node = vesselProto.discoveryInfo;
            var vesselId = vesselProto.vesselID;
            var sentinel = FiniteSentinelSeconds.ToString("R", CultureInfo.InvariantCulture);

            //The three doubles must be present and readable by DiscoveryInfo.Load's Double.Parse. An empty value
            //has been seen from a peer (`lifetime = `): HasValue is true for it, so AddIfMissing alone would leave
            //it and Double.Parse("") would throw.
            if (EnsureFiniteDouble(node, "lifetime", sentinel, vesselId)) changed = true;
            if (EnsureFiniteDouble(node, "refTime", sentinel, vesselId)) changed = true;
            if (EnsureFiniteDouble(node, "lastObservedTime", "0", vesselId)) changed = true;

            //state and size are ints in stock KSP; they only need to be present.
            if (AddIfMissing(node, "state", DefaultStateValue)) changed = true;
            if (AddIfMissing(node, "size", DefaultSizeValue)) changed = true;

            if (changed)
            {
                LunaLog.Log($"[LMP]: Vessel {vesselId} pre-Load DiscoveryInfo normalised " +
                            $"(state={node.GetValue("state")}, " +
                            $"lifetime={node.GetValue("lifetime")}, " +
                            $"refTime={node.GetValue("refTime")}, " +
                            $"lastObservedTime={node.GetValue("lastObservedTime")}, " +
                            $"size={node.GetValue("size")}). " +
                            "Unreadable values would make DiscoveryInfo.Load throw.");
            }
            return changed;
        }

        /// <summary>
        /// Ensures <paramref name="node"/>[<paramref name="key"/>] holds a value DiscoveryInfo.Load can read: a
        /// missing, empty or unreadable value becomes <paramref name="replacement"/> (negated for a value written
        /// with a minus sign). Returns true when a write occurred.
        /// </summary>
        private static bool EnsureFiniteDouble(ConfigNode node, string key, string replacement, Guid vesselId)
        {
            var raw = node.GetValue(key);
            string reason;
            if (raw == null)
            {
                reason = "missing";
            }
            else if (string.IsNullOrWhiteSpace(raw))
            {
                reason = $"empty('{raw}')";
            }
            else if (!Readable(raw))
            {
                reason = $"unreadable('{raw}')";
                if (raw.Trim().StartsWith("-")) replacement = "-" + replacement;
            }
            else
            {
                return false;
            }

            if (raw == null) node.AddValue(key, replacement);
            else node.SetValue(key, replacement);

            LunaLog.Log($"[LMP]: Vessel {vesselId} (pre-Load) DISCOVERY/{key} {reason}; " +
                        $"setting to '{replacement}' to survive DiscoveryInfo.Load.");
            return true;
        }

        /// <summary>
        /// Adds <paramref name="key"/>=<paramref name="value"/> to <paramref name="node"/>
        /// only if <paramref name="key"/> is not already present. Returns true when the
        /// add happened, false when the key was already there.
        /// </summary>
        private static bool AddIfMissing(ConfigNode node, string key, string value)
        {
            if (node.HasValue(key)) return false;
            node.AddValue(key, value);
            return true;
        }

        /// <summary>
        /// If <paramref name="node"/>[<paramref name="key"/>] holds a value this game cannot read, replaces it with
        /// the sentinel (negated for a value written with a minus sign) and returns 1; 0 for missing or readable values.
        /// </summary>
        private static int RewriteUnreadableDouble(ConfigNode node, string key, Guid vesselId, string origin, bool quiet)
        {
            var raw = node.GetValue(key);
            if (string.IsNullOrEmpty(raw)) return 0;

            if (Readable(raw)) return 0;
            var negative = raw.Trim().StartsWith("-");

            var replacement = (negative ? -FiniteSentinelSeconds : FiniteSentinelSeconds)
                .ToString("R", CultureInfo.InvariantCulture);
            node.SetValue(key, replacement);
            if (!quiet)
                LunaLog.Log($"[LMP]: Vessel {vesselId} ({origin}) DISCOVERY/{key}='{raw}' is " +
                        $"not readable here; rewriting to '{replacement}' to survive DiscoveryInfo.Load.");
            return 1;
        }

        /// <summary>Whether stock KSP's <see cref="double.Parse(string)"/> reads this value on this thread.</summary>
        private static bool Readable(string value) =>
            !string.IsNullOrWhiteSpace(value) &&
            double.TryParse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out _);
    }
}
