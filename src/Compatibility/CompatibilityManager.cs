using System;
using System.Collections.Generic;
using HarmonyLib;

namespace ItemStandMenu
{
    internal static class CompatibilityManager
    {
        [ThreadStatic]
        internal static bool CreatingProxy;

        internal static bool UsesExternalBuildMenu => SeneaLUI.Active;

        internal static void Initialize(Harmony harmony)
        {
            SmoothBrainSailing.TryInstall(harmony);
            SeneaLUI.TryInstall(harmony);
        }

        internal static bool TryAppendExternalChoices(PieceTable table, int tagId, ByUsagePieceList usage, IList<Piece> results)
        {
            if (!SeneaLUI.Enumerating) return false;
            Plugin.Instance?.AppendSeneaLChoices(table, tagId, usage, results);
            return true;
        }
    }
}
