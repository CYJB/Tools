#!/usr/bin/env -S dotnet --
#nullable enable

// https://github.com/dlemstra/Magick.NET
using ImageMagick;

/// <summary>
/// ImageMagick 相关的工具。
/// </summary>
class ImageUtils
{
	/// <summary>
	/// 缩略图的最大边长（像素），另一条边按原图的比例计算。
	/// </summary>
	public const uint ThumbnailSize = 320;

	/// <summary>
	/// 图片的扩展名。
	/// </summary>
	public static readonly HashSet<string> Ext = [
		".jpg", ".jpeg", ".png", ".bmp", ".heic", ".webp", ".gif",
	];

	/// <summary>
	/// 图片的扩展名到 MagickFormat 的映射。
	/// </summary>
	private static readonly Dictionary<string, MagickFormat> ImageFormat = new()
	{
		{ ".jpg", MagickFormat.Jpeg },
		{ ".jpeg", MagickFormat.Jpeg },
		{ ".png", MagickFormat.Png },
		{ ".bmp", MagickFormat.Bmp },
		{ ".heic", MagickFormat.Heic },
		{ ".webp", MagickFormat.WebP },
		{ ".gif", MagickFormat.Gif },
	};

	/// <summary>
	/// 从图片的扩展名返回 MagickFormat。
	/// </summary>
	public static MagickFormat GetMagickFormat(string fileName)
	{
		if (ImageFormat.TryGetValue(Path.GetExtension(fileName).ToLowerInvariant(), out var format))
		{
			return format;
		}
		return MagickFormat.Unknown;
	}

	/// <summary>
	/// 生成缩略图，保存为 JPEG 并保持原图的比例（放进 <see cref="ThumbnailSize"/> 的方框里，不放大）。
	/// </summary>
	/// <param name="sourcePath">原图的文件路径。</param>
	/// <param name="targetPath">缩略图的输出路径。</param>
	/// <param name="quality">JPEG 的质量，默认为 82。</param>
	public static void CreateThumbnail(string sourcePath, string targetPath, int quality = 82)
	{
		using var image = new MagickImage(sourcePath);
		// 按 EXIF 的方向摆正，否则相机竖拍的图片在阅读器里会躺倒。
		image.AutoOrient();
		double scale = Math.Min((double)ThumbnailSize / image.Width, (double)ThumbnailSize / image.Height);
		if (scale < 1)
		{
			uint width = (uint)Math.Max(1, Math.Round(image.Width * scale));
			uint height = (uint)Math.Max(1, Math.Round(image.Height * scale));
			image.Resize(width, height);
		}
		if (image.HasAlpha)
		{
			// JPEG 不支持透明，铺成白底。
			image.BackgroundColor = MagickColors.White;
			image.Alpha(AlphaOption.Remove);
		}
		// 去掉 EXIF 等附加信息，缩小体积。
		image.Strip();
		image.Quality = (uint)quality;
		image.Format = MagickFormat.Jpeg;
		image.Write(targetPath);
	}
}
