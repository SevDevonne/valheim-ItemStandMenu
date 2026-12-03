using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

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
        private static readonly Color32 Gold = new Color32(255, 202, 96, 255);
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

        private static void DrawBadge(Color32[] pixels, int width, int height, bool horizontal)
        {
            float size = Mathf.Min(width, height) * 0.30f;
            float margin = size * 0.18f;
            float left = width - margin - size * 0.65f;
            float right = width - margin;
            float bottom = margin;
            float top = bottom + size;
            float middle = (top + bottom) * 0.5f;
            float stroke = size * 0.10f;
            float outline = size * 0.065f;
            int minX = Mathf.Max(0, Mathf.FloorToInt(left - stroke - outline - 1));
            int maxX = Mathf.Min(width - 1, Mathf.CeilToInt(right + stroke + outline + 1));
            int maxY = Mathf.Min(height - 1, Mathf.CeilToInt(top + stroke + outline + 1));
            for (int y = 0; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                var point = new Vector2(x + 0.5f, y + 0.5f);
                float distance;
                if (horizontal)
                {
                    distance = Mathf.Min(Mathf.Min(Distance(point, left, bottom, left, top),
                        Distance(point, right, bottom, right, top)),
                        Distance(point, left, middle, right, middle));
                }
                else
                {
                    float center = (left + right) * 0.5f;
                    distance = Mathf.Min(Distance(point, left, top, center, bottom),
                        Distance(point, center, bottom, right, top));
                }
                int index = y * width + x;
                pixels[index] = Over(pixels[index], Color.black, Mathf.Clamp01(stroke + outline + 0.5f - distance));
                pixels[index] = Over(pixels[index], Gold, Mathf.Clamp01(stroke + 0.5f - distance));
            }
        }

        private static float Distance(Vector2 point, float ax, float ay, float bx, float by)
        {
            var start = new Vector2(ax, ay);
            var segment = new Vector2(bx - ax, by - ay);
            float t = Mathf.Clamp01(Vector2.Dot(point - start, segment) / segment.sqrMagnitude);
            return (point - start - t * segment).magnitude;
        }

        private static Color32 Over(Color32 background, Color foreground, float coverage)
        {
            if (coverage <= 0f) return background;
            Color bg = background;
            float remaining = bg.a * (1f - coverage);
            float alpha = coverage + remaining;
            return new Color((foreground.r * coverage + bg.r * remaining) / alpha,
                (foreground.g * coverage + bg.g * remaining) / alpha,
                (foreground.b * coverage + bg.b * remaining) / alpha, alpha);
        }
    }
}
