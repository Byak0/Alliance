using System;
using System.Collections.Generic;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

#if !SERVER
namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Managed pixel processing for the captures: PNG decode/encode with System.Drawing and atlas composition. 
	/// No engine calls - render-target readback access-violates, so pixels go through disk.</summary>
	internal static class FakeImpostorImage
	{
		/// <summary>Warns when a scaled race's captured silhouette is implausibly short (model lost its entity scale).</summary>
		internal static void LogSilhouetteFill(string key, byte[] pixels, int width, int height, float frameHeight, float raceScale)
		{
			try
			{
				if (frameHeight <= 0.2f) return;
				int tileWidth = FakeImpostorCache.TileWidth;
				int tileHeight = FakeImpostorCache.TileHeight;
				float maxFill = 0f;
				float maxWorldHeight = 0f;
				int frameCount = Math.Max(1, height / tileHeight);
				float[] viewWorldHeights = new float[FakeImpostorCache.ViewCount];
				for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
				{
					// Measure every frame tile of this view column; animation frames share the framing.
					int tileLeft = view * tileWidth;
					int minY = tileHeight, maxY = -1;
					for (int frame = 0; frame < frameCount; frame++)
					{
						int tileTop = frame * tileHeight;
						for (int y = 0; y < tileHeight; y++)
						{
							int row = ((tileTop + y) * width + tileLeft) * 4;
							for (int x = 0; x < tileWidth; x++)
							{
								if (pixels[row + x * 4 + 3] < 128) continue;
								if (y < minY) minY = y;
								if (y > maxY) maxY = y;
							}
						}
					}
					if (maxY < 0) continue;
					float fill = (maxY - minY + 1) / (float)tileHeight;
					float worldHeight = fill * frameHeight;
					viewWorldHeights[view] = worldHeight;
					if (fill > maxFill) maxFill = fill;
					if (worldHeight > maxWorldHeight) maxWorldHeight = worldHeight;
				}
				if (maxFill <= 0f) return;
				double rSum = 0, gSum = 0, bSum = 0;
				int opaqueCount = 0, blueCount = 0;
				for (int y = 0; y < height; y++)
				{
					int row = y * width * 4;
					for (int x = 0; x < width; x++)
					{
						int p = row + x * 4;
						if (pixels[p + 3] < 128) continue;
						opaqueCount++;
						rSum += pixels[p];
						gSum += pixels[p + 1];
						bSum += pixels[p + 2];
						if (pixels[p + 2] > pixels[p] + 30 && pixels[p + 2] > pixels[p + 1] + 30) blueCount++;
					}
				}
				string tint = opaqueCount > 0
					? $"avg RGB ({rSum / opaqueCount:0}, {gSum / opaqueCount:0}, {bSum / opaqueCount:0}), blue-dominant {blueCount * 100f / opaqueCount:0}%"
					: "no opaque pixels";
				Log($"[FakeImpostorCache] '{key}' silhouette {maxFill * 100f:0}% of the {frameHeight:0.00} m frame ({maxWorldHeight:0.00} m tall, race scale {raceScale:0.00}); views {viewWorldHeights[0]:0.00}/{viewWorldHeights[1]:0.00}/{viewWorldHeights[2]:0.00}/{viewWorldHeights[3]:0.00} m; TINT {tint}.", LogLevel.Debug);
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

		/// <summary>Composes one animation impostor atlas from the per-tile PNGs (columns = views, rows = frames;
		/// tile i = view i % viewCount, frame i / viewCount); false when a tile is missing or the tiles do not share one size.</summary>
		internal static bool ComposeAtlas(string outputPath, IReadOnlyList<string> tilePaths, int viewCount, int frameCount, int tileWidth, int tileHeight, bool swapRedBlue = false)
		{
			try
			{
				byte[][] tiles = new byte[tilePaths.Count][];
				for (int i = 0; i < tilePaths.Count; i++)
				{
					tiles[i] = LoadPngPixels(tilePaths[i], out int width, out int height);
					if (swapRedBlue)
					{
						// The MP client's tableau readback yields R/B-swapped channels - counter it here.
						byte[] tile = tiles[i];
						for (int p = 0; p + 2 < tile.Length; p += 4)
						{
							(byte red, byte blue) = (tile[p], tile[p + 2]);
							tile[p] = blue;
							tile[p + 2] = red;
						}
					}
					if (width != tileWidth || height != tileHeight) return false;
				}
				int rowBytes = tileWidth * 4;
				int atlasWidth = tileWidth * viewCount;
				int atlasHeight = tileHeight * frameCount;
				byte[] atlas = new byte[atlasWidth * atlasHeight * 4];
				for (int i = 0; i < tiles.Length; i++)
				{
					int view = i % viewCount;
					int frame = i / viewCount;
					int destinationX = view * tileWidth;
					int destinationY = frame * tileHeight;
					for (int y = 0; y < tileHeight; y++)
					{
						int source = y * rowBytes;
						int destination = ((destinationY + y) * atlasWidth + destinationX) * 4;
						Array.Copy(tiles[i], source, atlas, destination, rowBytes);
					}
				}
				SavePng(outputPath, atlas, atlasWidth, atlasHeight);
				return true;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] composing the {viewCount}-view x {frameCount}-frame atlas failed ({ex.Message}).", LogLevel.Debug);
				return false;
			}
		}
	}
}
#endif
