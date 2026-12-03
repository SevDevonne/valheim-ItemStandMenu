using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ItemStandMenu
{
    internal static class Model
    {
        internal static GameObject Prepare(GameObject item, GameObject source, out GameObject holder, out bool fallback, bool isolate = false)
        {
            holder = null;
            fallback = false;
            if (!item || !source) return source;
            Transform authored = item.transform.Find("attach");
            GameObject feast = FindFeast(item);
            fallback = feast || !authored || source != authored.gameObject;
            GameObject model = feast ? feast : ItemStand.GetAttachGameObject(source);
            if (feast) source = feast;
            if (!model) return null;
            if (!isolate && !fallback && !NeedsIsolation(model)) return source;

            try
            {
                var renderers = SelectRenderers(model);
                if (renderers.Count == 0 && fallback && !feast && model != item)
                {
                    model = source = item;
                    renderers = SelectRenderers(model);
                }
                if (renderers.Count == 0)
                {
                    Attachment.Warn(item.name, "model", "No unambiguous display mesh in the attachment hierarchy.");
                    return null;
                }

                holder = new GameObject("ItemStand_ModelTemplate");
                holder.SetActive(false);
                var template = new GameObject("Display");
                template.layer = source.layer;
                template.transform.SetParent(holder.transform, false);
                template.transform.localPosition = source.transform.localPosition;
                template.transform.localRotation = source.transform.localRotation;
                template.transform.localScale = source.transform.localScale;

                // Copy geometry, not the item, so gameplay scripts never run on the display.
                var geometry = new GameObject("Geometry");
                geometry.layer = model.layer;
                geometry.transform.SetParent(template.transform, false);
                var transforms = new Dictionary<Transform, Transform> { { model.transform, geometry.transform } };
                foreach (Transform child in model.transform)
                    CopyHierarchy(child, geometry.transform, transforms);
                int copied = 0;
                foreach (Renderer renderer in renderers)
                    if (CopyRenderer(renderer, transforms)) copied++;
                if (copied == 0)
                {
                    Attachment.Warn(item.name, "model", "Display meshes could not be copied safely.");
                    UnityEngine.Object.Destroy(holder);
                    holder = null;
                    return null;
                }
                if (copied != renderers.Count)
                    Attachment.Warn(item.name, "model", "Some display meshes could not be copied safely.");
                return template;
            }
            catch (Exception ex)
            {
                if (holder) UnityEngine.Object.Destroy(holder);
                holder = null;
                Attachment.Warn(item.name, "model", "Display isolation failed.", ex);
                return null;
            }
        }

        private static ZNetScene feastScene;
        private static int feastPrefabCount;
        private static readonly Dictionary<string, GameObject> Feasts = new Dictionary<string, GameObject>();

        private static GameObject FindFeast(GameObject item)
        {
            if (item.GetComponent<Feast>() && item.GetComponent<Piece>()) return item;
            var scene = ZNetScene.instance;
            if (!scene) return null;
            int count = scene.m_prefabs.Count + scene.m_nonNetViewPrefabs.Count;
            if (feastScene != scene || feastPrefabCount != count)
            {
                Feasts.Clear();
                feastScene = scene;
                feastPrefabCount = count;
                foreach (GameObject prefab in scene.m_prefabs) IndexFeast(prefab);
                foreach (GameObject prefab in scene.m_nonNetViewPrefabs) IndexFeast(prefab);
            }
            return Feasts.TryGetValue(item.name, out GameObject feast) ? feast : null;
        }

        private static void IndexFeast(GameObject prefab)
        {
            if (!prefab) return;
            Feast feast = prefab.GetComponent<Feast>();
            Piece piece = prefab.GetComponent<Piece>();
            if (!feast || !piece) return;
            if (feast.m_foodItem) AddFeast(feast.m_foodItem.name, prefab);
            AddFeast(prefab.name, prefab);
            // A single construction item identifies the feast without matching ordinary recipe ingredients.
            var resources = piece.m_resources;
            if (resources != null && resources.Length == 1 && resources[0] != null &&
                resources[0].m_resItem && resources[0].m_amount == 1)
                AddFeast(resources[0].m_resItem.name, prefab);
        }

        private static void AddFeast(string name, GameObject prefab)
        {
            if (!Feasts.TryGetValue(name, out GameObject existing)) Feasts.Add(name, prefab);
            else if (existing != prefab) Feasts[name] = null;
        }

        internal static bool CanRecover(GameObject item)
        {
            if (!item) return false;
            try
            {
                GameObject model = FindFeast(item);
                if (!model) model = ItemStand.GetAttachGameObject(item);
                if (!model) return false;
                var renderers = SelectRenderers(model);
                if (renderers.Count == 0 && model != item && !model.GetComponent<Feast>())
                {
                    model = item;
                    renderers = SelectRenderers(model);
                }
                if (renderers.Count == 0) return false;
                foreach (Renderer renderer in renderers)
                {
                    if (!(renderer is SkinnedMeshRenderer skin)) continue;
                    if (skin.rootBone && !skin.rootBone.IsChildOf(model.transform)) return false;
                    foreach (Transform bone in skin.bones)
                        if (bone && !bone.IsChildOf(model.transform)) return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Attachment.Warn(item.name, "model", "Fallback model inspection failed.", ex);
                return false;
            }
        }

        private static bool NeedsIsolation(GameObject model)
        {
            if (!model.activeSelf) return true;
            foreach (MonoBehaviour script in model.GetComponentsInChildren<MonoBehaviour>(true))
                if (script && (script is ItemDrop || script is ZNetView || script is IDestructible ||
                    script is IProjectile || script is Feast || script is EffectArea || script is SpawnPrefab ||
                    script is SpawnOnDamaged || script is RandomSpawn || script is TimedDestruction)) return true;
            foreach (Rigidbody body in model.GetComponentsInChildren<Rigidbody>(true))
                if (body && !body.isKinematic) return true;
            bool hasMesh = false;
            foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
            {
                if (!UsableMesh(renderer)) continue;
                hasMesh = true;
                if (ActiveWithin(renderer.transform, model.transform, null)) return false;
            }
            return hasMesh;
        }

        private static bool UsableMesh(Renderer renderer)
        {
            if (!renderer || !renderer.enabled || renderer.forceRenderingOff) return false;
            Mesh mesh = null;
            if (renderer is SkinnedMeshRenderer skinned) mesh = skinned.sharedMesh;
            else if (renderer is MeshRenderer)
            {
                var filter = renderer.GetComponent<MeshFilter>();
                if (filter) mesh = filter.sharedMesh;
            }
            return mesh && mesh.vertexCount > 0 && mesh.subMeshCount > 0;
        }

        private static List<Renderer> SelectRenderers(GameObject model)
        {
            var states = new Dictionary<GameObject, bool>();
            foreach (Feast feast in model.GetComponentsInChildren<Feast>(true))
            {
                if (!feast || feast.m_feastParts == null) continue;
                for (int i = feast.m_feastParts.Count - 1; i >= 0; i--)
                {
                    var part = feast.m_feastParts[i];
                    if (part == null) continue;
                    if (part.m_onAboveEquals) states[part.m_onAboveEquals] = 1f >= part.m_threshold;
                    if (part.m_onBelow) states[part.m_onBelow] = 1f < part.m_threshold && 1f >= part.m_thresholdBelowMax;
                }
            }
            var active = new List<Renderer>();
            var inactive = new List<Renderer>();
            Transform branch = null;
            bool ambiguous = false;
            foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
            {
                if (!UsableMesh(renderer)) continue;
                if (ActiveWithin(renderer.transform, model.transform, states)) active.Add(renderer);
                else
                {
                    // Do not select a feast state that is intentionally hidden at full stack.
                    if (states.Count > 0) continue;
                    Transform child = renderer.transform;
                    while (child.parent && child.parent != model.transform) child = child.parent;
                    if (branch && branch != child) ambiguous = true;
                    branch = child;
                    inactive.Add(renderer);
                }
            }
            return active.Count > 0 ? active : ambiguous ? new List<Renderer>() : inactive;
        }

        private static bool ActiveWithin(Transform node, Transform root, Dictionary<GameObject, bool> states)
        {
            // Prefabs can be inactive because their enclosing prefab container is inactive.
            for (Transform current = node; current && current != root; current = current.parent)
            {
                bool active = states != null && states.TryGetValue(current.gameObject, out bool state)
                    ? state : current.gameObject.activeSelf;
                if (!active) return false;
            }
            return true;
        }

        private static void CopyHierarchy(Transform source, Transform parent, Dictionary<Transform, Transform> transforms)
        {
            var child = new GameObject(source.name);
            child.layer = source.gameObject.layer;
            child.transform.SetParent(parent, false);
            child.transform.localPosition = source.localPosition;
            child.transform.localRotation = source.localRotation;
            child.transform.localScale = source.localScale;
            transforms.Add(source, child.transform);
            foreach (Transform nested in source) CopyHierarchy(nested, child.transform, transforms);
        }

        private static bool CopyRenderer(Renderer source, Dictionary<Transform, Transform> transforms)
        {
            GameObject target = transforms[source.transform].gameObject;
            Renderer copy;
            if (source is SkinnedMeshRenderer skinned)
            {
                Transform[] bones = skinned.bones;
                var mapped = new Transform[bones.Length];
                for (int i = 0; i < bones.Length; i++)
                    if (bones[i] && !transforms.TryGetValue(bones[i], out mapped[i])) return false;
                Transform root = null;
                if (skinned.rootBone && !transforms.TryGetValue(skinned.rootBone, out root)) return false;
                var skin = target.AddComponent<SkinnedMeshRenderer>();
                skin.sharedMesh = skinned.sharedMesh;
                skin.bones = mapped;
                skin.rootBone = root;
                skin.localBounds = skinned.localBounds;
                for (int i = 0; i < skin.sharedMesh.blendShapeCount; i++)
                    skin.SetBlendShapeWeight(i, skinned.GetBlendShapeWeight(i));
                copy = skin;
            }
            else
            {
                target.AddComponent<MeshFilter>().sharedMesh = source.GetComponent<MeshFilter>().sharedMesh;
                copy = target.AddComponent<MeshRenderer>();
            }
            copy.sharedMaterials = source.sharedMaterials;
            copy.shadowCastingMode = source.shadowCastingMode;
            copy.receiveShadows = source.receiveShadows;
            var properties = new MaterialPropertyBlock();
            source.GetPropertyBlock(properties);
            if (!properties.isEmpty) copy.SetPropertyBlock(properties);
            return true;
        }

        internal static void Align(ItemStand stand, ItemDrop.ItemData item, GameObject visual, bool fallback)
        {
            if (!stand || !visual || !stand.m_attachOther || !ZNetScene.instance) return;
            // Leave native authored displays alone. Fallback models may need correction even with an offset.
            if (!fallback && item.m_shared.m_itemStandOffsets != null)
                foreach (var offset in item.m_shared.m_itemStandOffsets)
                    if (offset != null && (offset.m_orientations & stand.m_orientationType) != ItemStand.Orientation.None) return;

            bool horizontal = (stand.m_orientationType & ItemStand.Orientation.Horizontal) != ItemStand.Orientation.None;
            GameObject boardPrefab = ZNetScene.instance.GetPrefab(horizontal ? "itemstandh" : "itemstand");
            if (!boardPrefab) return;
            Transform anchor = stand.m_attachOther;
            Matrix4x4 space = Matrix4x4.TRS(anchor.position, stand.transform.rotation, Vector3.one).inverse;
            Matrix4x4 boardSpace = space * stand.transform.localToWorldMatrix * boardPrefab.transform.worldToLocalMatrix;
            if (!TryBounds(boardPrefab, boardSpace, out Bounds board) || !TryBounds(visual, space, out Bounds mesh)) return;

            // The board's thin horizontal axis identifies the wall-facing surface.
            int axis = horizontal ? 1 : board.size.x < board.size.z ? 0 : 2;
            float direction = horizontal ? 1f : Mathf.Sign(-board.center[axis]);
            if (!horizontal && Mathf.Abs(board.center[axis]) < 0.001f) return;
            float surface = direction > 0f ? board.max[axis] : -board.min[axis];
            float nearest = direction > 0f ? mesh.min[axis] : -mesh.max[axis];
            float gap = nearest - surface;
            float tolerance = Tolerance(mesh.size[axis]);
            Vector3 correction = Vector3.zero;
            if (Mathf.Abs(gap) > tolerance)
                correction[axis] = direction * (0.005f - gap);

            // Only recenter if the model misses the board entirely in a tangent direction.
            for (int i = 0; i < 3; i++)
            {
                if (i == axis) continue;
                float allowance = Tolerance(mesh.size[i]);
                if (mesh.min[i] > board.max[i] + allowance || mesh.max[i] < board.min[i] - allowance)
                    correction[i] = board.center[i] - mesh.center[i];
            }
            visual.transform.position += stand.transform.rotation * correction;
        }

#if DEBUG
        internal static string DescribeAlignment(ItemStand stand, GameObject visual)
        {
            if (!stand || !visual || !stand.m_attachOther || !ZNetScene.instance) return "Alignment measurements unavailable.";
            bool horizontal = (stand.m_orientationType & ItemStand.Orientation.Horizontal) != ItemStand.Orientation.None;
            GameObject boardPrefab = ZNetScene.instance.GetPrefab(horizontal ? "itemstandh" : "itemstand");
            if (!boardPrefab) return "Stand prefab unavailable.";
            Matrix4x4 space = Matrix4x4.TRS(stand.m_attachOther.position, stand.transform.rotation, Vector3.one).inverse;
            Matrix4x4 boardSpace = space * stand.transform.localToWorldMatrix * boardPrefab.transform.worldToLocalMatrix;
            if (!TryBounds(boardPrefab, boardSpace, out Bounds board) || !TryBounds(visual, space, out Bounds mesh))
                return "Alignment bounds unavailable.";
            int axis = horizontal ? 1 : board.size.x < board.size.z ? 0 : 2;
            float direction = horizontal ? 1f : Mathf.Sign(-board.center[axis]);
            float surface = direction > 0f ? board.max[axis] : -board.min[axis];
            float nearest = direction > 0f ? mesh.min[axis] : -mesh.max[axis];
            var offset = mesh.center - board.center;
            return $"Alignment: axis {axis}, direction {direction:F0}, gap {nearest - surface:F3} m, tolerance {Tolerance(mesh.size[axis]):F3} m, " +
                $"board min/max {board.min.ToString("F3")}/{board.max.ToString("F3")}, mesh min/max {mesh.min.ToString("F3")}/{mesh.max.ToString("F3")}, " +
                $"centre offset {offset.ToString("F3")}. Bounds are estimates.";
        }
#endif

        private static float Tolerance(float size) => Mathf.Clamp(size * 0.1f, 0.02f, 0.06f);

        private static bool TryBounds(GameObject root, Matrix4x4 space, out Bounds bounds)
        {
            bounds = default;
            bool found = false;
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!UsableMesh(renderer) || !ActiveWithin(renderer.transform, root.transform, null)) continue;
                Bounds local = renderer.localBounds;
                Matrix4x4 matrix = space * renderer.transform.localToWorldMatrix;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = local.center + Vector3.Scale(local.extents,
                        new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    Vector3 point = matrix.MultiplyPoint3x4(corner);
                    if (float.IsNaN(point.sqrMagnitude) || float.IsInfinity(point.sqrMagnitude)) return false;
                    if (found) bounds.Encapsulate(point);
                    else { bounds = new Bounds(point, Vector3.zero); found = true; }
                }
            }
            return found && bounds.size.sqrMagnitude > 0f;
        }
    }

    // Only substitute the model requested by a real item stand during native visual creation.
    [HarmonyPatch(typeof(ItemStand), "SetVisualItem")]
    internal static class DisplayScope
    {
        internal sealed class Context
        {
            internal Context Previous;
            internal ItemStand Stand;
            internal int Hash;
            internal GameObject Holder;
            internal bool Fallback;
            internal bool Prepared;
        }
        [ThreadStatic] internal static Context Current;

        private static void Prefix(ItemStand __instance, int itemHash, int variant, int orientation,
            int ___m_visualHash, int ___m_visualVariant, int ___m_orientation, out Context __state)
        {
            __state = null;
            if (!Attachment.IsWorldStand(__instance) || itemHash == 0 ||
                (itemHash == ___m_visualHash && variant == ___m_visualVariant && orientation == ___m_orientation)) return;
            __state = new Context { Previous = Current, Stand = __instance, Hash = itemHash };
            Current = __state;
        }

        [HarmonyBefore("item_stand_all_items")]
        private static void Postfix(ItemStand __instance, GameObject ___m_visualItem, Context __state)
        {
            if (__state == null || !__state.Prepared || !___m_visualItem || !ObjectDB.instance) return;
            GameObject item = ObjectDB.instance.GetItemPrefab(__state.Hash);
            ItemDrop drop = item ? item.GetComponent<ItemDrop>() : null;
            if (!drop || drop.m_itemData?.m_shared == null) return;
            try { Model.Align(__instance, drop.m_itemData, ___m_visualItem, __state.Fallback); }
            catch (Exception ex) { Attachment.Warn(item.name, __instance.name, "Display alignment failed.", ex); }
        }

        private static void Finalizer(Context __state)
        {
            if (__state == null) return;
            if (__state.Holder) UnityEngine.Object.Destroy(__state.Holder);
            Current = __state.Previous;
        }
    }

    [HarmonyPatch(typeof(ItemStand), nameof(ItemStand.GetAttachPrefab))]
    internal static class DisplayPrefab
    {
        [ThreadStatic] internal static GameObject EligibilityItem;

        [HarmonyAfter("item_stand_all_items")]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(GameObject item, ref GameObject __result)
        {
            if (!item) return;
            var context = DisplayScope.Current;
            if (context == null)
            {
                // UseItem checks only whether an attachment source exists before testing supported types.
                if (!__result && item == EligibilityItem && Model.CanRecover(item)) __result = item;
                return;
            }
            if (!Attachment.IsWorldStand(context.Stand) ||
                context.Hash != item.name.GetStableHashCode() || context.Holder) return;

            bool recover = false;
            if (!Attachment.HasRenderer(__result))
            {
                recover = Model.CanRecover(item);
#if DEBUG
                var probe = context.Stand.GetComponent<GalleryObservation>();
                if (probe && probe.ProbeFallback && probe.ItemName == item.name) recover = true;
#endif
                if (recover) __result = item;
            }
            if (!__result) return;
            __result = Model.Prepare(item, __result, out context.Holder, out context.Fallback);
            context.Prepared = __result != null;
#if DEBUG
            var observation = context.Stand.GetComponent<GalleryObservation>();
            if (observation && observation.ProbeFallback && observation.ItemName == item.name)
                observation.UsedFallback = recover && context.Prepared;
#endif
        }
    }
}
