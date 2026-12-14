using System.IO;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    // Sprites drawn from PNGs embedded in this assembly, so no loose file can go missing. The caller caches the sprite;
    // it and its texture live for the process.
    internal static class EmbeddedSprites
    {
        /// <summary>
        /// The PNG embedded under <paramref name="logicalName"/> as a sprite at 100 pixels per unit, pivot centred,
        /// sampled with <paramref name="filter"/>. A missing resource throws <see cref="FileNotFoundException"/>, an
        /// unreadable one <see cref="InvalidDataException"/>.
        /// </summary>
        internal static Sprite Load(string logicalName, string textureName, FilterMode filter)
        {
            using (Stream stream = typeof(EmbeddedSprites).Assembly.GetManifestResourceStream(logicalName))
            {
                if (stream == null)
                    throw new FileNotFoundException("Missing embedded sprite: " + logicalName);
                using (var bytes = new MemoryStream())
                {
                    stream.CopyTo(bytes);
                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    texture.name = textureName;
                    texture.wrapMode = TextureWrapMode.Clamp;
                    texture.filterMode = filter;
                    if (!ImageConversion.LoadImage(texture, bytes.ToArray(), markNonReadable: true))
                    {
                        Object.Destroy(texture);
                        throw new InvalidDataException("Invalid embedded sprite: " + logicalName);
                    }
                    return Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f), 100f);
                }
            }
        }
    }
}
