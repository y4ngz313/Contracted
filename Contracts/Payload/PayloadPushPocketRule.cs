namespace Y4NGZCompany.Contracts.Payload
{
    /// <summary>
    /// When a cart grab puts the pusher's held item in a pocket, what the pocket refuses while it is
    /// open and what the release does with it.
    /// Unity-free, so PayloadPushPocketChecks runs the rows headlessly; the cart reads the vanilla
    /// inventory into it.
    /// </summary>
    internal static class PayloadPushPocketRule
    {
        /// <summary>No pocket: the item stays in hand, hidden for the push.</summary>
        internal const int NoSlot = -1;

        internal enum Outcome
        {
            /// <summary>Forget the pocket and leave the inventory as it is.</summary>
            Drop,
            /// <summary>Keep the pocket and ask again next frame: vanilla does not switch slots for busy hands.</summary>
            Wait,
            /// <summary>Switch back to the pocketed item.</summary>
            Restore,
        }

        /// <summary>
        /// The empty slot the grab switches to, or <see cref="NoSlot"/> when nothing new is pocketed:
        /// a pocket is still open (a release waiting for free hands, which this push takes over), the
        /// inventory is full (<paramref name="firstEmptySlot"/> is vanilla <c>FirstEmptyItemSlot</c>,
        /// -1 when full) or the hands are busy. An item left in hand is hidden for the push.
        /// </summary>
        internal static int PocketSlot(bool pocketOpen, bool handsBusy, int heldSlot, int firstEmptySlot)
        {
            return !pocketOpen && !handsBusy && firstEmptySlot >= 0 && firstEmptySlot != heldSlot ? firstEmptySlot : NoSlot;
        }

        /// <summary>
        /// Item pickup is refused while the local player pushes and while its pocket holds a two-handed
        /// item, so no second two-handed item is picked up beside it.
        /// </summary>
        internal static bool BlocksItemGrab(bool pushing, bool pocketHoldsTwoHanded)
        {
            return pushing || pocketHoldsTwoHanded;
        }

        /// <summary>
        /// The empty pocket slot clears vanilla's two-handed check, so while the pocket holds a
        /// two-handed item the triggers vanilla refuses with two hands full stay refused: two-handed
        /// items not allowed, a special character animation, or a ladder. Getting off a ladder in use is
        /// never refused.
        /// </summary>
        internal static bool RefusesTrigger(bool pocketHoldsTwoHanded, bool twoHandedItemAllowed, bool specialCharacterAnimation, bool isLadder, bool usingLadder)
        {
            return pocketHoldsTwoHanded && !usingLadder && (!twoHandedItemAllowed || specialCharacterAnimation || isLadder);
        }

        /// <summary>The Interact press while pushing releases the cart unless a hovered trigger takes it.</summary>
        internal static bool ReleasesOnInteract(bool hoveringInteractable, bool triggerRefused)
        {
            return !hoveringInteractable || triggerRefused;
        }

        /// <summary>
        /// The release, and every frame after it while the answer is <see cref="Outcome.Wait"/>. The
        /// pocket is dropped when the pusher is dead or out of control or the item left its original
        /// slot. A one-handed item comes back only when nothing has touched the inventory: the pusher
        /// is still on the pocket slot and it is still empty. A two-handed item also comes back after a
        /// slot change, unless the pusher already holds a two-handed item. Busy hands wait.
        /// </summary>
        internal static Outcome Resolve(
            int pocketSlot,
            bool twoHanded,
            bool aliveAndControlled,
            bool handsBusy,
            int currentSlot,
            bool pocketSlotEmpty,
            bool originalSlotHoldsItem,
            bool holdingTwoHanded)
        {
            if (pocketSlot == NoSlot || !aliveAndControlled || !originalSlotHoldsItem)
                return Outcome.Drop;
            bool untouched = twoHanded ? !holdingTwoHanded : currentSlot == pocketSlot && pocketSlotEmpty;
            if (!untouched)
                return Outcome.Drop;
            return handsBusy ? Outcome.Wait : Outcome.Restore;
        }
    }
}
