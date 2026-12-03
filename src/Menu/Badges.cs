using System;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ItemStandMenu
{
    [HarmonyPatch(typeof(BuildUiPieceButton), nameof(BuildUiPieceButton.Setup))]
    internal static class BuildButtonLanguageCallbacks
    {
        private static readonly FieldInfo LanguageChangeField =
            AccessTools.Field(AccessTools.TypeByName("Localization"), "OnLanguageChange");

        private static void Prefix(BuildUiPieceButton __instance)
        {
            // Remove old callbacks
            if (!__instance || LanguageChangeField == null)
                return;
            var handlers = LanguageChangeField.GetValue(null) as Action;
            if (handlers == null)
                return;
            LanguageChangeField.SetValue(null, (Action)Delegate.Remove(
                handlers, new Action(__instance.RefreshSearchTerm)));
        }

    }

    internal static class OrientationIcon
    {
        private const int IconSize = 96;
        private const int BadgeSize = 27;
        private const int BadgeResolution = BadgeSize * 4;
        private static readonly FieldInfo ButtonPrefabField = AccessTools.Field(typeof(BuildUi), "m_pieceButtonPrefab");
        private static readonly FieldInfo IconField = AccessTools.Field(typeof(BuildUiPieceButton), "m_icon");
        private static TMP_FontAsset cachedFont;
        private static Vector2 iconSize;
        private static Color32[] horizontalBadge, verticalBadge;
        private static bool warned;

        internal static Sprite Create(Sprite source, bool horizontal)
        {
            if (!source || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return null;

            RenderTexture target = null;
            RenderTexture previous = RenderTexture.active;
            Texture2D texture = null;
            try
            {
                // Copy the sprite region, not the entire item atlas. GPU copy also supports non-readable textures.
                if (source.packed && source.packingRotation != SpritePackingRotation.None)
                    throw new NotSupportedException("Rotated sprite atlas entries are not supported.");
                Rect region = source.packed ? source.textureRect : source.rect;
                float ratio = IconSize / Mathf.Max(region.width, region.height);
                int width = Mathf.Max(1, Mathf.RoundToInt(region.width * ratio));
                int height = Mathf.Max(1, Mathf.RoundToInt(region.height * ratio));
                Texture2D original = source.texture;
                target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(original, target,
                    new Vector2(region.width / original.width, region.height / original.height),
                    new Vector2(region.x / original.width, region.y / original.height));
                RenderTexture.active = target;
                texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
                texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                Color32[] pixels = texture.GetPixels32();
                DrawBadge(pixels, width, height, horizontal);
                texture.SetPixels32(pixels);
                texture.Apply(false, true);
                texture.name = source.name + (horizontal ? "_H" : "_V");
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.filterMode = FilterMode.Bilinear;
                Sprite result = Sprite.Create(texture, new Rect(0, 0, width, height),
                    new Vector2(0.5f, 0.5f), source.pixelsPerUnit, 0, SpriteMeshType.FullRect);
                if (!result) return null;
                result.name = texture.name;
                texture = null; // Ownership passes to the catalogue cache.
                return result;
            }
            catch (Exception ex)
            {
                if (!warned)
                {
                    warned = true;
                    Debug.LogWarning("[Valerius Item Stand Menu] Could not compose orientation icon: " + ex);
                }
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (target) RenderTexture.ReleaseTemporary(target);
                if (texture) UnityEngine.Object.Destroy(texture);
            }
        }

        internal static void Clear()
        {
            horizontalBadge = verticalBadge = null;
            cachedFont = null;
            iconSize = Vector2.zero;
        }

        private static TMP_FontAsset FindGameFont()
        {
            if (cachedFont && cachedFont.material)
                return cachedFont;
            foreach (BuildUi ui in Resources.FindObjectsOfTypeAll<BuildUi>())
                foreach (TextMeshProUGUI text in ui.GetComponentsInChildren<TextMeshProUGUI>(true))
                    if (text && text.font && text.font.material)
                        return cachedFont = text.font;
            foreach (TextMeshProUGUI text in Resources.FindObjectsOfTypeAll<TextMeshProUGUI>())
                if (text && text.font && text.font.material)
                    return cachedFont = text.font;
            foreach (TMP_FontAsset font in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
                if (font && font.material)
                    return cachedFont = font;
            return null;
        }

        private static Vector2 NativeIconSize()
        {
            if (iconSize.x > 0f && iconSize.y > 0f)
                return iconSize;
            foreach (BuildUi ui in Resources.FindObjectsOfTypeAll<BuildUi>())
            {
                var prefab = ButtonPrefabField?.GetValue(ui) as GameObject;
                if (!prefab) continue;
                var button = prefab.GetComponent<BuildUiPieceButton>();
                if (!button) continue;
                var icon = IconField?.GetValue(button) as Image;
                if (!icon) continue;
                Vector2 size = icon.rectTransform.rect.size;
                if (size.x > 0f && size.y > 0f)
                    return iconSize = size;
            }
            return new Vector2(IconSize, IconSize);
        }

        private static Color32[] RenderBadge(bool horizontal)
        {
            TMP_FontAsset font = FindGameFont();
            if (!font || !font.material)
                throw new InvalidOperationException("Could not find the game menu font.");

            GameObject root = null;
            Material material = null;
            RenderTexture target = null;
            Texture2D readback = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                // Isolate the original TMP badge in a small off-screen canvas.
                const int layer = 31;
                root = new GameObject("ItemStand_BadgeRender");
                root.transform.position = new Vector3(0f, -20000f, 0f);
                root.layer = layer;

                var cameraObject = new GameObject("Camera", typeof(Camera));
                cameraObject.transform.SetParent(root.transform, false);
                cameraObject.transform.localPosition = new Vector3(0f, 0f, -10f);
                cameraObject.layer = layer;
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = false;
                camera.orthographic = true;
                camera.orthographicSize = BadgeSize * 0.5f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 20f;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.clear;
                camera.cullingMask = 1 << layer;
                camera.allowHDR = false;
                camera.allowMSAA = false;
                camera.useOcclusionCulling = false;

                var canvasObject = new GameObject("Badge", typeof(RectTransform), typeof(Canvas));
                canvasObject.layer = layer;
                var rect = (RectTransform)canvasObject.transform;
                rect.SetParent(root.transform, false);
                rect.sizeDelta = new Vector2(BadgeSize, BadgeSize);
                var canvas = canvasObject.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.worldCamera = camera;

                var textObject = new GameObject("Letter", typeof(RectTransform));
                textObject.layer = layer;
                var textRect = (RectTransform)textObject.transform;
                textRect.SetParent(rect, false);
                textRect.anchorMin = Vector2.zero;
                textRect.anchorMax = Vector2.one;
                textRect.offsetMin = new Vector2(0.5f, 0f);
                textRect.offsetMax = new Vector2(-0.5f, 0f);
                textRect.localScale = Vector3.one;

                var label = textObject.AddComponent<TextMeshProUGUI>();
                label.font = font;
                label.raycastTarget = false;
                label.alignment = TextAlignmentOptions.Center;
                label.fontSize = 25f;
                label.fontStyle = FontStyles.Bold;
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.color = new Color32(255, 202, 96, 255);
                material = new Material(font.material);
                material.name = "ItemStand_BadgeOutline";
                if (material.HasProperty(ShaderUtilities.ID_OutlineColor))
                    material.SetColor(ShaderUtilities.ID_OutlineColor, Color.black);
                if (material.HasProperty(ShaderUtilities.ID_OutlineWidth))
                    material.SetFloat(ShaderUtilities.ID_OutlineWidth, 0.20f);
                if (material.HasProperty(ShaderUtilities.ID_FaceDilate))
                    material.SetFloat(ShaderUtilities.ID_FaceDilate, 0.12f);
                label.fontSharedMaterial = material;
                label.text = horizontal ? "H" : "V";

                target = RenderTexture.GetTemporary(BadgeResolution, BadgeResolution, 24, RenderTextureFormat.ARGB32);
                camera.targetTexture = target;
                Canvas.ForceUpdateCanvases();
                label.ForceMeshUpdate();
                camera.Render();
                camera.targetTexture = null;
                RenderTexture.active = target;
                readback = new Texture2D(BadgeResolution, BadgeResolution, TextureFormat.RGBA32, false);
                readback.ReadPixels(new Rect(0, 0, BadgeResolution, BadgeResolution), 0, 0, false);
                Color32[] pixels = readback.GetPixels32();
                if (!Array.Exists(pixels, pixel => pixel.a != 0))
                    throw new InvalidOperationException("The game font rendered an empty orientation badge.");
                return pixels;
            }
            finally
            {
                if (root) { root.SetActive(false); UnityEngine.Object.Destroy(root); }
                if (material) UnityEngine.Object.Destroy(material);
                if (readback) UnityEngine.Object.Destroy(readback);
                RenderTexture.active = previous;
                if (target) RenderTexture.ReleaseTemporary(target);
            }
        }

        private static void DrawBadge(Color32[] pixels, int width, int height, bool horizontal)
        {
            Color32[] badge = horizontal
                ? (horizontalBadge ?? (horizontalBadge = RenderBadge(true)))
                : (verticalBadge ?? (verticalBadge = RenderBadge(false)));
            Vector2 nativeSize = NativeIconSize();
            float scaleX = width / nativeSize.x;
            float scaleY = height / nativeSize.y;
            float badgeWidth = BadgeSize * scaleX;
            float badgeHeight = BadgeSize * scaleY;
            float left = width - (BadgeSize + 2f) * scaleX;
            float bottom = 2f * scaleY;
            int minX = Mathf.Max(0, Mathf.FloorToInt(left));
            int maxX = Mathf.Min(width, Mathf.CeilToInt(left + badgeWidth));
            int minY = Mathf.Max(0, Mathf.FloorToInt(bottom));
            int maxY = Mathf.Min(height, Mathf.CeilToInt(bottom + badgeHeight));
            for (int y = minY; y < maxY; y++)
            for (int x = minX; x < maxX; x++)
            {
                float u = (x + 0.5f - left) / badgeWidth;
                float v = (y + 0.5f - bottom) / badgeHeight;
                if (u < 0f || u > 1f || v < 0f || v > 1f) continue;
                Color foreground = SampleBadge(badge, u, v);
                if (foreground.a <= 0f) continue;
                int index = y * width + x;
                Color background = pixels[index];
                // TMP's standard SDF shader renders premultiplied alpha.
                float remaining = background.a * (1f - foreground.a);
                float alpha = foreground.a + remaining;
                pixels[index] = new Color(
                    (foreground.r + background.r * remaining) / alpha,
                    (foreground.g + background.g * remaining) / alpha,
                    (foreground.b + background.b * remaining) / alpha, alpha);
            }
        }

        private static Color SampleBadge(Color32[] badge, float u, float v)
        {
            float x = Mathf.Clamp(u * BadgeResolution - 0.5f, 0f, BadgeResolution - 1f);
            float y = Mathf.Clamp(v * BadgeResolution - 0.5f, 0f, BadgeResolution - 1f);
            int x0 = Mathf.FloorToInt(x), y0 = Mathf.FloorToInt(y);
            int x1 = Mathf.Min(x0 + 1, BadgeResolution - 1), y1 = Mathf.Min(y0 + 1, BadgeResolution - 1);
            return Color.Lerp(
                Color.Lerp(badge[y0 * BadgeResolution + x0], badge[y0 * BadgeResolution + x1], x - x0),
                Color.Lerp(badge[y1 * BadgeResolution + x0], badge[y1 * BadgeResolution + x1], x - x0), y - y0);
        }
    }
}
