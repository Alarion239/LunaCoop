using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// LunaCoop: how much higher this game's ground is than the other game's, under the same planet-fixed point.
    /// <para>
    /// KSP places a planet's ground (the pad, the buildings, the terrain) from single-precision numbers some 600 km in
    /// size, so each game's ground sits a few centimetres off the exact planet frame, differently in every game and
    /// every scene load. Measured on the rig: the two games' launch pads 4.6 cm apart in height. A ship standing on
    /// the pad in the pilot's game, drawn at the same planet-fixed position, floated that far above the other game's
    /// pad (or sank into it); when that game took the controls, the ship dropped onto its own pad and bounced.
    /// The pilot reports how high its ground is under the ship; the drawing game measures its own ground under the
    /// same point and draws the ship that much higher or lower, so it stands on this game's ground the way it stands
    /// on the pilot's.
    /// </para>
    /// Heights are distances from the planet's centre (metres), NaN where no ground was found in reach.
    /// </summary>
    public static class GroundMatch
    {
        /// <summary>How far below a ship its ground is looked for (metres).</summary>
        public const float Reach = 200f;

        /// <summary>
        /// The two games' grounds differ by float rounding: centimetres. A bigger difference means the two
        /// measurements hit different things (the pad's edge in one game, the terrain beside it in the other) and say
        /// nothing about rounding.
        /// </summary>
        public const double MaxMismatch = 0.5;

        /// <summary>
        /// How much higher this game's ground is than the pilot's (metres) when both were found and differ by
        /// rounding only; otherwise false.
        /// </summary>
        public static bool TryOffset(double pilotGround, double ourGround, out double offset)
        {
            offset = 0;
            if (double.IsNaN(pilotGround) || double.IsNaN(ourGround) || double.IsInfinity(pilotGround) || double.IsInfinity(ourGround))
                return false;
            var d = ourGround - pilotGround;
            if (Math.Abs(d) > MaxMismatch) return false;
            offset = d;
            return true;
        }

        /// <summary>A body-fixed position moved <paramref name="offset"/> metres away from the planet's centre.</summary>
        public static Vec3d Raise(Vec3d pos, double offset)
        {
            var r = pos.Length;
            return offset == 0 || r < 1e-6 ? pos : pos * ((r + offset) / r);
        }
    }
}
