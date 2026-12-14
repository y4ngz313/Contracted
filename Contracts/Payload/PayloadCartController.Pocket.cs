using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.Payload
{
    public partial class PayloadCartController
    {
        // Vanilla's utility slot index (PlayerControllerB.ItemOnlySlot).
        private const int UtilityItemSlot = 50;

        // The local player's pocket: the empty slot a grab switched to, the slot the item left, the item
        // and its player. It belongs to the player, not to one push: it outlives a release with busy
        // hands, and a push begun meanwhile takes it over. s_pocketCart is the owning cart and is set
        // exactly while a pocket is open: its push end and LateUpdate resolve the pocket, and its
        // despawn, its disable or the round reset forgets it.
        private static PayloadCartController s_pocketCart;
        private static int s_pocketSlot = PayloadPushPocketRule.NoSlot;
        private static int s_pocketItemSlot;
        private static GrabbableObject s_pocketItem;
        private static bool s_pocketItemTwoHanded;
        private static PlayerControllerB s_pocketPlayer;
        private static bool s_pocketWaitLogged;
        internal static bool AllowInternalSlotSwitch { get; private set; }
        private readonly HeldItemHider _localHeldItem = new HeldItemHider();

        /// <summary>See <see cref="PayloadPushPocketRule.BlocksItemGrab"/>.</summary>
        internal static bool BlocksItemGrab(PlayerControllerB player)
        {
            return PayloadPushPocketRule.BlocksItemGrab(IsLocalPlayerPushingPayload(player), PocketHoldsTwoHanded(player));
        }

        /// <summary>
        /// <see cref="PayloadPushPocketRule.RefusesTrigger"/> for the player whose body is
        /// <paramref name="playerBody"/>: InteractTrigger.Interact refuses such a trigger, and the push's
        /// release key treats it as no trigger.
        /// </summary>
        internal static bool RefusesTrigger(InteractTrigger trigger, Transform playerBody)
        {
            PlayerControllerB player = s_pocketPlayer;
            bool pocketHoldsTwoHanded = !ReferenceEquals(player, null) && ReferenceEquals(playerBody, player.thisPlayerBody)
                && PocketHoldsTwoHanded(player);
            return PayloadPushPocketRule.RefusesTrigger(
                pocketHoldsTwoHanded, trigger.twoHandedItemAllowed, trigger.specialCharacterAnimation, trigger.isLadder, trigger.usingLadder);
        }

        private static bool PocketHoldsTwoHanded(PlayerControllerB player)
        {
            return !ReferenceEquals(s_pocketCart, null) && s_pocketItemTwoHanded
                && !ReferenceEquals(player, null) && ReferenceEquals(player, s_pocketPlayer);
        }

        /// <summary>
        /// Owner only, at the grab: puts the held item, two-handed included, in the first empty slot
        /// through vanilla's own slot switch, whose ClientRpc replays it on every other peer. A pocket
        /// still waiting for free hands is taken over instead and nothing new is pocketed; that, a full
        /// inventory or busy hands leave the item in hand, where <see cref="HeldItemHider"/> hides it.
        /// </summary>
        private void PocketHeldItem(PlayerControllerB player)
        {
            bool pocketOpen = !ReferenceEquals(s_pocketCart, null);
            if (pocketOpen)
            {
                s_pocketCart = this;
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Payload.Pocket] Waiting pocket taken over by the new push: slot {s_pocketSlot} -> {s_pocketItemSlot}.");
            }

            GrabbableObject held = player.currentlyHeldObjectServer;
            if (held == null)
                return;

            int pocketSlot = PayloadPushPocketRule.PocketSlot(pocketOpen, HandsBusy(player), player.currentItemSlot, player.FirstEmptyItemSlot());
            if (pocketSlot == PayloadPushPocketRule.NoSlot)
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Payload.Pocket] Held item '{held.name}' stays in hand, hidden: pocket open={pocketOpen}, no empty slot or busy hands (slot {player.currentItemSlot}).");
                return;
            }

            s_pocketSlot = pocketSlot;
            s_pocketItemSlot = player.currentItemSlot;
            s_pocketItem = held;
            s_pocketItemTwoHanded = held.itemProperties != null && held.itemProperties.twoHanded;
            s_pocketPlayer = player;
            s_pocketWaitLogged = false;
            s_pocketCart = this;
            SwitchItemSlot(player, pocketSlot);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Payload.Pocket] Held item '{held.name}' pocketed: slot {s_pocketItemSlot} -> {pocketSlot}, twoHanded={s_pocketItemTwoHanded}.");
        }

        /// <summary>
        /// The owning cart's push end, then its every LateUpdate while the pocket waits: applies
        /// <see cref="PayloadPushPocketRule.Resolve"/>, switching back or forgetting the pocket.
        /// </summary>
        private void ResolvePocket()
        {
            if (!ReferenceEquals(s_pocketCart, this))
                return;

            PlayerControllerB player = s_pocketPlayer;
            PayloadPushPocketRule.Outcome outcome = PayloadPushPocketRule.Outcome.Drop;
            if (player != null)
            {
                GrabbableObject held = player.currentlyHeldObjectServer;
                outcome = PayloadPushPocketRule.Resolve(
                    s_pocketSlot,
                    s_pocketItemTwoHanded,
                    !player.isPlayerDead && player.isPlayerControlled && player.IsSpawned && HUDManager.Instance != null,
                    HandsBusy(player),
                    player.currentItemSlot,
                    SlotItem(player, s_pocketSlot) == null,
                    s_pocketItem != null && SlotItem(player, s_pocketItemSlot) == s_pocketItem,
                    held != null && held.itemProperties != null && held.itemProperties.twoHanded);
            }

            if (outcome == PayloadPushPocketRule.Outcome.Wait)
            {
                if (!s_pocketWaitLogged)
                {
                    s_pocketWaitLogged = true;
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.Payload.Pocket] Pocketed item waits for free hands: slot {s_pocketSlot} -> {s_pocketItemSlot}.");
                }
                return;
            }

            int itemSlot = s_pocketItemSlot;
            bool restores = outcome == PayloadPushPocketRule.Outcome.Restore;
            ForgetPocket(restores ? "restored" : "left where it is");
            if (restores)
                SwitchItemSlot(player, itemSlot);
        }

        /// <summary>
        /// NEW-03: Before dropping pocket ownership on cart despawn, disable, or round reset, restore
        /// a waiting two-handed item back to the player's active slot if the player is still alive
        /// and holding the empty pocket slot, so a two-handed item is never left trapped pocketed.
        /// </summary>
        private void RestoreOrForgetPocket(string outcome)
        {
            if (!ReferenceEquals(s_pocketCart, this))
                return;

            PlayerControllerB player = s_pocketPlayer;
            bool shouldRestore = s_pocketItemTwoHanded
                && player != null
                && !player.isPlayerDead
                && player.isPlayerControlled
                && player.IsSpawned
                && HUDManager.Instance != null
                && player.currentItemSlot == s_pocketSlot
                && s_pocketItem != null
                && SlotItem(player, s_pocketItemSlot) == s_pocketItem;
            int itemSlot = s_pocketItemSlot;
            ForgetPocket(shouldRestore ? $"restored on teardown ({outcome})" : outcome);
            if (shouldRestore)
                SwitchItemSlot(player, itemSlot);
        }

        /// <summary>Forgets the pocket when this cart owns it, without touching the inventory.</summary>
        private void ForgetPocket(string outcome)
        {
            if (!ReferenceEquals(s_pocketCart, this))
                return;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Payload.Pocket] Pocketed item {outcome}: slot {s_pocketSlot} -> {s_pocketItemSlot}.");
            s_pocketCart = null;
            s_pocketSlot = PayloadPushPocketRule.NoSlot;
            s_pocketItem = null;
            s_pocketItemTwoHanded = false;
            s_pocketPlayer = null;
        }

        /// <summary>Round reset, after the push end: restores or forgets a pocket still waiting for free hands.</summary>
        private static void ForgetWaitingPocket()
        {
            if (!ReferenceEquals(s_pocketCart, null))
                s_pocketCart.RestoreOrForgetPocket("dropped: round reset");
        }

        // Hands vanilla does not switch slots for: a special interaction or ladder, a grab, throw or
        // item use, the terminal.
        private static bool HandsBusy(PlayerControllerB player)
        {
            return player.inSpecialInteractAnimation || player.isClimbingLadder || player.isGrabbingObjectAnimation
                || player.activatingItem || player.throwingObject || player.inTerminalMenu;
        }

        private static GrabbableObject SlotItem(PlayerControllerB player, int slot)
        {
            if (slot == UtilityItemSlot)
                return player.ItemOnlySlot;
            GrabbableObject[] slots = player.ItemSlots;
            return slots != null && slot >= 0 && slot < slots.Length ? slots[slot] : null;
        }

        /// <summary>
        /// Vanilla's exact-slot switch (<c>UseUtilitySlot_performed</c>): the owner switches locally, then
        /// <c>SwitchToSlotServerRpc</c>, whose ClientRpc switches every other peer and skips the owner.
        /// </summary>
        private static void SwitchItemSlot(PlayerControllerB player, int slot)
        {
            if (player.playerBodyAnimator != null)
                player.playerBodyAnimator.SetBool("GrabValidated", false);
            AllowInternalSlotSwitch = true;
            try
            {
                player.SwitchToItemSlot(slot);
                player.SwitchToSlotServerRpc(slot);
            }
            finally
            {
                AllowInternalSlotSwitch = false;
            }
            GrabbableObject held = player.currentlyHeldObjectServer;
            AudioSource audio = held != null && held.itemProperties != null ? held.GetComponent<AudioSource>() : null;
            if (audio != null && held.itemProperties.grabSFX != null)
                audio.PlayOneShot(held.itemProperties.grabSFX, 0.6f);
            player.timeSinceSwitchingSlots = 0f;
        }

        /// <summary>
        /// Hides the item in one pusher's hand on this peer for one push: the owner's own copy and every
        /// observer's alike. That is the item still in hand after the grab (full inventory, busy hands)
        /// or, on an observer, before the slot ClientRpc arrives. A change of the held item re-evaluates;
        /// the end shows the last hidden item again unless it is in a pocket by then.
        /// </summary>
        private sealed class HeldItemHider
        {
            private GrabbableObject _item;
            private bool _active;

            internal void Refresh(PlayerControllerB player)
            {
                GrabbableObject held = player.currentlyHeldObjectServer;
                if (_active && ReferenceEquals(held, _item))
                    return;

                Release();
                _active = true;
                _item = held;
                if (held != null)
                    held.EnableItemMeshes(false);
            }

            internal void Release()
            {
                if (_item != null && !_item.isPocketed)
                    _item.EnableItemMeshes(true);
                _item = null;
                _active = false;
            }
        }
    }
}
