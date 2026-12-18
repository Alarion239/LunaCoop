using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// LunaCoop: which of two games simulates a contact between a vessel each of them flies. The lighter vessel
    /// yields: in the game that flies the heavier one, the lighter one (drawn from the stream there) passes through.
    /// </summary>
    public static class ContactRule
    {
        /// <summary>
        /// Whether a game that draws vessel <paramref name="drawnId"/> from the stream and simulates vessel
        /// <paramref name="localId"/> leaves their contact to the other game. For any pair exactly one of the two
        /// games does (ties go by id, which both games see the same).
        /// </summary>
        public static bool DrawnYields(double drawnMass, Guid drawnId, double localMass, Guid localId) =>
            drawnMass < localMass || (drawnMass == localMass && drawnId.CompareTo(localId) < 0);
    }
}
