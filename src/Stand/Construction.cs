using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ItemStandMenu
{
    [HarmonyPatch(typeof(Player), nameof(Player.PlacePiece))]
    internal static class ShortcutPlaceStand
    {
        private static readonly FieldInfo QueuedItem = AccessTools.Field(typeof(ItemStand), "m_queuedItem");

        private static void Prefix(Player __instance, ref Piece piece, out ShortcutPlacement.Pending __state)
        {
            __state = null;
            if (!ShortcutPlacement.IsShortcut(piece, out ShortcutPiece shortcut)) return;
            __state = new ShortcutPlacement.Pending
            {
                ItemName = shortcut.ItemPrefabName,
                StandName = shortcut.StandPrefabName,
                FreeBuild = ShortcutPlacement.IsFreeBuild(__instance, piece)
            };
            ShortcutPlacement.Current = __state;

            piece = shortcut.StandPiece;
        }

        private static void Postfix(Player __instance, ShortcutPlacement.Pending __state)
        {
            if (__state == null) return;
            ShortcutPlacement.Current = null;
            if (__state.Spawned)
                __instance.StartCoroutine(AttachAfterMaterials(__instance, __state));
            else
                Attachment.Warn(__state.ItemName, __state.StandName, "Placed stand was not captured.");
        }

        private static void Finalizer(ShortcutPlacement.Pending __state)
        {
            if (__state != null && ReferenceEquals(ShortcutPlacement.Current, __state))
                ShortcutPlacement.Current = null;
        }

        private static IEnumerator AttachAfterMaterials(Player player, ShortcutPlacement.Pending state)
        {
            // Add the displayed item only after Valheim finishes building the stand.
            yield return null;
            Attach(player, state);
        }

        internal static void Attach(Player player, ShortcutPlacement.Pending state)
        {
            if (!player || !state.Spawned) return;
            ItemDrop drop = Attachment.Resolve(state.ItemName);
            if (!drop)
            {
                Attachment.Warn(state.ItemName, state.StandName, "Registered item data is missing after placement.");
                return;
            }
            GameObject itemPrefab = drop.gameObject;
            ZNetView view = state.Spawned.m_netViewOverride ? state.Spawned.m_netViewOverride : state.Spawned.GetComponent<ZNetView>();
            if (!view || !view.IsValid())
            {
                Attachment.Warn(state.ItemName, state.StandName, "Placed stand has no valid network view.");
                return;
            }
            if (state.Spawned.HaveAttachment())
            {
                Attachment.Warn(state.ItemName, state.StandName, "Placed stand already contains an item.");
                return;
            }
            if (state.FreeBuild)
            {
                // In free-build mode, add the item without taking it from inventory.
                if (!view.IsOwner())
                {
                    Attachment.Warn(state.ItemName, state.StandName, "Free-build attachment requires stand ownership.");
                    return;
                }
                ItemDrop.ItemData freeItem = drop.m_itemData.Clone();
                freeItem.m_stack = 1;
                freeItem.m_dropPrefab = itemPrefab;
                int hash = itemPrefab.name.GetStableHashCode();
                ZDO zdo = view.GetZDO();
                zdo.Set(ZDOVars.s_item, hash);
                ItemDrop.SaveToZDO(freeItem, zdo);
                if (state.Spawned.GetAttachedItem() != hash)
                    Attachment.Warn(state.ItemName, state.StandName, "Saved item hash does not match the selected item.");
                view.InvokeRPC(ZNetView.Everybody, "SetVisualItem", hash, freeItem.m_variant, freeItem.m_quality, 0);
                return;
            }

            ItemDrop.ItemData inventoryItem = ShortcutPlacement.FindInventoryItem(player, state.ItemName);
            if (inventoryItem == null)
            {
                Attachment.Warn(state.ItemName, state.StandName, "Selected item is no longer in inventory.");
                return;
            }

            bool handled;
            GameObject previous = DisplayPrefab.EligibilityItem;
            try
            {
                DisplayPrefab.EligibilityItem = inventoryItem.m_dropPrefab;
                handled = state.Spawned.UseItem(player, inventoryItem);
            }
            finally { DisplayPrefab.EligibilityItem = previous; }
            // Valheim returns true even for an unsupported item, but does not queue it.
            if (!handled || (QueuedItem != null && QueuedItem.GetValue(state.Spawned) == null &&
                state.Spawned.GetAttachedItem() != itemPrefab.name.GetStableHashCode()))
                Attachment.Warn(state.ItemName, state.StandName, "Attachment was not accepted or queued.");
            if (QueuedItem == null)
                Attachment.Warn("ItemStand", "validation", "Queued item field unavailable; cannot inspect attachment requests.");
        }
    }
}
