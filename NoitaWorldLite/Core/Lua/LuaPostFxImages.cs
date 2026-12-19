using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Lua;

/// <summary>Editable virtual images, scoped to the world whose selected init script created them.</summary>
internal sealed class LuaPostFxImages(NoitaVfs files, string owner)
{
	internal const int MaxSide = 2048;
	internal const int MaxBytes = 16 * 1024 * 1024;
	private const int MaxImages = 16;
	private readonly Dictionary<string, int> _ids = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<Image> _images = new();
	private int _bytes;

	internal sealed class Image(PngImage pixels)
	{
		internal PngImage Pixels { get; } = pixels;
		internal long Revision { get; private set; }

		internal void SetPixel(int x, int y, uint color)
		{
			if (Pixels.GetPixel(x, y) == color) return;
			BinaryPrimitives.WriteUInt32LittleEndian(Pixels.Rgba.AsSpan((y * Pixels.Width + x) * 4, 4), color);
			Revision++;
		}
	}

	internal Image Find(string path) => Get(_ids.GetValueOrDefault(path));
	private Image Get(int id) => id > 0 && id <= _images.Count ? _images[id - 1] : null;

	internal static bool VirtualPath(string path, string extension) =>
		!string.IsNullOrEmpty(path) && path.Length <= 256 &&
		(path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) &&
		path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && path.IndexOfAny(['\\', ':', '"', '<', '>', '|', '?', '*']) < 0 &&
		!path.Any(char.IsControl) && !path.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.'));

	private DynValue MakeEditable(string path, CallbackArguments args)
	{
		if (!VirtualPath(path, ".png")) return Dimensions(0, null);
		if (_ids.TryGetValue(path, out int existing)) return Dimensions(existing, Get(existing));
		if (_images.Count >= MaxImages) return Dimensions(0, null);
		PngImage pixels;
		try {
			if (files.ExistsConfined(path))
				pixels = PngImage.Decode(files.ReadBytes(path, MaxBytes, confined: true), MaxSide);
			else {
				int width = (int)Number(args, 1, MaxSide, 0), height = (int)Number(args, 2, MaxSide, 0);
				if (width == 0 || height == 0 || width * height * 4 > MaxBytes - _bytes) return Dimensions(0, null);
				pixels = new PngImage(width, height);
			}
		}
		catch (Exception error) when (ImageReadError(error)) {
			LuaHost.ReportMissingApi("ModImageMakeEditable (unreadable PNG)");
			return Dimensions(0, null);
		}
		if (pixels.Rgba.Length > MaxBytes - _bytes) return Dimensions(0, null);
		var image = new Image(pixels);
		_images.Add(image);
		_ids.Add(path, _images.Count);
		_bytes += pixels.Rgba.Length;
		return Dimensions(_images.Count, image);
	}

	internal static bool ImageReadError(Exception error) => error is IOException or InvalidDataException or ArgumentException or
		UnauthorizedAccessException or NotSupportedException or IndexOutOfRangeException or OverflowException;

	internal static void Register(Script script, Func<LuaPostFxImages> active, NoitaVfs files, bool allowCreate)
	{
		void Bind(string name, Func<CallbackArguments, DynValue> fn) => script.Globals.Set(name, DynValue.NewCallback((_, args) => fn(args), name));
		if (allowCreate) Bind("ModImageMakeEditable", args => active().MakeEditable(Path(args), args));
		Bind("ModImageIdFromFilename", args => {
			var images = active();
			int id = images?._ids.GetValueOrDefault(Path(args)) ?? 0;
			return Dimensions(id, images?.Get(id));
		});
		Bind("ModImageWhoSetContent", args => {
			var images = active();
			return DynValue.NewString(images?.Find(Path(args)) != null ? images.Owner : "");
		});
		Bind("ModImageDoesExist", args => {
			string path = Path(args);
			try {
				return DynValue.NewBoolean(VirtualPath(path, ".png") && (active()?.Find(path) != null || files?.ExistsConfined(path) == true));
			}
			catch (Exception error) when (ImageReadError(error)) { return DynValue.False; }
		});
		Bind("ModImageGetPixel", args => Pixel(active(), args, out var image, out int x, out int y)
			? DynValue.NewNumber(image.Pixels.GetPixel(x, y)) : DynValue.NewNumber(0));
		Bind("ModImageSetPixel", args => {
			long color = Number(args, 3, uint.MaxValue, long.MinValue, int.MinValue);
			if (color != long.MinValue && Pixel(active(), args, out var image, out int x, out int y))
				image.SetPixel(x, y, unchecked((uint)color));
			return DynValue.Nil;
		});
	}

	private string Owner { get; } = owner;
	private static string Path(CallbackArguments args) => args.Count > 0 && args[0].Type == DataType.String ? args[0].String : "";
	private static DynValue Dimensions(int id, Image image) => DynValue.NewTuple(DynValue.NewNumber(id),
		DynValue.NewNumber(image?.Pixels.Width ?? 0), DynValue.NewNumber(image?.Pixels.Height ?? 0));

	private static long Number(CallbackArguments args, int index, long maximum, long invalid, long minimum = 0)
	{
		double value = index < args.Count ? args[index].CastToNumber() ?? double.NaN : double.NaN;
		return value >= minimum && value <= maximum && value == Math.Truncate(value) ? (long)value : invalid;
	}

	private static bool Pixel(LuaPostFxImages images, CallbackArguments args, out Image image, out int x, out int y)
	{
		image = images?.Get((int)Number(args, 0, MaxImages, 0));
		x = (int)Number(args, 1, MaxSide - 1, -1);
		y = (int)Number(args, 2, MaxSide - 1, -1);
		return image != null && (uint)x < (uint)image.Pixels.Width && (uint)y < (uint)image.Pixels.Height;
	}
}
