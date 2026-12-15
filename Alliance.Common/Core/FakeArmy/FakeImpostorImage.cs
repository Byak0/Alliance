using System;
using System.Collections.Generic;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

#if !SERVER
namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Pure managed pixel processing for the impostor captures: PNG decode/encode with
	/// System.Drawing, two-background difference matte, fringe cleanup and alpha bleed.
	/// No engine calls - the engine never sees the raw pixels (render-target readback
	/// access-violates; the pixels go through disk instead).
	/// </summary>
	internal static class FakeImpostorImage
	{
		/// <summary>Two-background difference matte (in place on the magenta render, BGRA).
		/// The model was rendered on magenta (255,0,255) and cyan (0,255,255): the channel
		/// differences give the coverage directly, independent of the agent's own colors.
		/// Returns false when the two captures do not show the two backdrops - the caller
		/// retries instead of serving a garbage silhouette.</summary>
		internal static bool DifferenceMatte(byte[] magenta, byte[] cyan, int width, int height, string key)
		{
			// The captures render WITH postfx (tableau-requires-postfx): tonemapping shifts the
			// colors, so the real backgrounds are measured from the FOUR frame corners (always
			// background: the frame anchors its bottom and keeps headroom above the model).
			if (!TrySampleBackdrop(magenta, width, height, expectMagenta: true, out float[] bgM)
				|| !TrySampleBackdrop(cyan, width, height, expectMagenta: false, out float[] bgC))
			{
				// The sky (magenta pass) or a clear color (cyan pass) reached the frame corners:
				// the difference matte would read that contrast as full agent coverage and bake
				// a solid rectangle. Not optional - reject the pair.
				Log($"[FakeImpostorCache] capture of '{key}' has no controllable backdrop at the frame corners - rejected (magenta pass {CornersOf(magenta, width, height)}, cyan pass {CornersOf(cyan, width, height)}).", LogLevel.Warning);
				return false;
			}
			float[] bgDiff = new float[3];
			float diffSq = 0f;
			for (int ch = 0; ch < 3; ch++)
			{
				bgDiff[ch] = bgM[ch] - bgC[ch];
				diffSq += bgDiff[ch] * bgDiff[ch];
			}
			if (diffSq < 600f)
			{
				// Backgrounds indistinguishable (the capture produced nothing usable): signal
				// the caller to recapture instead of serving garbage.
				return false;
			}
			for (int i = 0; i < magenta.Length; i += 4)
			{
				// Least squares: pM - pC = t * (bgM - bgC) with t = 1 - alpha.
				float dot = 0f;
				for (int ch = 0; ch < 3; ch++) dot += (magenta[i + ch] - cyan[i + ch]) * bgDiff[ch];
				float t = Math.Max(0f, Math.Min(1f, dot / diffSq));
				float a = 1f - t;
				if (a <= 0.02f) { magenta[i + 3] = 0; continue; }
				float inv = 1f / a;
				for (int ch = 0; ch < 3; ch++)
				{
					float c = (magenta[i + ch] - t * bgM[ch]) * inv;
					magenta[i + ch] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(c)));
				}
				magenta[i + 3] = (byte)Math.Round(a * 255f);
			}
			CleanFringe(magenta, width, height);
			return true;
		}

		/// <summary>Reads the average backdrop color from the four frame corners and verifies it
		/// still carries the expected hue (postfx tonemapping may desaturate it).</summary>
		internal static bool TrySampleBackdrop(byte[] pixels, int width, int height, bool expectMagenta, out float[] background)
		{
			background = new float[3];
			int right = (width - 1) * 4;
			int bottom = (height - 1) * width * 4;
			int[] corners = { 0, right, bottom, bottom + right };
			const float Dominance = 45f;
			for (int i = 0; i < corners.Length; i++)
			{
				int p = corners[i];
				float b = pixels[p], g = pixels[p + 1], r = pixels[p + 2];
				float dominance = expectMagenta ? Math.Min(r, b) - g : Math.Min(g, b) - r;
				if (dominance < Dominance) return false;
				background[0] += b / corners.Length;
				background[1] += g / corners.Length;
				background[2] += r / corners.Length;
			}
			return true;
		}

		private static string CornersOf(byte[] pixels, int width, int height)
		{
			int right = (width - 1) * 4;
			int bottom = (height - 1) * width * 4;
			int[] corners = { 0, right, bottom, bottom + right };
			string[] parts = new string[corners.Length];
			for (int i = 0; i < corners.Length; i++)
			{
				int p = corners[i];
				parts[i] = $"({pixels[p + 2]},{pixels[p + 1]},{pixels[p]})";
			}
			return string.Join(" ", parts);
		}

		/// <summary>Fringe cleanup after the matte: with alpha test + no blending, the RGB of
		/// every surviving pixel displays at full opacity, so a semi-transparent edge pixel with
		/// an under-mixed color is a vivid background-colored speck. Low-coverage edge pixels are
		/// eroded, remaining semi-transparent pixels take the color of the nearest trusted pixel,
		/// and isolated fringe islands with a strong background hue are discarded.</summary>
		private static void CleanFringe(byte[] pixels, int width, int height)
		{
			byte[] alpha = new byte[pixels.Length];
			for (int i = 3; i < pixels.Length; i += 4) alpha[i] = pixels[i];
			const byte ErodeBelow = 140;   // ~0.55 coverage
			const byte Trusted = 242;      // ~0.95 coverage: un-mix noise is negligible there
			const int Radius = 6;          // wide enough to reach a thin weapon's core pixel
			for (int y = 0; y < height; y++)
			{
				for (int x = 0; x < width; x++)
				{
					int i = (y * width + x) * 4;
					byte a = alpha[i + 3];
					if (a == 0 || a >= Trusted) continue;
					// Edge (adjacent to the cutout): erode the contaminated low-coverage pixel.
					bool onEdge = (x > 0 && alpha[i - 1] == 0) || (x < width - 1 && alpha[i + 7] == 0)
						|| (y > 0 && alpha[i - width * 4 + 3] == 0) || (y < height - 1 && alpha[i + width * 4 + 3] == 0);
					if (a < ErodeBelow && onEdge) { pixels[i + 3] = 0; continue; }
					// Color bleed from the nearest trusted pixel within the search radius.
					int best = -1, bestDist = int.MaxValue;
					for (int dy = -Radius; dy <= Radius; dy++)
					{
						int yy = y + dy;
						if (yy < 0 || yy >= height) continue;
						for (int dx = -Radius; dx <= Radius; dx++)
						{
							int xx = x + dx;
							if (xx < 0 || xx >= width) continue;
							int j = (yy * width + xx) * 4;
							if (alpha[j + 3] < Trusted) continue;
							int dist = dx * dx + dy * dy;
							if (dist < bestDist) { bestDist = dist; best = j; }
						}
					}
					if (best >= 0)
					{
						pixels[i] = pixels[best];
						pixels[i + 1] = pixels[best + 1];
						pixels[i + 2] = pixels[best + 2];
						continue;
					}
					// No trusted neighbor (isolated fringe island: a pike tip, a plume strand):
					// the un-mix there cannot be corrected from surrounding color. A strong
					// magenta/cyan tint means background contamination reached a visible pixel -
					// drop it (the quad's hard alpha cutout makes its RGB fully visible).
					int b0 = pixels[i], g0 = pixels[i + 1], r0 = pixels[i + 2];
					int magentaDeficiency = Math.Min(r0, b0) - g0;
					int cyanDeficiency = Math.Min(g0, b0) - r0;
					if (magentaDeficiency > 60 || cyanDeficiency > 60) pixels[i + 3] = 0;
				}
			}
		}

		/// <summary>Fills the RGB of every non-opaque texel with the color of the nearest opaque
		/// texel (8-connected multi-source BFS). The matte leaves the background color in the
		/// transparent texels; bilinear filtering and mips mix that RGB back into the silhouette
		/// (the purple fringe around distant billboards). Alpha is never modified. Returns true
		/// when at least one texel changed.</summary>
		internal static bool BleedBackgroundColor(byte[] pixels, int width, int height)
		{
			const byte Trusted = 242; // same coverage threshold as CleanFringe
			int count = width * height;
			int[] source = new int[count];
			Queue<int> queue = new Queue<int>(count / 4);
			for (int p = 0; p < count; p++)
			{
				source[p] = -1;
				if (pixels[p * 4 + 3] >= Trusted)
				{
					source[p] = p;
					queue.Enqueue(p);
				}
			}
			bool changed = false;
			while (queue.Count > 0)
			{
				int p = queue.Dequeue();
				int s = source[p];
				int x = p % width;
				int y = p / width;
				for (int dy = -1; dy <= 1; dy++)
				{
					int ny = y + dy;
					if (ny < 0 || ny >= height) continue;
					for (int dx = -1; dx <= 1; dx++)
					{
						if (dx == 0 && dy == 0) continue;
						int nx = x + dx;
						if (nx < 0 || nx >= width) continue;
						int np = ny * width + nx;
						if (source[np] != -1) continue;
						source[np] = s;
						int ni = np * 4;
						int si = s * 4;
						pixels[ni] = pixels[si];
						pixels[ni + 1] = pixels[si + 1];
						pixels[ni + 2] = pixels[si + 2];
						changed = true;
						queue.Enqueue(np);
					}
				}
			}
			return changed;
		}

		/// <summary>Verifies that the captured silhouette actually fills the frame it was sized
		/// for: a model that lost its race scale renders at skeleton-native size inside a frame
		/// sized for its scaled bounds (a human-sized figure at the bottom of a giant quad).
		/// Logs the measured fill/world height and warns when a scaled race's silhouette is
		/// implausibly short.</summary>
		internal static void LogSilhouetteFill(string key, byte[] pixels, int width, int height, float frameHeight, float raceScale)
		{
			try
			{
				if (frameHeight <= 0.2f) return;
				int viewWidth = width / FakeImpostorCache.ViewCount;
				int viewHeight = height / FakeImpostorCache.FrameCount;
				float maxFill = 0f;
				float maxWorldHeight = 0f;
				float[] viewWorldHeights = new float[FakeImpostorCache.ViewCount];
				for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
				{
					// Only the frame-0 row is measured: every pose shares the same framing.
					int left = view * viewWidth;
					int minY = viewHeight, maxY = -1;
					for (int y = 0; y < viewHeight; y++)
					{
						int row = (y * width + left) * 4;
						for (int x = 0; x < viewWidth; x++)
						{
							if (pixels[row + x * 4 + 3] < 128) continue;
							if (y < minY) minY = y;
							if (y > maxY) maxY = y;
						}
					}
					if (maxY < 0) continue;
					float fill = (maxY - minY + 1) / (float)viewHeight;
					float worldHeight = fill * frameHeight;
					viewWorldHeights[view] = worldHeight;
					if (fill > maxFill) maxFill = fill;
					if (worldHeight > maxWorldHeight) maxWorldHeight = worldHeight;
				}
				if (maxFill <= 0f) return;
				Log($"[FakeImpostorCache] '{key}' silhouette {maxFill * 100f:0}% of the {frameHeight:0.00} m frame ({maxWorldHeight:0.00} m tall, race scale {raceScale:0.00}); views {viewWorldHeights[0]:0.00}/{viewWorldHeights[1]:0.00}/{viewWorldHeights[2]:0.00}/{viewWorldHeights[3]:0.00} m.", LogLevel.Debug);
				if (raceScale > 1.5f && maxWorldHeight < 0.5f * raceScale)
				{
					Log($"[FakeImpostorCache] '{key}' silhouette is only {maxWorldHeight:0.00} m tall for race scale {raceScale:0.00} - the capture model lost its entity scale (see ApplyCaptureView); the impostor will look human-sized.", LogLevel.Warning);
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] silhouette diagnostic for '{key}' failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Fallback matte when the cyan pass is missing: keys the magenta background out
		/// and despills the cutout border (halos possible - the two-pass difference matte is
		/// preferred).</summary>
		internal static void ChromaKeyWithDespill(byte[] pixels, int width, int height)
		{
			int w = width, h = height;
			bool[] keyed = new bool[w * h];
			for (int i = 0, p = 0; p < keyed.Length; i += 4, p++)
			{
				byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
				if (r > 180 && b > 180 && g < 110) { pixels[i + 3] = 0; keyed[p] = true; }
			}
			const int Band = 3;
			for (int y = 0; y < h; y++)
			{
				for (int x = 0; x < w; x++)
				{
					int p = y * w + x;
					if (keyed[p]) continue;
					int i = p * 4;
					byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
					int deficiency = Math.Min(r, b) - g;
					if (deficiency <= 12) continue;
					bool nearCutout = false;
					for (int dy = -Band; dy <= Band && !nearCutout; dy++)
					{
						int yy = y + dy;
						if (yy < 0 || yy >= h) continue;
						for (int dx = -Band; dx <= Band; dx++)
						{
							int xx = x + dx;
							if (xx < 0 || xx >= w) continue;
							if (keyed[yy * w + xx]) { nearCutout = true; break; }
						}
					}
					// Global color despill: any strongly magenta-tinted pixel (foliage gaps,
					// dense edges) is un-mixed even far from the cutout - alpha untouched there.
					if (!nearCutout && deficiency < 60) continue;
					float coverage = 1f - deficiency / 255f;
					if (coverage < 0.1f) coverage = 0.1f;
					// Un-mix p = coverage*agent + (1-coverage)*magenta.
					int ur = (int)Math.Round((r - (1f - coverage) * 255f) / coverage);
					int ug = (int)Math.Round(g / coverage);
					int ub = (int)Math.Round((b - (1f - coverage) * 255f) / coverage);
					pixels[i] = (byte)Math.Max(0, Math.Min(255, ub));     // B
					pixels[i + 1] = (byte)Math.Max(0, Math.Min(255, ug)); // G
					pixels[i + 2] = (byte)Math.Max(0, Math.Min(255, ur)); // R
					// Only the cutout border estimates coverage (alpha); interior pixels stay opaque.
					if (nearCutout) pixels[i + 3] = deficiency >= 230 ? (byte)0 : (byte)Math.Round(coverage * 255f);
				}
			}
		}

		/// <summary>Decodes a PNG to raw BGRA pixels with System.Drawing (32bppArgb byte order =
		/// B, G, R, A).</summary>
		internal static byte[] LoadPngPixels(string path, out int width, out int height)
		{
			using (System.Drawing.Bitmap bitmap = new System.Drawing.Bitmap(path))
			{
				width = bitmap.Width;
				height = bitmap.Height;
				System.Drawing.Rectangle rectangle = new System.Drawing.Rectangle(0, 0, width, height);
				System.Drawing.Imaging.BitmapData data = bitmap.LockBits(rectangle, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
				try
				{
					byte[] pixels = new byte[data.Stride * height];
					System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
					return pixels;
				}
				finally { bitmap.UnlockBits(data); }
			}
		}

		internal static void SavePng(string path, byte[] pixels, int width, int height)
		{
			using (System.Drawing.Bitmap bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
			{
				System.Drawing.Rectangle rectangle = new System.Drawing.Rectangle(0, 0, width, height);
				System.Drawing.Imaging.BitmapData data = bitmap.LockBits(rectangle, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
				try { System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
				finally { bitmap.UnlockBits(data); }
				bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
			}
		}

		/// <summary>Composes the view x pose atlas from the per-tile PNGs: tile i of the list
		/// is pasted at (view = i % viewCount, pose = i / viewCount), columns = views, rows =
		/// poses - the grid the quad UVs sample. False when a tile is missing or the tiles do
		/// not share one size.</summary>
		internal static bool ComposeAtlas(string outputPath, IReadOnlyList<string> tilePaths, int viewCount, int frameCount)
		{
			try
			{
				byte[][] tiles = new byte[tilePaths.Count][];
				int tileWidth = 0, tileHeight = 0;
				for (int i = 0; i < tilePaths.Count; i++)
				{
					tiles[i] = LoadPngPixels(tilePaths[i], out int width, out int height);
					if (i == 0) { tileWidth = width; tileHeight = height; }
					else if (width != tileWidth || height != tileHeight) return false;
				}
				int rowBytes = tileWidth * 4;
				int atlasWidth = tileWidth * viewCount;
				int atlasHeight = tileHeight * frameCount;
				byte[] atlas = new byte[atlasWidth * atlasHeight * 4];
				for (int i = 0; i < tiles.Length; i++)
				{
					int view = i % viewCount;
					int pose = i / viewCount;
					for (int y = 0; y < tileHeight; y++)
					{
						int source = y * rowBytes;
						int destination = ((pose * tileHeight + y) * atlasWidth + view * tileWidth) * 4;
						Array.Copy(tiles[i], source, atlas, destination, rowBytes);
					}
				}
				SavePng(outputPath, atlas, atlasWidth, atlasHeight);
				return true;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] composing the {viewCount}-view x {frameCount}-pose atlas failed ({ex.Message}).", LogLevel.Debug);
				return false;
			}
		}
	}
}
#endif