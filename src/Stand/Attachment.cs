using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ItemStandMenu
{
    // Use Valheim or an installed mod to find a model for the chosen item.
    internal static class Attachment
    {
        private static readonly HashSet<string> Warnings = new HashSet<string>();

        internal static void ResetWarnings() => Warnings.Clear();

        internal static void Warn(string item, string stage, string reason, Exception exception = null)
        {
            if (!Warnings.Add(item + "|" + stage + "|" + reason)) return;
            Debug.LogWarning("[Valerius Item Stand Menu] " + item + " / " + stage + ": " + reason);
            if (exception != null) Debug.LogException(exception);
        }

        internal static ItemDrop Resolve(string name)
        {
            if (!ObjectDB.instance || string.IsNullOrEmpty(name)) return null;
            GameObject item = ObjectDB.instance.GetItemPrefab(name);
            ItemDrop drop = item && item.name == name ? item.GetComponent<ItemDrop>() : null;
            return drop && drop.m_itemData?.m_shared != null ? drop : null;
        }

        internal static bool ValidTransform(Transform transform)
        {
            Vector3 scale = transform.localScale;
            Quaternion rotation = transform.localRotation;
            return Finite(transform.localPosition) && Finite(scale) && (scale.x != 0f || scale.y != 0f || scale.z != 0f) &&
                Finite(new Vector3(rotation.x, rotation.y, rotation.z)) && Finite(rotation.w);
        }

        private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsWorldStand(ItemStand stand)
        {
            if (!stand || stand.GetComponent<ShortcutPiece>()) return false;
            string name = stand.gameObject.name;
            return name == "itemstand(Clone)" || name == "itemstandh(Clone)";
        }

        private static readonly MethodInfo ExternalGetAttach = FindExternalProvider();

        private static MethodInfo FindExternalProvider()
        {
            Type provider = AccessTools.TypeByName("ItemStandAllItems.Attacher");
            if (provider == null) return null;
            MethodInfo method = AccessTools.Method(provider, "GetAttach", new[] { typeof(GameObject) });
            if (method == null) Warn("ItemStandAllItems", "compatibility", "Attachment provider method unavailable.");
            return method;
        }

        internal static GameObject GetPrefab(GameObject item)
        {
            if (!item) return null;
            GameObject prefab = ItemStand.GetAttachPrefab(item);
            if (prefab || ExternalGetAttach == null) return prefab;
            try { return ExternalGetAttach.Invoke(null, new object[] { item }) as GameObject; }
            catch (Exception ex)
            {
                Warn(item.name, "model", "Attachment provider failed.", ex);
                return null;
            }
        }

        internal static bool HasRenderer(GameObject source)
        {
            if (!source) return false;
            GameObject model = ItemStand.GetAttachGameObject(source);
            return model && model.GetComponentInChildren<Renderer>(true);
        }

        internal static GameObject GetDisplaySource(GameObject item, out bool recovered)
        {
            recovered = false;
            if (!item) return null;
            try
            {
                GameObject attach = GetPrefab(item);
                if (HasRenderer(attach)) return attach;
                if (Model.CanRecover(item))
                {
                    recovered = true;
                    return item;
                }
                return null;
            }
            catch (Exception ex)
            {
                Warn(item.name, "catalogue", "Attachment model inspection failed.", ex);
                return null;
            }
        }
    }
}
