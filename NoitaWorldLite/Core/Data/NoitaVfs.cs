using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NoitaWorld.Core.Data;

/// <summary>
/// Noita's virtual file system: "data/..." paths resolve to loose files in the install directory first
/// (translations, fonts, audio tables live there), then to entries of data/data.wak.
/// </summary>
public sealed class NoitaVfs : IDisposable
{
	internal const int MaxLooseBytes = 64 * 1024 * 1024;
	internal const int MaxTextBytes = 16 * 1024 * 1024;

	private readonly string _installDir;
	private readonly WakArchive _wak;

	public string InstallDir => _installDir;
	public WakArchive Wak => _wak;

	private readonly string _overlay;
	private readonly string _overlayRoot;
	private readonly bool _ownsWak = true;
	private readonly HashSet<string> _looseFiles;
	private readonly HashSet<string> _overlayFiles;
	private readonly ConcurrentDictionary<string, string> _wakLuaText;
	private static readonly StringComparer PathComparer =
		OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	public NoitaVfs(string installDir)
	{
		_installDir = installDir;
		_wak = new WakArchive(System.IO.Path.Combine(installDir, "data", "data.wak"));
		_looseFiles = IndexLooseDirectory(installDir, subdirsOnly: true);
		_wakLuaText = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
	}

	private NoitaVfs(NoitaVfs under, string overlay)
	{
		_installDir = under._installDir;
		_wak = under._wak;
		_ownsWak = false;
		_overlay = overlay;
		_looseFiles = under._looseFiles;
		_wakLuaText = under._wakLuaText;
		string trimmedOverlay = overlay.TrimEnd('/', '\\');
		_overlayRoot = System.IO.Path.IsPathRooted(trimmedOverlay)
			? System.IO.Path.GetFullPath(trimmedOverlay)
			: ResolveLoose(_installDir, trimmedOverlay, confined: false)
				?? throw new InvalidDataException("Invalid VFS overlay folder.");
		_overlayFiles = IndexLooseDirectory(_overlayRoot, subdirsOnly: false);
	}

	private static HashSet<string> IndexLooseDirectory(string root, bool subdirsOnly)
	{
		var set = new HashSet<string>(PathComparer);
		if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
			return set;
		string fullRoot = System.IO.Path.GetFullPath(root);
		if (subdirsOnly) {
			foreach (string sub in new[] { "data", "mods" }) {
				string dir = System.IO.Path.Combine(fullRoot, sub);
				if (Directory.Exists(dir))
					CollectLooseFiles(fullRoot, dir, set);
			}
		}
		else {
			CollectLooseFiles(fullRoot, fullRoot, set);
		}
		return set;
	}

	private static void CollectLooseFiles(string baseRoot, string directory, HashSet<string> result)
	{
		try {
			foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) {
				string rel = WakArchive.Normalize(System.IO.Path.GetRelativePath(baseRoot, file));
				if (!rel.Equals("data/data.wak", StringComparison.OrdinalIgnoreCase))
					result.Add(rel);
			}
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}

	/// <summary>
	/// The same files with a mod's folder over them, as Noita runs a mod that ships its own data/ files
	/// (<c>mods/nightmare/</c>: its "data/biome/_pixel_scenes.xml" is read from <c>mods/nightmare/data/biome/</c>).
	/// Shares this one's data.wak.
	/// </summary>
	public NoitaVfs WithOverlay(string modFolder) => new(this, modFolder.TrimEnd('/', '\\') + "/");

	private static bool CanUseIndexedLookup(string normalized)
	{
		if (string.IsNullOrEmpty(normalized) || System.IO.Path.IsPathRooted(normalized))
			return false;
		StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (!normalized.StartsWith("data/", cmp) && !normalized.StartsWith("mods/", cmp))
			return false;
		return !normalized.Contains("/.", StringComparison.Ordinal) &&
			!normalized.StartsWith(".", StringComparison.Ordinal) &&
			!normalized.Contains("//", StringComparison.Ordinal);
	}

	private static readonly char[] ForbiddenVirtualChars = ['\\', ':', '"', '<', '>', '|', '?', '*'];

	private static void ValidateConfinedVirtualPath(string path)
	{
		if (string.IsNullOrEmpty(path) || path[0] is '/' or '\\' || System.IO.Path.IsPathRooted(path) ||
			path.IndexOfAny(ForbiddenVirtualChars) >= 0)
			throw new InvalidDataException("Invalid virtual file name.");
		for (int i = 0; i < path.Length; i++) {
			if (char.IsControl(path[i]))
				throw new InvalidDataException("Invalid virtual file name.");
		}
		foreach (string segment in path.Split('/')) {
			if (segment is "" or "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
				segment.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
				throw new InvalidDataException("Invalid virtual file name.");
		}
	}

	private bool TryResolveExistingLoose(string path, bool confined, out string loose)
	{
		if (confined)
			ValidateConfinedVirtualPath(path);
		if (string.IsNullOrEmpty(path) || System.IO.Path.IsPathRooted(path) || path.Contains(':')) {
			loose = null;
			return false;
		}
		string normalized = WakArchive.Normalize(path);
		if (normalized.Length == 0) {
			loose = null;
			return false;
		}
		if (_overlayRoot != null) {
			if (!confined && _overlayFiles != null && !_overlayFiles.Contains(normalized)) {
				// Fast miss in indexed overlay directory.
			}
			else {
				string over = ResolveLoose(_overlayRoot, normalized, confined);
				if (over != null && File.Exists(over)) {
					loose = over;
					return true;
				}
			}
		}

		if (_looseFiles != null && CanUseIndexedLookup(normalized) && !_looseFiles.Contains(normalized)) {
			loose = null;
			return false;
		}

		string candidate = ResolveLoose(_installDir, normalized, confined);
		if (candidate != null && File.Exists(candidate)) {
			loose = candidate;
			return true;
		}
		loose = null;
		return false;
	}

	private string LoosePath(string path, bool confined = false) =>
		TryResolveExistingLoose(path, confined, out string existing) ? existing : ResolveLoose(_installDir, path, confined);

	private static string ResolveLoose(string rootDir, string path, bool confined)
	{
		if (confined)
			ValidateConfinedVirtualPath(path);
		if (string.IsNullOrEmpty(rootDir) || string.IsNullOrEmpty(path) || System.IO.Path.IsPathRooted(path) || path.Contains(':'))
			return null;
		for (int i = 0; i < path.Length; i++) {
			if (char.IsControl(path[i]))
				return confined ? throw new InvalidDataException("Invalid virtual file name.") : null;
		}
		path = WakArchive.Normalize(path);
		if (path.Length == 0)
			return null;

		// Loose overrides must remain strictly inside the selected root directory without traversing reparse points.
		string loose = rootDir;
		foreach (string segment in path.Split('/')) {
			if (segment is "" or "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
				segment.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
				return confined ? throw new InvalidDataException("Invalid virtual file name.") : null;
			loose = System.IO.Path.Combine(loose, segment);
			try {
				// Ignore this loose override and let the caller check the already-open WAK.
				if ((File.GetAttributes(loose) & FileAttributes.ReparsePoint) != 0)
					return null;
			}
			catch (FileNotFoundException) { }
			catch (DirectoryNotFoundException) { }
		}
		return loose;
	}

	public bool Exists(string path) => TryResolveExistingLoose(path, confined: false, out _) || _wak.Contains(path);
	internal bool ExistsConfined(string path) => TryResolveExistingLoose(path, confined: true, out _) || _wak.Contains(path);
	internal (long Ticks, long Length) LooseStamp(string path)
	{
		if (!TryResolveExistingLoose(path, confined: false, out string loose))
			return (0, -1);
		var file = new FileInfo(loose);
		return file.Exists ? (file.LastWriteTimeUtc.Ticks, file.Length) : (0, -1);
	}

	public byte[] ReadBytes(string path) => ReadBytes(path, allowMissing: false);

	internal byte[] ReadBytes(string path, bool allowMissing)
	{
		if (TryResolveExistingLoose(path, confined: false, out string loose))
			return ReadLooseBytes(loose, MaxLooseBytes);
		return allowMissing && !_wak.Contains(path) ? null : _wak.Read(path, MaxLooseBytes);
	}

	internal byte[] ReadBytes(string path, int maxBytes, bool confined = false)
	{
		if (!TryResolveExistingLoose(path, confined, out string loose))
			return _wak.Read(path, maxBytes);
		return ReadLooseBytes(loose, maxBytes);
	}

	private static byte[] ReadLooseBytes(string loose, int maxBytes)
	{
		using var stream = File.OpenRead(loose);
		long length = stream.Length;
		if (maxBytes < 0 || length > maxBytes)
			throw new InvalidDataException("Loose file exceeds byte limit");
		var bytes = new byte[(int)length];
		stream.ReadExactly(bytes);
		return bytes;
	}

	public string ReadText(string path) => ReadTextCore(path, confined: false);
	internal string ReadTextConfined(string path) => ReadTextCore(path, confined: true);

	private string ReadTextCore(string path, bool confined)
	{
		if (TryResolveExistingLoose(path, confined, out string loose))
			return DecodeText(ReadLooseBytes(loose, MaxTextBytes));
		string normalized = WakArchive.Normalize(path);
		if (normalized.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) && _wakLuaText != null) {
			if (_wakLuaText.TryGetValue(normalized, out string cached))
				return cached;
			string decoded = DecodeText(_wak.Read(normalized, MaxTextBytes));
			_wakLuaText.TryAdd(normalized, decoded);
			return decoded;
		}
		return DecodeText(_wak.Read(normalized, MaxTextBytes));
	}

	private static string DecodeText(byte[] bytes)
	{
		int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
		return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
	}

	public bool TryReadText(string path, out string text)
	{
		if (Exists(path)) {
			text = ReadText(path);
			return true;
		}
		text = null;
		return false;
	}

	/// <summary>All wak entries under a directory prefix such as "data/ui_gfx/gun_actions/".</summary>
	public IEnumerable<string> List(string prefix)
	{
		prefix = WakArchive.Normalize(prefix);
		return _wak.Names.Where(n => n.StartsWith(prefix, StringComparison.Ordinal));
	}

	public void Dispose()
	{
		if (_ownsWak)
			_wak.Dispose();
	}
}
