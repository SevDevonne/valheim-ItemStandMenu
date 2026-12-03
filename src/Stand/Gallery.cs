#if DEBUG
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace ItemStandMenu
{
    public sealed partial class Plugin
    {
        private const int GalleryPageSize = 6;
        private const int GalleryColumns = 3;
        private const string GalleryCommandName = "ism_gallery";
        private static readonly FieldInfo GalleryVisual = AccessTools.Field(typeof(ItemStand), "m_visualItem");
        private readonly List<KeyValuePair<ZDOID, int>> galleryStands = new List<KeyValuePair<ZDOID, int>>();
        private readonly List<GameObject> galleryLabels = new List<GameObject>();
        private Terminal.ConsoleCommand galleryCommand;
        private ZNetScene galleryScene;
        private Coroutine galleryRoutine;
        private string[] galleryItems;
        private readonly Dictionary<string, SkipReason> galleryExclusions = new Dictionary<string, SkipReason>(StringComparer.Ordinal);
        private Dictionary<string, SkipReason> galleryReasons;
        private int galleryPage;
        private int galleryCandidates;
        private int gallerySkipped;
        private string gallerySkipSummary;
        private Vector3 galleryOrigin;
        private Vector3 galleryForward;
        private Vector3 galleryRight;

        private void RegisterGallery()
        {
            galleryCommand = new Terminal.ConsoleCommand(GalleryCommandName,
                "[skipped | prefab ID | clear] - temporary item stand test gallery (Page Up / Page Down)",
                GalleryCommand, isCheat: true, isNetwork: true, onlyServer: true);
        }

        private void UpdateGallery()
        {
            if (galleryItems == null || galleryRoutine != null || galleryScene != ZNetScene.instance)
                return;
            var console = global::Console.instance;
            if (!console || global::Console.IsVisible() || (Chat.instance && Chat.instance.HasFocus()) ||
                TextInput.IsVisible() || StoreGui.IsVisible() || InventoryGui.IsVisible() ||
                Menu.IsVisible() || Minimap.IsOpen() || Hud.IsPieceSelectionVisible() ||
                (TextViewer.instance && TextViewer.instance.IsVisible()) ||
                PlayerCustomizaton.IsBarberGuiVisible())
                return;
            int direction = ZInput.GetKeyDown(KeyCode.PageDown) ? 1 :
                ZInput.GetKeyDown(KeyCode.PageUp) ? -1 : 0;
            if (direction == 0 || !GalleryAvailable() || !console.IsCheatsEnabled()) return;
            int page = galleryPage + direction;
            int pages = (galleryItems.Length + GalleryPageSize - 1) / GalleryPageSize;
            if (page < 0 || page >= pages) return;
            ShowGalleryPage(console, page);
        }

        private void DisposeGallery()
        {
            if (!ClearGallery())
                Attachment.Warn("gallery", "cleanup", "Some temporary stands could not be removed.");
            var commands = AccessTools.Field(typeof(Terminal), "commands")?.GetValue(null)
                as Dictionary<string, Terminal.ConsoleCommand>;
            if (commands != null && commands.TryGetValue(GalleryCommandName, out var registered) && registered == galleryCommand)
                commands.Remove(GalleryCommandName);
        }

        private static bool GalleryAvailable()
        {
            return Player.m_localPlayer && ZNet.instance && ZNet.instance.IsServer() &&
                !ZNet.IsOpenServer() && ZNet.instance.GetPeers().Count == 0 &&
                ZNetScene.instance && ZoneSystem.instance && ZDOMan.instance != null;
        }

        private void GalleryCommand(Terminal.ConsoleEventArgs args)
        {
            string input = args.ArgsAll.Trim();
            if (galleryScene != ZNetScene.instance) ClearGallery();
            if (string.Equals(input, "clear", StringComparison.OrdinalIgnoreCase))
            {
                args.Context.AddString(ClearGallery() ? "Item stand gallery cleared." :
                    "Some temporary stands could not be removed. Retry cleanup in this world.");
                return;
            }
            if (!GalleryAvailable())
            {
                args.Context.AddString("Use the gallery in an offline single-player world.");
                return;
            }
            if (galleryRoutine != null)
            {
                args.Context.AddString("Gallery is generating. Use ism_gallery clear to cancel.");
                return;
            }

            if (!ObjectDB.instance || lastDatabase != ObjectDB.instance || lastDatabaseCount < 0)
            {
                args.Context.AddString("Item stand catalogue is not ready.");
                return;
            }
            bool skipped = string.Equals(input, "skipped", StringComparison.OrdinalIgnoreCase);
            string[] items = skipped
                ? galleryExclusions.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray()
                : catalogue.Where(entry => input.Length == 0 ||
                    string.Equals(entry.ItemName, input, StringComparison.OrdinalIgnoreCase))
                    .Select(entry => entry.ItemName).Distinct(StringComparer.Ordinal).ToArray();
            if (!skipped && input.Length > 0 && items.Length == 0)
                items = galleryExclusions.Keys.Where(name => string.Equals(name, input, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (items.Length == 0)
            {
                args.Context.AddString(skipped ? "No skipped catalogue items." : "No item with prefab ID: " + input);
                return;
            }
            if (!ClearGallery())
            {
                args.Context.AddString("Previous gallery could not be fully removed. Retry ism_gallery clear.");
                return;
            }
            galleryItems = items;
            galleryReasons = items.Where(galleryExclusions.ContainsKey)
                .ToDictionary(name => name, name => galleryExclusions[name], StringComparer.Ordinal);
            galleryScene = ZNetScene.instance;
            var player = Player.m_localPlayer;
            galleryForward = Vector3.ProjectOnPlane(player.transform.forward, Vector3.up).normalized;
            if (galleryForward.sqrMagnitude < 0.01f) galleryForward = Vector3.forward;
            galleryRight = Vector3.Cross(Vector3.up, galleryForward);
            galleryOrigin = player.transform.position + galleryForward * 5f;
            args.Context.AddString(gallerySkipSummary);
            if (galleryReasons.Count > 0)
                args.Context.AddString("Skipped items: fallback probes are experimental; unregistered, invalid and explicitly excluded items are not spawned.");
            ShowGalleryPage(args.Context, 0);
        }

        private void ShowGalleryPage(Terminal terminal, int page)
        {
            int pages = (galleryItems.Length + GalleryPageSize - 1) / GalleryPageSize;
            if (page < 0 || page >= pages)
            {
                terminal.AddString($"Gallery pages: 1 to {pages}.");
                return;
            }
            int count = Mathf.Min(GalleryPageSize, galleryItems.Length - page * GalleryPageSize);
            var positions = new Vector3[count * 2];
            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 position = GalleryPosition(i);
                if (ZNetScene.instance.OutsideActiveArea(position) ||
                    !ZoneSystem.instance.GetGroundHeight(position, out float ground))
                {
                    terminal.AddString("Gallery needs loaded outdoor terrain. Move to an open area and run ism_gallery again.");
                    return;
                }
                position.y = ground + 1.1f;
                positions[i] = position;
            }
            if (!RemoveGalleryPage())
            {
                terminal.AddString("Previous gallery could not be fully removed. Use ism_gallery clear before generating another page.");
                return;
            }
            galleryPage = page;
            galleryRoutine = StartCoroutine(GenerateGallery(terminal, positions, pages));
        }

        private Vector3 GalleryPosition(int index)
        {
            int pair = index / 2;
            float x = (pair % GalleryColumns - 1) * 6f + (index % 2 == 0 ? -1.5f : 1.5f);
            return galleryOrigin + galleryRight * x + galleryForward * (pair / GalleryColumns * 5f);
        }

        private IEnumerator GenerateGallery(Terminal terminal, Vector3[] positions, int pages)
        {
            // Give the command time to store the coroutine before it can complete.
            yield return null;
            int attached = 0, notTested = 0, fallbackCandidates = 0;
            try
            {
                var font = Hud.instance && Hud.instance.m_hoverName ? Hud.instance.m_hoverName.font : null;
                if (!font)
                    font = Resources.FindObjectsOfTypeAll<TMP_FontAsset>().FirstOrDefault(asset => asset && asset.material);
                if (!font && terminal) terminal.AddString("Gallery label font unavailable. See console for failures.");
                Quaternion rotation = Quaternion.LookRotation(galleryForward);
                for (int i = 0; i < positions.Length; i++)
                {
                    if (!GalleryAvailable() || galleryScene != ZNetScene.instance) yield break;
                    string name = galleryItems[galleryPage * GalleryPageSize + i / 2];
                    bool horizontalSide = i % 2 == 0;
                    string orientation = horizontalSide ? "H" : "V";
                    bool excluded = galleryReasons.TryGetValue(name, out SkipReason reason);
                    string skip = excluded ? SkipLabel(reason) : null;
                    bool untested = excluded && (reason == SkipReason.Excluded || reason == SkipReason.InvalidData ||
                        reason == SkipReason.Unregistered || !Attachment.Resolve(name));
                    string result = null;
                    bool reviewMesh = false;
                    GalleryObservation observation = null;
                    bool fallback = false;
                    string prefix = $"{name} ({orientation}): " + (excluded ? $"[{skip}] " : string.Empty);
                    if (untested)
                    {
                        notTested++;
                        if (terminal) terminal.AddString(prefix + "Not tested: " +
                            (reason == SkipReason.Excluded || reason == SkipReason.InvalidData ? skip : "No valid ObjectDB item."));
                    }
                    else
                    {
                        result = SpawnGalleryStand(name, horizontalSide, positions[i], rotation,
                            excluded && reason == SkipReason.NoModel, out string inspection, out reviewMesh, out observation);
                        fallback = observation && observation.UsedFallback;
                        if (result == null)
                        {
                            attached++;
                            if (fallback) fallbackCandidates++;
                            if (terminal) terminal.AddString(prefix + (fallback ? "Fallback candidate. " : string.Empty) + inspection);
                        }
                        else
                        {
                            Attachment.Warn(name, "gallery " + orientation, result);
                            if (terminal) terminal.AddString(prefix + result);
                        }
                    }
                    if (font)
                    {
                        try
                        {
                            TextMeshPro label = AddGalleryLabel(name, orientation, result, reviewMesh, positions[i], rotation, font, skip, untested, fallback);
                            if (observation) observation.Label = label;
                        }
                        catch (Exception ex) { Attachment.Warn(name, "gallery label", "Label creation failed.", ex); }
                    }
                    yield return null;
                }
                int failed = positions.Length - attached - notTested;
                string summary = galleryReasons.Count > 0
                    ? $"Skipped gallery {galleryPage + 1}/{pages}: {attached}/{positions.Length} attachments created, {failed} failed, {notTested} not tested, {fallbackCandidates} fallback candidates."
                    : $"Gallery {galleryPage + 1}/{pages}: {attached}/{positions.Length} attachments created, {failed} failed. Catalogue: {gallerySkipped}/{galleryCandidates} items skipped.";
                if (terminal)
                    terminal.AddString(summary + " Inspect visuals manually. Page Up / Page Down to navigate. Use ism_gallery clear to remove.");
                if (Player.m_localPlayer)
                    Player.m_localPlayer.Message(MessageHud.MessageType.TopLeft, summary);
            }
            finally { galleryRoutine = null; }
        }

        private static string SkipLabel(SkipReason reason)
        {
            switch (reason)
            {
                case SkipReason.Excluded: return "Explicitly excluded";
                case SkipReason.InvalidData: return "Invalid item data";
                case SkipReason.NoModel: return "No attachment model";
                case SkipReason.Unregistered: return "Unregistered item";
                default: return "Unknown exclusion";
            }
        }

        private string SpawnGalleryStand(string name, bool horizontalSide, Vector3 position, Quaternion rotation,
            bool probeFallback, out string inspection, out bool reviewMesh, out GalleryObservation observation)
        {
            observation = null;
            inspection = null;
            reviewMesh = false;
            string standName = horizontalSide ? "itemstandh" : "itemstand";
            GameObject prefab = ZNetScene.instance.GetPrefab(standName);
            if (!prefab) return "Stand prefab missing.";
            GameObject spawned = null;
            try
            {
                spawned = Instantiate(prefab, position, rotation);
                ZNetView view = spawned.GetComponent<ZNetView>();
                if (!view || !view.IsValid())
                {
                    Destroy(spawned);
                    return "No valid network view.";
                }
                if (!view.IsOwner()) return "Test stand is not locally owned.";
                ZDO zdo = view.GetZDO();
                zdo.Persistent = false;
                galleryStands.Add(new KeyValuePair<ZDOID, int>(zdo.m_uid, zdo.GetPrefab()));
                observation = spawned.AddComponent<GalleryObservation>();
                observation.ItemName = name;
                observation.ProbeFallback = probeFallback;
                observation.Orientation = horizontalSide ? "H" : "V";
                WearNTear wear = spawned.GetComponent<WearNTear>();
                if (wear)
                {
                    wear.m_noSupportWear = false;
                    wear.m_noRoofWear = false;
                }
                Piece piece = spawned.GetComponent<Piece>();
                if (piece) piece.m_canBeRemoved = false;
                ItemStand stand = spawned.GetComponent<ItemStand>();
                if (!stand) return "ItemStand component missing.";
                stand.m_canBeRemoved = false;
                bool hasStandBounds = TryMeshBounds(spawned, out Bounds standBounds);
                if (!horizontalSide && hasStandBounds && stand.m_attachOther)
                {
                    // Face the actual attachment side toward the player, not the prefab's assumed forward axis.
                    Vector3 outward = Vector3.ProjectOnPlane(stand.m_attachOther.position - standBounds.center, Vector3.up);
                    if (outward.sqrMagnitude > 0.000001f)
                    {
                        float yaw = Vector3.SignedAngle(outward, -galleryForward, Vector3.up);
                        spawned.transform.rotation = Quaternion.AngleAxis(yaw, Vector3.up) * spawned.transform.rotation;
                        zdo.SetRotation(spawned.transform.rotation);
                        hasStandBounds = TryMeshBounds(spawned, out standBounds);
                    }
                }
                ShortcutPlaceStand.Attach(Player.m_localPlayer, new ShortcutPlacement.Pending
                {
                    ItemName = name,
                    StandName = standName,
                    Spawned = stand,
                    FreeBuild = true
                });
                if (!stand || stand.GetAttachedItem() != name.GetStableHashCode()) return "Incorrect saved attachment.";
                if (GalleryVisual == null) return "Visual field unavailable.";
                var visual = GalleryVisual.GetValue(stand) as GameObject;
                if (!visual) return "Attachment visual missing.";
                if (!Attachment.ValidTransform(visual.transform)) return "Invalid attachment transform.";
                if (TryMeshBounds(visual, out Bounds bounds))
                {
                    Vector3 size = bounds.size;
                    inspection = $"Mesh bounds: {size.x:F3} x {size.y:F3} x {size.z:F3} m. Check visual.";
                    reviewMesh = hasStandBounds && standBounds.Contains(bounds.min) && standBounds.Contains(bounds.max);
                    if (reviewMesh) inspection = "Mesh inside stand bounds; possible clipping. " + inspection;
                    if (galleryItems.Length == 1) inspection += " " + Model.DescribeAlignment(stand, visual);
                    return null;
                }
                foreach (Renderer renderer in visual.GetComponentsInChildren<Renderer>(true))
                    if (renderer && renderer.enabled && !renderer.forceRenderingOff && renderer.gameObject.activeInHierarchy)
                    {
                        reviewMesh = true;
                        inspection = "No measurable mesh; only other or empty renderers. Check visual.";
                        return null;
                    }
                return "No active attachment renderer.";
            }
            catch (Exception ex)
            {
                Attachment.Warn(name, "gallery " + standName, "Test threw an exception.", ex);
                return "Exception: " + ex.GetType().Name;
            }
        }

        private static bool TryMeshBounds(GameObject root, out Bounds bounds)
        {
            bounds = default;
            bool found = false;
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy) continue;
                Mesh mesh = null;
                if (renderer is SkinnedMeshRenderer skinned) mesh = skinned.sharedMesh;
                else if (renderer is MeshRenderer)
                {
                    var filter = renderer.GetComponent<MeshFilter>();
                    if (filter) mesh = filter.sharedMesh;
                }
                if (!mesh || mesh.vertexCount == 0 || mesh.subMeshCount == 0) continue;
                Bounds candidate = renderer.bounds;
                Vector3 size = candidate.size;
                if (float.IsNaN(size.sqrMagnitude) || float.IsInfinity(size.sqrMagnitude) || size.sqrMagnitude <= 0f ||
                    float.IsNaN(candidate.center.sqrMagnitude) || float.IsInfinity(candidate.center.sqrMagnitude)) continue;
                if (found) bounds.Encapsulate(candidate);
                else bounds = candidate;
                found = true;
            }
            return found;
        }

        private TextMeshPro AddGalleryLabel(string name, string orientation, string failure, bool reviewMesh,
            Vector3 position, Quaternion rotation, TMP_FontAsset font, string skip, bool untested, bool fallback)
        {
            var label = new GameObject("ItemStand_GalleryLabel");
            galleryLabels.Add(label);
            label.transform.SetPositionAndRotation(position + Vector3.up * 1.9f, rotation);
            var text = label.AddComponent<TextMeshPro>();
            text.font = font;
            text.fontSize = 3f;
            text.rectTransform.sizeDelta = new Vector2(5f, 2f);
            text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.richText = false;
            text.color = failure != null ? new Color(1f, 0.45f, 0.35f) : reviewMesh ? new Color(1f, 0.8f, 0.3f) : Color.white;
            string status = failure != null ? "FAILED" : reviewMesh ? "REVIEW MESH" : "CHECK VISUAL";
            if (untested)
            {
                status = "NOT TESTED";
                text.color = Color.gray;
            }
            else if (failure == null && fallback)
            {
                status = reviewMesh ? "REVIEW FALLBACK" : "FALLBACK CANDIDATE";
                text.color = new Color(1f, 0.8f, 0.3f);
            }
            text.text = name + "\n" + orientation + " | " + status + (skip == null ? string.Empty : "\n" + skip);
            return text;
        }

        private bool RemoveGalleryPage()
        {
            foreach (GameObject label in galleryLabels)
                if (label) Destroy(label);
            galleryLabels.Clear();
            if (!galleryScene || galleryScene != ZNetScene.instance || ZDOMan.instance == null)
            {
                galleryStands.Clear();
                return true;
            }
            for (int i = galleryStands.Count - 1; i >= 0; i--)
            {
                var entry = galleryStands[i];
                ZDO zdo = ZDOMan.instance.GetZDO(entry.Key);
                if (zdo != null)
                {
                    if (zdo.Persistent || zdo.GetPrefab() != entry.Value || !zdo.IsOwner()) continue;
                    GameObject stand = galleryScene.FindInstance(entry.Key);
                    if (stand) galleryScene.Destroy(stand);
                    else ZDOMan.instance.DestroyZDO(zdo);
                }
                galleryStands.RemoveAt(i);
            }
            return galleryStands.Count == 0;
        }

        private bool ClearGallery()
        {
            if (galleryRoutine != null) StopCoroutine(galleryRoutine);
            galleryRoutine = null;
            bool removed = RemoveGalleryPage();
            if (removed) galleryScene = null;
            galleryItems = null;
            galleryReasons = null;
            galleryPage = 0;
            return removed;
        }

        [HarmonyPatch(typeof(ZNetScene), nameof(ZNetScene.Shutdown))]
        private static class GalleryShutdown
        {
            private static void Prefix()
            {
                if (Instance && !Instance.ClearGallery())
                    Attachment.Warn("gallery", "cleanup", "Some temporary stands could not be removed before shutdown.");
            }
        }
    }

    internal sealed class GalleryObservation : MonoBehaviour
    {
        internal string ItemName;
        internal string Orientation;
        internal TextMeshPro Label;
        internal bool DamageReported;
        internal bool ProbeFallback;
        internal bool UsedFallback;
    }

    [HarmonyPatch(typeof(WearNTear), nameof(WearNTear.ApplyDamage))]
    internal static class GalleryDamage
    {
        private static void Prefix(WearNTear __instance, float damage, HitData hitData)
        {
            var observation = __instance.GetComponent<GalleryObservation>();
            if (!observation || observation.DamageReported || damage <= 0f) return;
            observation.DamageReported = true;
            Attachment.Warn(observation.ItemName, "gallery " + observation.Orientation,
                $"Stand damaged: {damage:F2}; hit type: {(hitData == null ? "none" : hitData.m_hitType.ToString())}.");
        }
    }

    [HarmonyPatch(typeof(WearNTear), "Destroy", new[] { typeof(HitData), typeof(bool) })]
    internal static class GalleryBreak
    {
        private static void Prefix(WearNTear __instance, HitData hitData, ref bool blockDrop)
        {
            var observation = __instance.GetComponent<GalleryObservation>();
            if (!observation) return;
            blockDrop = true;
            Attachment.Warn(observation.ItemName, "gallery " + observation.Orientation,
                "Stand destroyed; hit type: " + (hitData == null ? "none" : hitData.m_hitType.ToString()) + ".");
            if (observation.Label)
            {
                observation.Label.text = observation.ItemName + "\n" + observation.Orientation + " | BROKEN";
                observation.Label.color = new Color(1f, 0.45f, 0.35f);
            }
        }
    }

    [HarmonyPatch(typeof(ItemStand), "OnDestroyed")]
    internal static class GalleryDrop
    {
        private static bool Prefix(ItemStand __instance) => !__instance.GetComponent<GalleryObservation>();
    }
}
#endif
