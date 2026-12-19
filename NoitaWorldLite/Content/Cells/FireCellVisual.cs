using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Content.Cells;

internal static class FireCellVisual
{
	private static NoitaVfs _source;
	private static CellFireColors _colors;
	internal static CellFireColors Colors {
		get {
			if (_source != NoitaRuntime.Vfs) {
				_source = NoitaRuntime.Vfs;
				_colors = _source != null ? new(PngImage.Decode(_source.ReadBytes(CellFireColors.ColorPath)),
					PngImage.Decode(_source.ReadBytes(CellFireColors.GlowPath))) : null;
			}
			return _colors;
		}
	}
	internal static void Clear() { _source = null; _colors = null; }
}
