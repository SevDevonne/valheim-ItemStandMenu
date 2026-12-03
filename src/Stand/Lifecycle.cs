using HarmonyLib;
using UnityEngine;
using System;

namespace ItemStandMenu
{
    // Keep temporary menu stands out of the multiplayer world.
    [HarmonyPatch(typeof(WearNTear), "Awake")]
    internal static class ShortcutGhostWear
    {
        private static bool Prefix(WearNTear __instance)
        {
            return !__instance.GetComponent<ShortcutPiece>();
        }
    }

    [HarmonyPatch(typeof(ItemStand), "Awake")]
    internal static class ShortcutCaptureStand
    {
        private static bool Prefix(ItemStand __instance)
        {
            return !__instance.GetComponent<ShortcutPiece>();
        }

        private static void Postfix(ItemStand __instance)
        {
            var pending = ShortcutPlacement.Current;
            if (pending == null || pending.Spawned || !__instance) return;
            string name = __instance.gameObject.name;
            if (name == pending.StandName + "(Clone)")
                pending.Spawned = __instance;
        }
    }

    // Check the actual result when the game finishes its queued attachment.
    [HarmonyPatch(typeof(ItemStand), "UpdateAttach")]
    internal static class AttachmentResult
    {
        private static void Prefix(ItemStand __instance, ItemDrop.ItemData ___m_queuedItem,
            ZNetView ___m_nview, out string __state)
        {
            __state = null;
            if (___m_queuedItem == null || !___m_queuedItem.m_dropPrefab ||
                !___m_nview || !___m_nview.IsValid() || !___m_nview.IsOwner() ||
                !Attachment.IsWorldStand(__instance) || __instance.HaveAttachment()) return;
            __state = ___m_queuedItem.m_dropPrefab.name;
        }

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(ItemStand __instance, ZNetView ___m_nview, string __state)
        {
            if (__state == null || !___m_nview || !___m_nview.IsValid() || !___m_nview.IsOwner()) return;
            if (__instance.GetAttachedItem() != __state.GetStableHashCode())
                Attachment.Warn(__state, __instance.name, "Queued attachment completed without the expected saved item.");
        }
    }

    // New visuals and loaded attachments use the same native method.
    [HarmonyPatch(typeof(ItemStand), "SetVisualItem")]
    internal static class AttachmentVisual
    {
        private static void Prefix(ItemStand __instance, int itemHash, int variant, int orientation,
            int ___m_visualHash, int ___m_visualVariant, int ___m_orientation, ZNetView ___m_nview, out bool __state)
        {
            __state = itemHash != 0 && (itemHash != ___m_visualHash || variant != ___m_visualVariant ||
                orientation != ___m_orientation) && ___m_nview && ___m_nview.IsValid() && Attachment.IsWorldStand(__instance);
        }

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(ItemStand __instance, int itemHash, GameObject ___m_visualItem, bool __state)
        {
            if (!__state) return;
            GameObject item = ObjectDB.instance ? ObjectDB.instance.GetItemPrefab(itemHash) : null;
            string name = item ? item.name : "hash " + itemHash;
            if (string.IsNullOrEmpty(__instance.m_currentItemName) || !___m_visualItem ||
                !___m_visualItem.GetComponentInChildren<Renderer>(true))
                Attachment.Warn(name, __instance.name, "Saved attachment has no visual model or renderer.");
            else if (!Attachment.ValidTransform(___m_visualItem.transform))
                Attachment.Warn(name, __instance.name, "Saved attachment has an invalid visual transform.");
        }

        private static void Finalizer(ItemStand __instance, int itemHash, bool __state, Exception __exception)
        {
            if (!__state || __exception == null) return;
            GameObject item = ObjectDB.instance ? ObjectDB.instance.GetItemPrefab(itemHash) : null;
            Attachment.Warn(item ? item.name : "hash " + itemHash, __instance.name, "Attachment visual creation threw an exception.");
        }
    }
}
