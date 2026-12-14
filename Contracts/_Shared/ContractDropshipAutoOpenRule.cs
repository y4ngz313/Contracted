namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// When a landed item drop ship carrying contract cargo opens its own doors: a little before
    /// vanilla <c>ItemDropship.Update</c> sends it away. Pure, so a test can run it without the game.
    /// </summary>
    internal static class ContractDropshipAutoOpenRule
    {
        /// <summary>Vanilla sends a landed drop ship away once its <c>shipTimer</c> passes this.</summary>
        internal const float VanillaLeaveSeconds = 30f;

        /// <summary>The doors open this long before the leave.</summary>
        internal const float OpenLeadSeconds = 5f;

        /// <summary>
        /// True when the drop ship is landed, shut, not delivering a vehicle, carries contract cargo,
        /// and its timer reaches the open time this frame. Vanilla adds <paramref name="deltaTime"/> to
        /// <paramref name="shipTimer"/> after this check, so a long frame that carries the timer past the
        /// leave time still opens the doors before vanilla's leave check in the same update.
        /// </summary>
        internal static bool ShouldOpen(bool landed, bool doorsOpened, bool deliveringVehicle, bool contractCargoAboard,
            float shipTimer, float deltaTime)
        {
            return landed && !doorsOpened && !deliveringVehicle && contractCargoAboard
                && shipTimer + deltaTime >= VanillaLeaveSeconds - OpenLeadSeconds;
        }
    }
}
