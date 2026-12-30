using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

#if !SERVER
namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Impostor textures, stored in the module's own Impostors folder; the engine texture loader only reads specific folders, 
	/// so copies also go to a staging (ProgramData) folder.</summary>
	internal static class FakeImpostorFiles
	{
		private static readonly Dictionary<string, float> _frameHeightByKey = new Dictionary<string, float>(StringComparer.Ordinal);

		internal static string GetImpostorDirectory()
		{
			string assemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
			string moduleDirectory = Path.GetFullPath(Path.Combine(assemblyDirectory, "..", ".."));
			string directory = Path.Combine(moduleDirectory, "Impostors");
			Directory.CreateDirectory(directory);
			return directory;
		}

		private static string SafeFileName(string key) => key.Replace('|', '_').Replace(' ', '_');

		internal static string StorePath(string fileName) => Path.Combine(GetImpostorDirectory(), fileName);

		internal static string AtlasPath(string key, ImpostorAnimation animation) =>
			StorePath(SafeFileName(key) + "-" + FakeImpostorCache.AnimationName(animation) + ".png");

		internal static string ViewDumpPath(string key, ImpostorAnimation animation, int view, int frame) =>
			StorePath(SafeFileName(key) + "-" + FakeImpostorCache.AnimationName(animation) + "_v" + view + "_f" + frame + ".png");

		internal static bool IsCompleteAtlas(string key, ImpostorAnimation animation) =>
			IsCompletePng(AtlasPath(key, animation), FakeImpostorCache.AtlasWidth, FakeImpostorCache.AtlasHeightFor(animation));

		internal static bool IsCompletePng(string path) => IsCompletePng(path, 0, 0);

		/// <summary>Checks that a file is a structurally complete PNG: signature, a 13-byte IHDR chunk (width/height
		/// when expected dimensions are given) and a terminating IEND chunk. SaveToFile is asynchronous, so a
		/// header-only check would accept a file whose pixel data has not been flushed yet.</summary>
		internal static bool IsCompletePng(string path, int expectedWidth, int expectedHeight)
		{
			try
			{
				FileInfo info = new FileInfo(path);
				if (!info.Exists) return false;
				// signature (8) + IHDR chunk (25) + IEND chunk (12); real PNGs also carry at least one IDAT chunk.
				if (info.Length < 45) return false;
				using (FileStream stream = info.OpenRead())
				{
					byte[] header = new byte[24];
					if (!ReadFully(stream, header)) return false;
					if (header[0] != 137 || header[1] != 80 || header[2] != 78 || header[3] != 71
						|| header[4] != 13 || header[5] != 10 || header[6] != 26 || header[7] != 10) return false;
					// First chunk must be IHDR with a length of 13 bytes.
					if (header[8] != 0 || header[9] != 0 || header[10] != 0 || header[11] != 13) return false;
					if (header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R') return false;
					if (expectedWidth > 0 && expectedHeight > 0)
					{
						int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
						int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
						if (width != expectedWidth || height != expectedHeight) return false;
					}
					stream.Seek(-12, SeekOrigin.End);
					byte[] tail = new byte[12];
					if (!ReadFully(stream, tail)) return false;
					if (tail[0] != 0 || tail[1] != 0 || tail[2] != 0 || tail[3] != 0) return false;
					if (tail[4] != (byte)'I' || tail[5] != (byte)'E' || tail[6] != (byte)'N' || tail[7] != (byte)'D') return false;
					return true;
				}
			}
			catch { return false; }
		}

		private static bool ReadFully(Stream stream, byte[] buffer)
		{
			int offset = 0;
			while (offset < buffer.Length)
			{
				int read = stream.Read(buffer, offset, buffer.Length - offset);
				if (read <= 0) return false;
				offset += read;
			}
			return true;
		}

		internal static void DeleteViewDumps(string key)
		{
			try
			{
				foreach (ImpostorAnimation animation in FakeImpostorCache.AllAnimations)
					for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
						for (int frame = 0; frame < FakeImpostorCache.FrameCountFor(animation); frame++)
							File.Delete(ViewDumpPath(key, animation, view, frame));
			}
			catch { }
		}

		/// <summary>Composes each animation atlas from its per-view, per-frame dumps once every tile file is complete;
		/// incomplete dumps are left for the retry path.</summary>
		internal static void ComposeAtlases(string key)
		{
			foreach (ImpostorAnimation animation in FakeImpostorCache.AllAnimations)
			{
				if (IsCompleteAtlas(key, animation)) continue;
				string atlasPath = AtlasPath(key, animation);
				int frameCount = FakeImpostorCache.FrameCountFor(animation);
				List<string> tilePaths = new List<string>(FakeImpostorCache.ViewCount * frameCount);
				for (int frame = 0; frame < frameCount; frame++)
					for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
						tilePaths.Add(ViewDumpPath(key, animation, view, frame));
				if (!tilePaths.TrueForAll(IsCompletePng)) continue;
				FakeImpostorImage.ComposeAtlas(atlasPath, tilePaths, FakeImpostorCache.ViewCount, frameCount,
					FakeImpostorCache.TileWidth, FakeImpostorCache.TileHeight, FakeImpostorCache.SwapRedBlueCaptures);
			}
		}

		internal static void SaveFrameHeight(string key, float height)
		{
			_frameHeightByKey[key] = height;
			try { File.WriteAllText(StorePath(SafeFileName(key) + ".frame"), height.ToString("0.###", CultureInfo.InvariantCulture)); }
			catch (Exception ex) { Log($"[FakeImpostorCache] writing the frame height of '{key}' failed ({ex.Message}).", LogLevel.Debug); }
		}

		internal static bool TryLoadFrameHeight(string key, out float height)
		{
			height = 0f;
			try
			{
				if (!float.TryParse(File.ReadAllText(StorePath(SafeFileName(key) + ".frame")), NumberStyles.Float, CultureInfo.InvariantCulture, out height) || height <= 0f) return false;
				_frameHeightByKey[key] = height;
				return true;
			}
			catch { return false; }
		}

		/// <summary>World height covered by the impostor texture of a key (quads of that key are sized to it); 
		/// falls back to the authored quad framing before the first capture.</summary>
		internal static float GetFrameHeight(string key, bool mounted)
		{
			if (key != null && _frameHeightByKey.TryGetValue(key, out float height)) return height;
			return mounted ? FakeAgentImpostor.ImpostorMountedHeight : FakeAgentImpostor.ImpostorHeight;
		}

		/// <summary>Stored frame height of a key (sidecar value only, 0 when unknown) - never falls back to the authored quad framing.</summary>
		internal static float GetStoredFrameHeight(string key)
		{
			return key != null && _frameHeightByKey.TryGetValue(key, out float height) ? height : 0f;
		}

		/// <summary>Engine-visible staging folder for THIS host (ProgramData/ModuleName/Impostors, Application-rooted); 
		/// host-specific so the game and the editor never fight over the same files.</summary>
		internal static bool TryGetStagingFolder(out PlatformDirectoryPath stagingFolder)
		{
			stagingFolder = default;
			try
			{
				string hostName = new DirectoryInfo(GetImpostorDirectory()).Parent?.Name ?? "Alliance";
				stagingFolder = new PlatformDirectoryPath(PlatformFileType.Application, hostName + "/Impostors");
				return true;
			}
			catch { return false; }
		}
	}
}
#endif
