using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace ItemStandMenu
{
    internal static class SeneaLUI
    {
        private static FieldInfo instanceField, appliedField;
        private static FieldInfo cellsField, cellPieceField, cellSlotField, slotRootField, slotIconField;
        [ThreadStatic] private static int enumerationDepth;
        internal static bool Enumerating => enumerationDepth > 0;
        internal static bool Active
        {
            get
            {
                object view = instanceField?.GetValue(null);
                return view != null && (bool)appliedField.GetValue(view);
            }
        }

        internal static void TryInstall(Harmony harmony)
        {
            Type view = AccessTools.TypeByName("SeneaLUI.Hud.BuildMenuView");
            if (view == null) return;
            var instance = AccessTools.Field(view, "_instance");
            var applied = AccessTools.Field(view, "_applied");
            var collect = AccessTools.Method(view, "Collect", new[] { typeof(BuildUi) });
            var count = AccessTools.Method(view, "CountTag", new[] { typeof(BuildUi), typeof(int) });
            if (instance == null || applied == null || collect == null || count == null)
            {
                Debug.LogWarning("[Valerius Item Stand Menu] SeneaL UI compatibility unavailable: build menu signature changed.");
                return;
            }
            var virtualize = AccessTools.Method(view, "Virtualize", new[] { typeof(BuildUi), typeof(Player) });
            var cell = view.GetNestedType("Cell2", BindingFlags.NonPublic);
            var slot = AccessTools.TypeByName("SeneaLUI.Components.Slot");
            cellsField = AccessTools.Field(view, "_cells");
            cellPieceField = cell == null ? null : AccessTools.Field(cell, "Piece");
            cellSlotField = cell == null ? null : AccessTools.Field(cell, "Slot");
            slotRootField = slot == null ? null : AccessTools.Field(slot, "Root");
            slotIconField = slot == null ? null : AccessTools.Field(slot, "_icon");
            var prefix = new HarmonyMethod(typeof(SeneaLUI), nameof(BeginEnumeration));
            var finalizer = new HarmonyMethod(typeof(SeneaLUI), nameof(EndEnumeration));
            try
            {
                harmony.Patch(collect, prefix: prefix, finalizer: finalizer);
                harmony.Patch(count, prefix: prefix, finalizer: finalizer);
                if (virtualize != null && cellsField != null && cellPieceField != null && cellSlotField != null && slotRootField != null && slotIconField != null)
                    harmony.Patch(virtualize, postfix: new HarmonyMethod(typeof(SeneaLUI), nameof(UpdateBadges)));
                else
                    OrientationBadge.WarnOrientationLabels();
                instanceField = instance;
                appliedField = applied;
                Plugin.Instance.CatalogueInvalidated += Plugin.Instance.ClearSeneaLChoices;
                Debug.Log("[Valerius Item Stand Menu] SeneaL UI compatibility enabled.");
            }
            catch (Exception ex)
            {
                harmony.Unpatch(collect, HarmonyPatchType.All, harmony.Id);
                harmony.Unpatch(count, HarmonyPatchType.All, harmony.Id);
                if (virtualize != null) harmony.Unpatch(virtualize, HarmonyPatchType.All, harmony.Id);
                Debug.LogWarning("[Valerius Item Stand Menu] SeneaL UI compatibility failed: " + ex);
            }
        }

        private static void UpdateBadges(object __instance)
        {
            if (!(cellsField.GetValue(__instance) is IList cells)) return;
            foreach (object cell in cells)
            {
                object slot = cellSlotField.GetValue(cell);
                if (slot == null) continue;
                var root = slotRootField.GetValue(slot) as RectTransform;
                if (!root || !root.gameObject.activeSelf) continue;
                OrientationBadge.Apply(root.gameObject, slotIconField.GetValue(slot) as Image,
                    cellPieceField.GetValue(cell) as Piece);
            }
        }

        private static void BeginEnumeration() => enumerationDepth++;
        private static void EndEnumeration() => enumerationDepth--;
    }

    public sealed partial class Plugin
    {
        // SeneaL virtualizes its own cells but retains Piece references for search,
        // hover and selection. Do not reuse the vanilla viewport's mutable slots.
        private readonly List<Piece> seneaLChoices = new List<Piece>();

        internal void AppendSeneaLChoices(PieceTable source, int tagId, ByUsagePieceList usage, IList<Piece> pieces)
        {
            if (!IsCatalogueTable(source) || !ItemStandUsageTab.IsStandTag(usage, tagId)) return;
            if (!source.m_availablePieces.Contains(horizontal) && !source.m_availablePieces.Contains(vertical)) return;
            if (seneaLChoices.Count == 0)
            {
                foreach (Entry entry in catalogue)
                {
                    var obj = new GameObject("ItemStand_MenuIcon_" + entry.ItemName + (entry.Horizontal ? "_H" : "_V"));
                    obj.SetActive(false);
                    DontDestroyOnLoad(obj);
                    var piece = obj.AddComponent<Piece>();
                    obj.AddComponent<MenuChoice>();
                    seneaLChoices.Add(BindEntry(piece, entry));
                }
            }
            foreach (Piece piece in seneaLChoices) pieces.Add(piece);
        }

        internal void ClearSeneaLChoices()
        {
            foreach (Piece piece in seneaLChoices) if (piece) Destroy(piece.gameObject);
            seneaLChoices.Clear();
        }
    }
}
