using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// LunaCoop: one game simulates two vessels while they touch.
    ///
    /// Each game simulates the vessels its player flies and draws the others from the stream. A contact between a
    /// vessel this game simulates and one it draws cannot be simulated both ways: the drawn one is put back where the
    /// stream says every physics step. <see cref="ContactRule"/> lets the lighter vessel's game simulate such a contact
    /// one way (the lighter vessel bumps into the heavier one as into a wall), and the heavier vessel never feels it.
    /// For a passing bump that is close enough; for lasting contact it is not: a kerbal hanging on a ship's ladder or
    /// standing on it weighs on the ship in a single game, and in co-op the ship, simulated in the other game, swayed
    /// as if the kerbal had vanished.
    ///
    /// So while they touch, the lighter vessel's game also simulates the heavier one: it takes the heavier vessel's
    /// simulation (its update lock), and the heavier vessel's pilot keeps the controls, whose inputs travel to that
    /// game over the co-op cockpit stream. Once they have been apart for <see cref="LetGoAfter"/>, the simulation goes
    /// back to the pilot's game. A vessel whose pilot's inputs cannot be forwarded (an EVA kerbal: KSP reads a kerbal's
    /// controls in its own module, not through the vessel's flight controls) is never taken; its contacts stay one way.
    /// </summary>
    public static class HoldRule
    {
        /// <summary>How long two vessels must have been apart before the simulation goes back to the pilot's game.</summary>
        public const double LetGoAfter = 1.0;

        /// <summary>How close (metres between the two vessels' collider boxes) a vessel is taken: before they touch.</summary>
        public const float TakeWithin = 0.5f;

        /// <summary>How close a held vessel counts as still touching (wider than <see cref="TakeWithin"/>, so it is not switched at the edge).</summary>
        public const float KeepWithin = 1.5f;

        /// <summary>
        /// Whether the game that simulates <paramref name="localId"/> should also simulate <paramref name="otherId"/>
        /// while they touch: the other vessel is the heavier one of the pair (the same order <see cref="ContactRule"/>
        /// uses, so the game holding a vessel is the one already simulating the contact) and its controls can be
        /// forwarded.
        /// </summary>
        public static bool ShouldHold(bool otherIsEva, double otherMass, Guid otherId, double localMass, Guid localId) =>
            !otherIsEva && !ContactRule.DrawnYields(otherMass, otherId, localMass, localId);
    }

    /// <summary>Whether this game holds one vessel: taken on the first touch, let go after <see cref="HoldRule.LetGoAfter"/> apart.</summary>
    public sealed class HoldTracker
    {
        private double _apartSince = double.NaN;

        /// <param name="held">Already held (this game simulates the vessel for its pilot): let go once apart.</param>
        public HoldTracker(bool held = false)
        {
            Held = held;
        }

        public bool Held { get; private set; }

        /// <summary>One physics step: +1 when the vessel is to be taken, -1 when it is to be let go, else 0.</summary>
        public int Step(bool touching, double now)
        {
            if (touching)
            {
                _apartSince = double.NaN;
                if (Held) return 0;
                Held = true;
                return 1;
            }
            if (!Held) return 0;
            if (double.IsNaN(_apartSince)) _apartSince = now;
            if (now - _apartSince < HoldRule.LetGoAfter) return 0;
            Held = false;
            _apartSince = double.NaN;
            return -1;
        }
    }
}
