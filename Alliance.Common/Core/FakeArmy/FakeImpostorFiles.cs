using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

#if !SERVER
namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Impostor file layout: per-host PNG folder (Modules/&lt;host&gt;/Impostors), file naming
	/// with a format tag, completeness check, atlas composition and the frame-height sidecar
	/// that persists quad sizing (+ capture time of day) across sessions.
	/// </summary>
	internal static class FakeImpostorFiles
	{
		/// <summary>Format tag baked into every impostor file name. Bump it whenever the tile
		/// layout, matte or encoding changes: persisted atlases of an older format are then
		/// ignored instead of being sampled with the wrong UVs.</summary>
		private const string AtlasTag = "1";

		internal static string GetImpostorDirectory()
		{
			// Per-HOST folders, resolved from wherever the loaded Alliance.Common.dll sits (the
			// editor deploys its own copy under Modules/Alliance.Editor, the game under
			// Modules/Alliance).
			string directory = null;
			string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
			if (!string.IsNullOrEmpty(assemblyDir))
			{
				string moduleDir = Path.GetFullPath(Path.Combine(assemblyDir, "..", ".."));
				directory = Path.Combine(moduleDir, "Impostors");
			}
			else
			{
				// Fallback when the assembly path is unavailable (single-file/shadow-copy hosts):
				// the engine's own module registry, pointing at the shared Alliance module.
				try
				{
					string modulePath = TaleWorlds.ModuleManager.ModuleHelper.GetModuleInfo("Alliance")?.FolderPath;
					if (!string.IsNullOrEmpty(modulePath)) directory = Path.Combine(modulePath, "Impostors");
				}
				catch { }
			}
			try { Directory.CreateDirectory(directory); } catch { }
			return directory;
		}

		private static string SafeFileName(string key) => key.Replace('|', '_').Replace(' ', '_');

		internal static string RawPngFile(string key) => SafeFileName(key) + "_" + AtlasTag + ".png";
		/// <summary>Second capture of the difference matte (cyan background).</summary>
		internal static string RawCyanPngFile(string key) => SafeFileName(key) + "_" + AtlasTag + "_cyan.png";
		internal static string AlphaPngFile(string key) => SafeFileName(key) + "_alpha_" + AtlasTag + ".png";
		/// <summary>Per-view, per-pose raw dump of one matte pass (composed into the atlas afterwards).</summary>
		internal static string ViewPngFile(string key, int pass, int view, int frame) => SafeFileName(key) + "_" + AtlasTag + "_v" + view + "_f" + frame + "_p" + pass + ".png";
		private static string FrameFile(string key) => SafeFileName(key) + ".frame";

		/// <summary>True when the file exists, is non-trivially sized and carries the PNG
		/// signature - guards against partial async dumps.</summary>
		internal static bool IsCompletePng(string path)
		{
			try
			{
				if (!File.Exists(path)) return false;
				FileInfo info = new FileInfo(path);
				if (info.Length < 64) return false;
				using (System.IO.FileStream stream = info.OpenRead())
				{
					byte[] header = new byte[8];
					if (stream.Read(header, 0, 8) < 8) return false;
					return header[0] == 137 && header[1] == 80 && header[2] == 78 && header[3] == 71 && header[4] == 13 && header[5] == 10 && header[6] == 26 && header[7] == 10;
				}
			}
			catch { return false; }
		}

		internal static void DeleteViewDumps(string key)
		{
			try
			{
				for (int pass = 0; pass < 2; pass++)
					for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
						for (int frame = 0; frame < FakeImpostorCache.FrameCount; frame++)
							File.Delete(Path.Combine(GetImpostorDirectory(), ViewPngFile(key, pass, view, frame)));
			}
			catch { }
		}

		/// <summary>Builds the magenta/cyan atlas from the per-view, per-pose dumps, if every
		/// tile file is complete (views as columns, poses as rows, the grid the quad UVs
		/// expect). Missing/incomplete dumps are left for the normal retry path.</summary>
		internal static void EnsureComposedAtlas(string key)
		{
			string directory = GetImpostorDirectory();
			string rawPath = Path.Combine(directory, RawPngFile(key));
			string cyanPath = Path.Combine(directory, RawCyanPngFile(key));
			if (!IsCompletePng(rawPath)) ComposeViewAtlas(key, 0, rawPath);
			if (!IsCompletePng(cyanPath)) ComposeViewAtlas(key, 1, cyanPath);
		}

		private static bool ComposeViewAtlas(string key, int pass, string outputPath)
		{
			try
			{
				byte[][] tiles = new byte[FakeImpostorCache.ViewCount * FakeImpostorCache.FrameCount][];
				int width = 0, height = 0;
				for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
				{
					for (int frame = 0; frame < FakeImpostorCache.FrameCount; frame++)
					{
						string path = Path.Combine(GetImpostorDirectory(), ViewPngFile(key, pass, view, frame));
						if (!IsCompletePng(path)) return false;
						tiles[frame * FakeImpostorCache.ViewCount + view] = FakeImpostorImage.LoadPngPixels(path, out int viewWidth, out int viewHeight);
						if (view == 0 && frame == 0) { width = viewWidth; height = viewHeight; }
						else if (viewWidth != width || viewHeight != height) return false;
					}
				}
				int rowBytes = width * 4;
				int atlasWidth = width * FakeImpostorCache.ViewCount;
				int atlasHeight = height * FakeImpostorCache.FrameCount;
				byte[] atlas = new byte[atlasWidth * atlasHeight * 4];
				for (int frame = 0; frame < FakeImpostorCache.FrameCount; frame++)
				{
					for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
					{
						byte[] tile = tiles[frame * FakeImpostorCache.ViewCount + view];
						for (int y = 0; y < height; y++)
						{
							int source = y * rowBytes;
							int destination = ((frame * height + y) * atlasWidth + view * width) * 4;
							Array.Copy(tile, source, atlas, destination, rowBytes);
						}
					}
				}
				FakeImpostorImage.SavePng(outputPath, atlas, atlasWidth, atlasHeight);
				return true;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] composing the {FakeImpostorCache.ViewCount}-view x {FakeImpostorCache.FrameCount}-frame atlas for '{key}' (pass {pass}) failed ({ex.Message}).", LogLevel.Debug);
				return false;
			}
		}

		// Frame heights (+ capture time of day) persist next to the keyed PNG so persisted
		// textures keep their quad sizing across sessions and are only reused under the
		// lighting they were captured in.
		private static readonly Dictionary<string, float> _frameHeightByKey = new Dictionary<string, float>(StringComparer.Ordinal);

		internal static void SaveFrameHeight(string key, float height, float captureTod)
		{
			_frameHeightByKey[key] = height;
			try { File.WriteAllText(Path.Combine(GetImpostorDirectory(), FrameFile(key)), height.ToString("0.###", CultureInfo.InvariantCulture) + Environment.NewLine + captureTod.ToString("0.###", CultureInfo.InvariantCulture)); }
			catch (Exception ex) { Log($"[FakeImpostorCache] writing the frame height of '{key}' failed ({ex.Message}).", LogLevel.Debug); }
		}

		/// <summary>Reads the sidecar of a persisted texture. False when it is missing or was
		/// captured under a different time of day - the caller then recaptures instead.</summary>
		internal static bool LoadFrameHeight(string key, float expectedTod)
		{
			try
			{
				string[] lines = File.ReadAllText(Path.Combine(GetImpostorDirectory(), FrameFile(key)))
					.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
				if (lines.Length < 1) return false;
				if (!float.TryParse(lines[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float height) || height <= 0.2f || height >= 20f) return false;
				// In-mission captures bake the mission's lighting, so a persisted texture is only
				// valid under the same time of day (atmosphere): stale ones came back tinted.
				if (lines.Length >= 2
					&& expectedTod > 0f
					&& float.TryParse(lines[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float capturedTod)
					&& capturedTod > 0f
					&& Math.Abs(capturedTod - expectedTod) > 0.75f)
				{
					Log($"[FakeImpostorCache] '{key}' was captured at {capturedTod:0.0}h, mission is at {expectedTod:0.0}h - recapturing.", LogLevel.Debug);
					return false;
				}
				_frameHeightByKey[key] = height;
				return true;
			}
			catch { return false; }
		}

		/// <summary>World height covered by the impostor texture of a key (quads of that key are
		/// sized to it). Falls back to the authored quad framing (FakeAgentImpostor constants)
		/// before the first capture - one source of truth, no scale jump when the sidecar lands.</summary>
		internal static float GetFrameHeight(string key, bool mounted)
		{
			if (key != null && _frameHeightByKey.TryGetValue(key, out float height)) return height;
			return mounted ? FakeAgentImpostor.ImpostorMountedHeight : FakeAgentImpostor.ImpostorHeight;
		}

		/// <summary>Stored frame height of a key (sidecar value only), 0 when unknown.
		/// Diagnostics use: unlike <see cref="GetFrameHeight"/> it never falls back to the
		/// authored quad framing.</summary>
		internal static float GetStoredFrameHeight(string key)
		{
			return key != null && _frameHeightByKey.TryGetValue(key, out float height) ? height : 0f;
		}
	}
}
#endif