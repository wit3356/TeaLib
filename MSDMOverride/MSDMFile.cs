// MSDMFile - loads the raw .msdm map files written by the Unity editor tool MSDMOverrideTool.cs.
//
// Layout (little endian): 4 bytes "MSDM", int version (1), int width, int height, then width*height RGBAHalf pixels,
// bottom row first (the layout of Texture2D raw data). Raw data instead of EXR, so nothing depends on what
// image formats the game's Unity version can decode at runtime.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace AndrakeMSDMOverride
{
    internal static class MSDMFile
    {
        public const string Extension = ".msdm";
        private const int Version = 1;
        private const int HeaderBytes = 16;
        private const int MaxSize = 8192;

        private class Cached
        {
            public DateTime Written;
            public Texture2D Texture;
        }

        private static readonly Dictionary<string, Cached> _cache = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);

        // Null if the file does not exist or is not valid (logged).
        public static Texture2D LoadCached(string path)
        {
            if (!File.Exists(path)) return null;

            DateTime written = File.GetLastWriteTimeUtc(path);
            if (_cache.TryGetValue(path, out Cached cached) && cached.Written == written && cached.Texture != null)
                return cached.Texture;

            Texture2D texture = Load(path);
            if (texture == null) return null;

            // Let Unity clean up the outdated version once no ship uses it.
            if (cached != null && cached.Texture != null) cached.Texture.hideFlags = HideFlags.None;
            _cache[path] = new Cached { Written = written, Texture = texture };
            return texture;
        }

        private static Texture2D Load(string path)
        {
            try
            {
                byte[] file = File.ReadAllBytes(path);
                if (file.Length < HeaderBytes || file[0] != 'M' || file[1] != 'S' || file[2] != 'D' || file[3] != 'M')
                    throw new InvalidDataException("not an MSDM file");
                int version = BitConverter.ToInt32(file, 4);
                int width = BitConverter.ToInt32(file, 8);
                int height = BitConverter.ToInt32(file, 12);
                if (version != Version) throw new InvalidDataException($"version {version}, expected {Version}");
                if (width < 1 || height < 1 || width > MaxSize || height > MaxSize)
                    throw new InvalidDataException($"bad size {width}x{height}");
                int bytes = width * height * 8;
                if (file.Length != HeaderBytes + bytes)
                    throw new InvalidDataException($"{file.Length} bytes, expected {HeaderBytes + bytes} for {width}x{height}");

                byte[] pixels = new byte[bytes];
                Buffer.BlockCopy(file, HeaderBytes, pixels, 0, bytes);

                // Same settings as ModelSpaceDamageMap's runtime maps: RGBAHalf, linear, no mipmaps, point, clamp.
                // Kept readable, because the CPU fallback armor needs readable maps.
                var texture = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true)
                {
                    name = Path.GetFileNameWithoutExtension(path),
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                texture.LoadRawTextureData(pixels);
                texture.Apply(false, false);
                return texture;
            }
            catch (Exception e)
            {
                Debug.LogError($"{MSDMOverrideEntry.LogTag} Could not load '{path}': {e.Message}");
                return null;
            }
        }
    }
}
