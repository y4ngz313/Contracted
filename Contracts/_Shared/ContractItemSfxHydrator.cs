using System;
using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Contracts.WasteDisposal;
using Y4NGZCompany.Escalations.Congregation;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// B6-F3 / NEW-23: Hydrates vanilla grabSFX, dropSFX, pocketSFX (and fallback icons where
    /// missing) onto Contracted's custom GrabbableObject items at StartOfRound.Awake so picking up,
    /// dropping, and pocketing every custom item sounds and feels native to Lethal Company.
    /// </summary>
    internal static class ContractItemSfxHydrator
    {
        private static readonly string[] SurveyDonorNames = { "Pro-flashlight", "Walkie-talkie", "Flashlight" };
        private static readonly string[] HeavyMetalDonorNames = { "Large axle", "Engine part", "Metal sheet", "Shovel" };
        private static readonly string[] ElectronicsDonorNames = { "Apparatus", "Walkie-talkie", "DIY-Flashbang", "Pro-flashlight" };
        private static readonly string[] IngotDonorNames = { "Gold bar", "Large axle", "Metal sheet", "Bolts" };
        private static readonly string[] DrumstickDonorNames = { "Clown horn", "Toy cube", "Shovel", "Kitchen knife", "Flashlight" };

        internal static void EnsureAll()
        {
            StartOfRound start = StartOfRound.Instance;
            List<Item> items = start != null && start.allItemsList != null ? start.allItemsList.itemsList : null;
            if (items == null || items.Count == 0)
                return;

            SurveyBeaconItemRegistry.EnsureDropSound();
            if (SurveyBeaconItemRegistry.TryGet(out Item surveyBeacon))
                HydrateItem(surveyBeacon, items, SurveyDonorNames, copyIconIfMissing: false, "Survey Beacon");

            if (BreachDrillItemRegistry.ItemProperties != null)
                HydrateItem(BreachDrillItemRegistry.ItemProperties, items, HeavyMetalDonorNames, copyIconIfMissing: false, "Breach Drill");

            if (BreachHardDriveItemRegistry.ItemProperties != null)
                HydrateItem(BreachHardDriveItemRegistry.ItemProperties, items, ElectronicsDonorNames, copyIconIfMissing: false, "Hard Drive");

            if (ContractSlagIngotItemRegistry.ItemProperties != null)
                HydrateItem(ContractSlagIngotItemRegistry.ItemProperties, items, IngotDonorNames, copyIconIfMissing: false, "Slag Ingot");

            if (CongregationLoot.DrumstickItem != null)
                HydrateItem(CongregationLoot.DrumstickItem, items, DrumstickDonorNames, copyIconIfMissing: true, "Congregation Drumstick");
        }

        private static void HydrateItem(Item target, List<Item> items, string[] preferredDonors, bool copyIconIfMissing, string label)
        {
            if (target == null)
                return;

            bool needsGrab = target.grabSFX == null;
            bool needsDrop = target.dropSFX == null;
            bool needsPocket = target.pocketSFX == null;
            bool needsIcon = copyIconIfMissing && target.itemIcon == null;
            if (!needsGrab && !needsDrop && !needsPocket && !needsIcon)
                return;

            for (int d = 0; d < preferredDonors.Length; d++)
            {
                Item donor = FindByName(items, preferredDonors[d]);
                if (donor == null)
                    continue;
                ApplyMissing(target, donor, copyIconIfMissing);
                if (target.grabSFX != null && target.dropSFX != null && target.pocketSFX != null && (!copyIconIfMissing || target.itemIcon != null))
                    return;
            }

            // Fallback scan: any vanilla item that supplies the remaining missing clips/icon.
            for (int i = 0; i < items.Count; i++)
            {
                Item donor = items[i];
                if (donor == null || ReferenceEquals(donor, target))
                    continue;
                ApplyMissing(target, donor, copyIconIfMissing);
                if (target.grabSFX != null && target.dropSFX != null && target.pocketSFX != null && (!copyIconIfMissing || target.itemIcon != null))
                    return;
            }

            if (target.grabSFX == null || target.dropSFX == null || target.pocketSFX == null)
            {
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts.Audio] Partial vanilla SFX hydration for {label}: grab={(target.grabSFX != null)}, drop={(target.dropSFX != null)}, pocket={(target.pocketSFX != null)}.");
            }
        }

        private static void ApplyMissing(Item target, Item donor, bool copyIconIfMissing)
        {
            if (target.grabSFX == null && donor.grabSFX != null)
                target.grabSFX = donor.grabSFX;
            if (target.dropSFX == null && donor.dropSFX != null)
                target.dropSFX = donor.dropSFX;
            if (target.pocketSFX == null && donor.pocketSFX != null)
                target.pocketSFX = donor.pocketSFX;
            if (copyIconIfMissing && target.itemIcon == null && donor.itemIcon != null)
                target.itemIcon = donor.itemIcon;
        }

        private static Item FindByName(List<Item> items, string name)
        {
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item != null && string.Equals(item.itemName, name, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
            return null;
        }
    }
}
